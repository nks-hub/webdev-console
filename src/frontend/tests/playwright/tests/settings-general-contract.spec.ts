import { test, expect } from './_fixtures'
import { readFileSync } from 'node:fs'
import { join, resolve } from 'node:path'
import { autostartTaskXml, isTaskEnabled } from '../../../electron/autostart'

// General tab switches act on the real thing: the OS login item, the
// daemon's telemetry consent file, the default PHP setting. They used to
// write settings rows nothing read, while Sentry ran regardless of consent.

const root = process.cwd()
const read = (...parts: string[]) => readFileSync(join(resolve(root), ...parts), 'utf-8')

test.describe('Settings General contract', () => {
  test('run at startup is the OS login item, a sign-in task on Windows', () => {
    const main = read('electron', 'main.ts')
    expect(main).toMatch(/app\.setLoginItemSettings\(\{ openAtLogin: enabled \}\)/)
    // Windows skips a requireAdministrator app in the Run key.
    expect(read('electron-builder.yml')).toContain('requestedExecutionLevel: requireAdministrator')
    expect(main).toMatch(/setAutostartTask\(enabled, process\.execPath, LOGIN_ITEM_ARGS\)/)
    expect(main).toMatch(/ipcMain\.handle\('autostart-get'/)
    expect(read('electron', 'preload.ts')).toMatch(/autostartSet: \(enabled: boolean\)[\s\S]*?ipcRenderer\.invoke\('autostart-set', enabled\)/)
    const settings = read('src', 'components', 'pages', 'Settings.vue')
    expect(settings).not.toContain("'general.runOnStartup'")
    expect(settings).toMatch(/@update:run-on-startup="setRunOnStartup"/)
  })

  test('the sign-in task runs elevated, escapes its values and can be switched off outside WDC', () => {
    const xml = autostartTaskXml('C:\\Apps & Tools\\WDC.exe', ['--hidden'], 'PC\\Jiří')
    expect(xml).toContain('<Command>C:\\Apps &amp; Tools\\WDC.exe</Command>')
    expect(xml).toContain('<Arguments>--hidden</Arguments>')
    expect(xml.match(/<UserId>PC\\Jiří<\/UserId>/g)).toHaveLength(2)
    expect(xml).toContain('<RunLevel>HighestAvailable</RunLevel>')
    // The defaults would end the app after three days and on battery.
    expect(xml).toContain('<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>')
    expect(xml).toContain('<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>')
    expect(isTaskEnabled(xml)).toBe(true)
    expect(isTaskEnabled(xml.replace('<Enabled>true</Enabled>\n  </Settings>', '<Enabled>false</Enabled>\n  </Settings>'))).toBe(false)
    expect(isTaskEnabled('')).toBe(false)
    // The uninstaller removes the same task.
    expect(read('build', 'installer.nsh')).toContain('!define WDC_AUTOSTART_TASK "NKS WebDev Console"')
    expect(read('electron', 'autostart.ts')).toContain("AUTOSTART_TASK = 'NKS WebDev Console'")
  })

  test('factory reset keeps binaries and backups, as its confirmation says', () => {
    const main = read('electron', 'main.ts')
    expect(main).toContain("wipeContents(wdcRoot, ['binaries', 'backups'], 'daemon data root')")
    expect(main).not.toContain('safeRm(wdcRoot')
    // The portable data root lies inside userData.
    expect(main).toMatch(/wipeContents\(userData, portableWdcDir \? \[basename\(portableWdcDir\)\] : \[\]/)
    const danger = (lang: string) => JSON.parse(read('src', 'locales', `${lang}.json`)).settings.danger
    expect(danger('en').factoryConfirm).toContain('Backups and binaries stay')
    expect(danger('cs').factoryConfirm).toContain('Zálohy a binárky zůstanou')
  })

  test('crash reports need consent in main, daemon and renderer', () => {
    const main = read('electron', 'main.ts')
    expect(main).toMatch(/if \(sentryStarted \|\| !sentryDsn \|\| !hasCrashReportConsent\(\)\) return/)
    expect(main).toMatch(/beforeSend\(event\) \{\s*if \(!hasCrashReportConsent\(\)\) return null/)
    expect(main).toMatch(/daemonSentryDsn && hasCrashReportConsent\(\)/)
    const renderer = read('src', 'main.ts')
    expect(renderer).toMatch(/if \(!state\?\.active\) return/)
    const settings = read('src', 'components', 'pages', 'Settings.vue')
    expect(settings).toContain('/api/telemetry/consent')
    expect(settings).not.toContain("'telemetry.enabled'")
  })

  test('no dead path fields; databases are managed on their own page', () => {
    // Neither the daemon nor any plugin reads paths.* or backup.dir.
    const settings = read('src', 'components', 'pages', 'Settings.vue')
    for (const key of ['paths.apache', 'paths.hostsFile', 'backup.dir']) expect(settings).not.toContain(`'${key}'`)
    expect(settings).toContain('systemInfo?.dataDir')
    expect(settings).toMatch(/route\.query\.tab === 'databases'[\s\S]*?router\.replace\('\/databases'\)/)
    expect(settings).not.toMatch(/method: 'DELETE'[\s\S]{0,80}api\/databases/)
  })

  test('the mode switch lets el-switch finish before the layout swaps', () => {
    // Emitting update:uiMode synchronously unmounted the switch before its
    // nextTick write to <input>: "Cannot set properties of null (setting 'checked')".
    const card = read('src', 'components', 'settings', 'easy', 'EasyGeneralSettings.vue')
    expect(card).toMatch(/@change="\(value: boolean\) => onModeChange\(value\)"/)
    expect(card).toMatch(/setTimeout\(\(\) => emit\('update:uiMode'/)
  })

  test('default PHP version is the one the PHP page sets, not a second copy', () => {
    const settings = read('src', 'components', 'pages', 'Settings.vue')
    expect(settings).toMatch(/installed\.find\(v => v\.isActive\)/)
    expect(settings).toMatch(/await setDefaultPhp\(version\)/)
    expect(settings).not.toContain('general.defaultPhp')
  })
})
