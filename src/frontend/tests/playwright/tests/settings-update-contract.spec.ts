import { test, expect } from './_fixtures'
import { readFileSync } from 'node:fs'
import { join, resolve } from 'node:path'
import { compareSemver, versionCore } from '../../../src/utils/semver'

// Settings → Update shows what electron-updater is doing and installs
// through it. It used to compare 0.5.0 against the running 0.5.0-<sha>
// (a "new version" every time), had no link to the updater at all and
// "Download and install" only opened the setup .exe in a browser.

const root = process.cwd()
const read = (...parts: string[]) => readFileSync(join(resolve(root), ...parts), 'utf-8')

test.describe('Settings update contract', () => {
  test('a build of the latest release is not offered that release again', () => {
    expect(compareSemver(versionCore('0.5.0'), versionCore('0.5.0-6e25b70'))).toBe(0)
    expect(compareSemver(versionCore('0.5.1'), versionCore('0.5.0-6e25b70'))).toBe(1)
    const settings = read('src', 'components', 'pages', 'Settings.vue')
    expect(settings).toMatch(/compareSemver\(versionCore\(latestVersion\.value\), versionCore\(currentVersion\.value\)\)/)
  })

  test('main pushes updater state and installs on request', () => {
    const main = read('electron', 'main.ts')
    expect(main).toMatch(/win\.webContents\.send\('updater-status', updaterState\)/)
    expect(main).toMatch(/autoUpdater\.on\('download-progress'[\s\S]*?setUpdaterState\(\{/)
    expect(main).toMatch(/autoUpdater\.on\('error'[\s\S]*?setUpdaterState\(\{ status: 'error'/)
    expect(main).toMatch(/ipcMain\.handle\('updater-install'[\s\S]*?installUpdateAndRestart\(\)/)
    const preload = read('electron', 'preload.ts')
    expect(preload).toMatch(/ipcRenderer\.on\('updater-status', listener\)/)
    expect(preload).toMatch(/updaterInstall: \(\): Promise<boolean> => ipcRenderer\.invoke\('updater-install'\)/)
  })

  test('an update that does not start gives the app and the daemon back', () => {
    const main = read('electron', 'main.ts')
    const install = main.slice(main.indexOf('async function installUpdateAndRestart'), main.indexOf('async function setupAutoUpdater'))
    // quitAndInstall() does not throw: it emits 'error' and returns.
    expect(install).toMatch(/electronAutoUpdater\.on\('error', recover\)[\s\S]*?quitAndInstall\(/)
    expect(install).toMatch(/const recover = [\s\S]*?isQuitting = false\s*restartDaemonManually\(\)/)
    expect(install).toMatch(/setTimeout\(\(\) => recover\(/)
    expect(main).toMatch(/autoUpdater\.on\('update-available'[\s\S]{0,250}?updateDownloaded = false/)
  })

  test('the app comes back after "Restart and install" and stays closed after a quit', () => {
    const main = read('electron', 'main.ts')
    expect(main).toContain("quitAndInstall(true, process.platform !== 'win32')")
    expect(main).toMatch(/autoInstallOnAppQuit = true\s*process\.env\[INSTALL_ON_QUIT_ENV\] = '1'/)
    expect(main).toMatch(/delete process\.env\[INSTALL_ON_QUIT_ENV\][\s\S]*?quitAndInstall\(/)
    const nsh = read('build', 'installer.nsh')
    expect(nsh).toMatch(/ReadEnvStr \$R0 "WDC_UPDATE_ON_QUIT"\s*\$\{if\} \$R0 != "1"\s*ExecShell "open"/)
    expect(main).toContain("INSTALL_ON_QUIT_ENV = 'WDC_UPDATE_ON_QUIT'")
  })

  test('the single-file portable .exe is portable and starts by double click', () => {
    const main = read('electron', 'main.ts')
    expect(main).toMatch(/portableExeDir = app\.isPackaged \? process\.env\.PORTABLE_EXECUTABLE_DIR/)
    expect(main).toMatch(/isPortable = !!portableExeDir/)
    expect(main).toContain("join(portableExeDir ?? appInstallDir, 'data')")
    expect(main).toMatch(/packedFile = process\.env\.APPIMAGE \|\| process\.env\.PORTABLE_EXECUTABLE_FILE/)
    expect(read('electron-builder.yml')).toMatch(/portable:[^:]*?requestExecutionLevel: admin/)
  })

  test('the update tab never opens a raw installer', () => {
    const settings = read('src', 'components', 'pages', 'Settings.vue')
    expect(settings).not.toMatch(/openExternal\(updateCheck\.downloadUrl\)/)
    const card = read('src', 'components', 'settings', 'easy', 'EasyUpdateSettings.vue')
    expect(card).toMatch(/updater\?\.status === 'downloaded'[\s\S]*?emit\('install'\)/)
    expect(card).not.toContain('downloadUrl')
  })

  // 0.5.0 and 0.5.1 shipped a publisherName their installers did not match,
  // so every download failed the signature check and the tab showed only
  // the raw error with no way forward.
  test('a failed updater offers the release page and says why', () => {
    const main = read('electron', 'main.ts')
    expect(main).toMatch(/autoUpdater\.on\('error'[\s\S]*?errorCode: \(error as \{ code\?: string \} \| null\)\?\.code \?\? null/)
    const card = read('src', 'components', 'settings', 'easy', 'EasyUpdateSettings.vue')
    expect(card).toMatch(/v-else-if="manualOnly && \(hasUpdate \|\| updater\?\.status === 'error'\)"[\s\S]*?emit\('openRelease'\)/)
    expect(card).toContain("updater.errorCode === 'ERR_UPDATER_INVALID_SIGNATURE'")
    const settings = read('src', 'components', 'pages', 'Settings.vue')
    expect(settings).toMatch(/u\.status === 'downloaded' \|\| u\.status === 'error'\) \? u\.version/)
    for (const lang of ['cs', 'en']) {
      const update = JSON.parse(read('src', 'locales', `${lang}.json`)).settings.update
      expect(update.errorHint.signature).toBeTruthy()
      expect(update.errorHint.generic).toBeTruthy()
      expect(update.errorDetail).toBeTruthy()
    }
  })

  // v0.5.4 test build: "current v0.5.4" next to "latest v0.5.3, up to date".
  test('a build ahead of the newest release says so instead of "up to date"', () => {
    expect(compareSemver(versionCore('0.5.3'), versionCore('0.5.4-a5b25f8c'))).toBe(-1)
    const card = read('src', 'components', 'settings', 'easy', 'EasyUpdateSettings.vue')
    expect(card).toMatch(/compareSemver\(versionCore\(props\.latestVersion\), versionCore\(props\.currentVersion\)\) < 0/)
    expect(card).toMatch(/<el-tag v-else-if="newerBuild" type="info"[\s\S]*?settings\.update\.newerBuild/)
    // The tag is words: it must not inherit the mono font of the version number.
    expect(card).toMatch(/<span class="mono">v\{\{ latestVersion \}\}<\/span>\s*<el-tag v-if="hasUpdate"/)
    for (const lang of ['cs', 'en'])
      expect(JSON.parse(read('src', 'locales', `${lang}.json`)).settings.update.newerBuild).toBeTruthy()
  })

  // Simple mode: a link to an Advanced-only section showed "These settings are
  // only in Advanced mode" above the General panel, as if General were meant.
  test('the advanced-only banner names the section and first-row panels do not scroll the title away', () => {
    const settings = read('src', 'components', 'pages', 'Settings.vue')
    expect(settings).toMatch(/\$t\('settings\.simple\.hiddenTab', \{ name: hiddenTabLabel \}\)/)
    expect(settings).toMatch(/if \(panel\) setTimeout\(\(\) => revealPanel\(panel\), 100\)/)
    // Measured from the page top, so a page left scrolled down by an earlier
    // link still goes back up for a first-row panel (round 8: 093, 096).
    expect(settings).toMatch(/el\.getBoundingClientRect\(\)\.top - scroller\.getBoundingClientRect\(\)\.top \+ scroller\.scrollTop/)
    expect(settings).toMatch(/if \(offset < window\.innerHeight \* 0\.6\) \(scroller \?\? window\)\.scrollTo\(\{ top: 0, behavior: 'smooth' \}\)\s*else el\.scrollIntoView/)
    for (const lang of ['cs', 'en'])
      expect(JSON.parse(read('src', 'locales', `${lang}.json`)).settings.simple.hiddenTab).toContain('{name}')
  })
})
