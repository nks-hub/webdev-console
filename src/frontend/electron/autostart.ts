import { execFile } from 'child_process'
import { mkdtempSync, rmSync, writeFileSync } from 'fs'
import { tmpdir, userInfo } from 'os'
import { join } from 'path'

// "Run at startup" on Windows. The app requires administrator rights, and Windows skips
// such programs in the Run registry key, so a sign-in task with the highest privileges
// starts it instead. build/installer.nsh removes the task on uninstall.
export const AUTOSTART_TASK = 'NKS WebDev Console'

const xml = (text: string): string =>
  text.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;')

/** Task definition: at sign-in of `user`, no time limit, also on battery, normal priority. */
export function autostartTaskXml(executable: string, args: string[], user: string): string {
  return `<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>${xml(user)}</UserId>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author">
      <UserId>${xml(user)}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>5</Priority>
    <Enabled>true</Enabled>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>${xml(executable)}</Command>
      <Arguments>${xml(args.join(' '))}</Arguments>
    </Exec>
  </Actions>
</Task>
`
}

function schtasks(args: string[]): Promise<{ ok: boolean; stdout: string; stderr: string }> {
  const exe = join(process.env.SystemRoot || 'C:\\Windows', 'System32', 'schtasks.exe')
  return new Promise((done) => {
    execFile(exe, args, { windowsHide: true, timeout: 15000 }, (err, stdout, stderr) =>
      done({ ok: !err, stdout: String(stdout), stderr: String(stderr) }))
  })
}

/** True when the task exists and nobody switched it off in Task Scheduler. */
export function isTaskEnabled(taskXml: string): boolean {
  const settings = taskXml.match(/<Settings>[\s\S]*<\/Settings>/)?.[0] ?? ''
  return settings !== '' && !/<Enabled>\s*false\s*<\/Enabled>/i.test(settings)
}

export async function autostartTaskEnabled(): Promise<boolean> {
  const { ok, stdout } = await schtasks(['/Query', '/TN', AUTOSTART_TASK, '/XML'])
  return ok && isTaskEnabled(stdout)
}

/** Registers or removes the task; throws with the system's message when Windows refuses. */
export async function setAutostartTask(enabled: boolean, executable: string, args: string[]): Promise<void> {
  if (!enabled) {
    if (!(await schtasks(['/Query', '/TN', AUTOSTART_TASK])).ok) return
    const removed = await schtasks(['/Delete', '/TN', AUTOSTART_TASK, '/F'])
    if (!removed.ok) throw new Error(removed.stderr.trim() || 'schtasks /Delete failed')
    return
  }
  const domain = process.env.USERDOMAIN
  const user = domain ? `${domain}\\${userInfo().username}` : userInfo().username
  const dir = mkdtempSync(join(tmpdir(), 'wdc-autostart-'))
  try {
    const file = join(dir, 'task.xml')
    writeFileSync(file, '\ufeff' + autostartTaskXml(executable, args, user), 'utf16le')
    const created = await schtasks(['/Create', '/TN', AUTOSTART_TASK, '/XML', file, '/F'])
    if (!created.ok) throw new Error(created.stderr.trim() || 'schtasks /Create failed')
  } finally {
    rmSync(dir, { recursive: true, force: true })
  }
}
