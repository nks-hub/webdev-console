<template>
  <div ref="containerRef" class="monaco-wrap"></div>
</template>

<script setup lang="ts">
import { onMounted, onBeforeUnmount, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import * as monaco from './monaco'

const { t } = useI18n()

const props = withDefaults(defineProps<{
  modelValue: string
  language?: string
  readOnly?: boolean
  height?: string
  /** File the content belongs to. Each path keeps its own model, so
   *  switching files keeps cursor, scroll and undo history per file. */
  path?: string
  /** Accessible name of the editor, e.g. "httpd.conf, Apache". */
  ariaLabel?: string
}>(), {
  language: 'plaintext',
  readOnly: false,
  height: '100%',
  path: undefined,
  ariaLabel: undefined,
})

const emit = defineEmits<{
  (e: 'update:modelValue', v: string): void
  (e: 'ready', ed: monaco.editor.IStandaloneCodeEditor): void
  /** Ctrl+S / Cmd+S inside the editor. */
  (e: 'save'): void
}>()

const containerRef = ref<HTMLDivElement | null>(null)
let editor: monaco.editor.IStandaloneCodeEditor | null = null
let saveAction: monaco.IDisposable | null = null
let suppressChange = false
// Models this editor created per path; disposed with the editor.
const models = new Map<string, monaco.editor.ITextModel>()

function modelFor(path: string, value: string): monaco.editor.ITextModel {
  let model = models.get(path)
  if (!model || model.isDisposed()) {
    model = monaco.editor.createModel(value, mapLanguage(props.language))
    models.set(path, model)
  }
  return model
}

function setValueQuietly(target: { setValue(v: string): void }, value: string) {
  suppressChange = true
  target.setValue(value)
  suppressChange = false
}

function mapLanguage(lang: string): string {
  const normalized = lang.toLowerCase()
  if (['conf', 'cnf', 'nginx'].includes(normalized)) return 'ini'
  if (['yml'].includes(normalized)) return 'yaml'
  if (['cmd', 'bat'].includes(normalized)) return 'bat'
  // Highlighting only (no JSON/TOML language service is bundled):
  // JSON reads well with the JavaScript tokenizer, TOML with INI.
  if (normalized === 'json') return 'javascript'
  if (normalized === 'toml') return 'ini'
  if (['sh', 'bash', 'zsh'].includes(normalized)) return 'shell'
  if (['text', 'txt', ''].includes(normalized)) return 'plaintext'
  return normalized
}

// Define a custom dark theme that matches WDC design tokens
const WDC_DARK: monaco.editor.IStandaloneThemeData = {
  base: 'vs-dark',
  inherit: true,
  rules: [
    { token: 'comment', foreground: '8a93a6', fontStyle: 'italic' },
    { token: 'string', foreground: '9fd8a8' },
    { token: 'number', foreground: 'f2b880' },
    { token: 'keyword', foreground: '8fb4ff', fontStyle: 'bold' },
  ],
  colors: {
    // Graphite editor in both themes, like the log boxes (--wdc-log-bg).
    'editor.background': '#11151c',
    'editor.foreground': '#e3e7ee',
    'editorLineNumber.foreground': '#5d6577',
    'editorLineNumber.activeForeground': '#8fb4ff',
    'editor.selectionBackground': '#24324d',
    'editor.inactiveSelectionBackground': '#1c2433',
    'editorCursor.foreground': '#8fb4ff',
    'editor.lineHighlightBackground': '#171c26',
    'editorIndentGuide.background1': '#1f2633',
    'editorGutter.background': '#11151c',
    'scrollbarSlider.background': '#2b344680',
    'scrollbarSlider.hoverBackground': '#3a465c80',
  },
}

onMounted(() => {
  if (!containerRef.value) return
  monaco.editor.defineTheme('wdc-dark', WDC_DARK)
  editor = monaco.editor.create(containerRef.value, {
    ...(props.path !== undefined
      ? { model: modelFor(props.path, props.modelValue) }
      : { value: props.modelValue, language: mapLanguage(props.language) }),
    ariaLabel: props.ariaLabel,
    theme: 'wdc-dark',
    readOnly: props.readOnly,
    automaticLayout: true,
    fontFamily: "'JetBrains Mono', 'Cascadia Code', ui-monospace, monospace",
    fontSize: 13,
    lineHeight: 20,
    minimap: { enabled: false },
    scrollBeyondLastLine: false,
    renderLineHighlight: 'all',
    tabSize: 4,
    insertSpaces: true,
    wordWrap: 'off',
    folding: true,
    lineNumbers: 'on',
    glyphMargin: false,
    smoothScrolling: true,
    padding: { top: 10, bottom: 10 },
    contextmenu: true,
    scrollbar: { verticalScrollbarSize: 10, horizontalScrollbarSize: 10 },
  })

  editor.onDidChangeModelContent(() => {
    if (suppressChange) return
    const v = editor?.getValue() ?? ''
    emit('update:modelValue', v)
  })
  // addCommand would register the shortcut for every editor in the app, the last one winning.
  saveAction = editor.addAction({
    id: 'wdc.save',
    label: t('common.save'),
    keybindings: [monaco.KeyMod.CtrlCmd | monaco.KeyCode.KeyS],
    run: () => emit('save'),
  })

  emit('ready', editor)
})

// Path and content change together when the parent switches files.
watch(() => [props.path, props.modelValue] as const, ([path, v], [oldPath]) => {
  if (!editor) return
  if (path !== undefined && path !== oldPath) {
    const model = modelFor(path, v)
    if (model.getValue() !== v) setValueQuietly(model, v)
    editor.setModel(model)
    return
  }
  if (v !== editor.getValue()) setValueQuietly(editor, v)
})

watch(() => props.ariaLabel, (v) => {
  editor?.updateOptions({ ariaLabel: v })
})

watch(() => props.language, (v) => {
  if (!editor) return
  const model = editor.getModel()
  if (model) monaco.editor.setModelLanguage(model, mapLanguage(v))
})

watch(() => props.readOnly, (v) => {
  editor?.updateOptions({ readOnly: v })
})

onBeforeUnmount(() => {
  saveAction?.dispose()
  editor?.dispose()
  editor = null
  for (const model of models.values()) model.dispose()
  models.clear()
})
</script>

<style scoped>
.monaco-wrap {
  width: 100%;
  height: 100%;
  min-height: 280px;
  border: 1px solid var(--wdc-border);
  border-radius: var(--wdc-radius-sm);
  overflow: hidden;
  /* Use theme token so the container matches the Monaco dark theme in
     dark mode and the page background in light mode. The embedded Monaco
     editor has its own wdc-dark theme that handles its internal colors. */
  background: var(--wdc-bg);
}
</style>
