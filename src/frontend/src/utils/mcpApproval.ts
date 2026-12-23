import { h } from 'vue'
import { ElMessageBox } from 'element-plus'
import { i18n } from '../i18n'
import { mcpKindLabel } from './mcpKindLabel'

/** What the banner, the toast and the Requests page know about an AI request. */
export interface McpApprovalItem {
  intentId?: string
  kind?: string | null
  kindLabel?: string | null
  kindDanger?: string | null
  domain?: string | null
  host?: string | null
  prompt?: string | null
}

// The MCP server fills domain/host with markers such as '*db*' or
// '*backup*' where an operation has no real value; they mean nothing to
// the operator.
export function isMcpTargetMarker(value: string | null | undefined): boolean {
  return !value || value === '*' || /^\*.*\*$/.test(value)
}

/** The real target of a request ("blog.loc", "blog.loc → prod1"), '' when there is none. */
export function mcpTargetLabel(item: McpApprovalItem): string {
  const parts = [item.domain, item.host].filter((v): v is string => !isMcpTargetMarker(v))
  return [...new Set(parts)].join(' → ')
}

/**
 * True when a rule made from this request covers what the operator saw and
 * nothing more. The daemon reads '*' in a target as a wildcard.
 */
export function canBecomeRule(item: McpApprovalItem): boolean {
  return !!item.kind && !!item.domain && !item.domain.includes('*')
    && (isMcpTargetMarker(item.host) || !item.host!.includes('*'))
}

/** Host a rule from this request is limited to; '*' when the operation has no real host. */
export function ruleHost(item: McpApprovalItem): string {
  return isMcpTargetMarker(item.host) ? '*' : item.host!
}

// The request whose confirmation dialog is open, and how to end the wait for it.
let openRequest: { intentId: string; cancel: () => void } | null = null

/** Closes the confirmation of a request that has ended (expired, rejected, settled elsewhere). */
export function closeMcpApproval(intentId: string): void {
  if (openRequest?.intentId !== intentId) return
  openRequest.cancel()
  ElMessageBox.close()
}

/** Shows the dialog; anything not known to be reversible needs `expected` typed in. */
async function ask(item: McpApprovalItem, lines: string[], titles: { plain: string; irreversible: string }, button: string): Promise<boolean> {
  const t = i18n.global.t
  const message = (rows: string[]) => h('div', { class: 'mcp-approval-message' }, rows.map((r) => h('p', r)))
  const cancelButtonText = t('common.cancel')
  const cancelled = new Promise<never>((_, reject) => {
    openRequest = item.intentId ? { intentId: item.intentId, cancel: () => reject(new Error('settled')) } : null
  })
  try {
    if (item.kindDanger !== 'reversible') {
      const expected = isMcpTargetMarker(item.domain) ? t('mcpApproval.word') : item.domain!
      await Promise.race([cancelled, ElMessageBox.prompt(message([...lines, t('mcpApproval.typeToConfirm', { expected })]), titles.irreversible, {
        type: 'warning',
        confirmButtonText: button,
        cancelButtonText,
        inputValidator: (value: string) => value.trim() === expected || t('mcpApproval.mismatch', { expected }),
      })])
    } else {
      await Promise.race([cancelled, ElMessageBox.confirm(message(lines), titles.plain, { type: 'info', confirmButtonText: button, cancelButtonText })])
    }
    return true
  } catch {
    return false
  } finally {
    openRequest = null
  }
}

/**
 * Asks the operator to confirm a rule that approves `item` from now on
 * without asking; `rule` says what it covers and for whom.
 */
export function confirmMcpRule(item: McpApprovalItem, rule: string): Promise<boolean> {
  const t = i18n.global.t
  const title = t('mcpApproval.ruleTitle')
  return ask(item, [rule], { plain: title, irreversible: title }, t('mcpApproval.ruleCreate'))
}

/**
 * Asks the operator to approve one AI request. Anything not known to be
 * reversible needs the target typed in (or a confirmation word when there
 * is no target), so neither Enter nor a stray click can approve it.
 * `extra` adds a sentence, e.g. the rule an approve-and-trust button also
 * creates. Resolves false when the operator cancels.
 */
export async function confirmMcpApproval(item: McpApprovalItem, extra = ''): Promise<boolean> {
  const t = i18n.global.t
  const target = mcpTargetLabel(item)
  const lines = [
    t('mcpApproval.what', {
      kind: mcpKindLabel(item) || t('mcpApproval.unknownKind'),
      target: target || t('mcpApproval.noTarget'),
    }),
    item.prompt ? t('mcpApproval.aiSays', { prompt: item.prompt }) : t('mcpApproval.aiSaysNothing'),
  ]
  if (extra) lines.push(extra)
  return ask(item, lines, { plain: t('mcpApproval.title'), irreversible: t('mcpApproval.titleIrreversible') }, t('mcpApproval.approve'))
}
