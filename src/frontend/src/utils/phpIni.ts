export interface PhpIniExtension {
  name: string
  enabled: boolean
  zend: boolean
}

export interface ServiceConfigFile {
  name?: string
  path?: string
  content: string
}

/** The php.ini of one version: each keeps it in its own install folder, named by the full version. */
export function findPhpIni(files: ServiceConfigFile[] | undefined, version: string): ServiceConfigFile | undefined {
  return files?.find((f) => (f.path ?? '').split(/[\\/]/).includes(version))
    ?? files?.find((f) => f.name === `php.ini (${version})`)
}

/** extension= / zend_extension= lines of php.ini, by bare name (no path, php_ prefix or suffix). */
export function parsePhpExtensions(iniContent: string): PhpIniExtension[] {
  const exts: PhpIniExtension[] = []
  for (const line of iniContent.split('\n')) {
    const match = line.trim().match(/^(;?)\s*(zend_extension|extension)\s*=\s*"?([^"]+?)"?\s*$/)
    if (!match) continue
    const name = (match[3].split(/[\\/]/).pop() ?? '')
      .replace(/^php_/i, '')
      .replace(/\.(dll|so)$/i, '')
      .trim()
    if (!/^[a-z0-9_]{1,64}$/i.test(name) || exts.some((e) => e.name === name)) continue
    exts.push({ name, enabled: match[1] !== ';', zend: match[2] === 'zend_extension' })
  }
  return exts
}
