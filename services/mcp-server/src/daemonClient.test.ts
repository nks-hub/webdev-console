/**
 * Error text the agent sees when the daemon refuses a request. It must carry
 * every field the daemon sends (error, reason, detail, hint) and say what to
 * do next, or the agent cannot recover from an intent-gate refusal.
 */

import { mkdtempSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'

import { startTestDaemon, type Reply, type SeenRequest, type TestDaemon } from './testing/daemonServer.js'
import { DaemonClient, DaemonRequestError } from './daemonClient.js'

const err = (status: number, body: unknown) =>
  new DaemonRequestError(status, typeof body === 'string' ? body : JSON.stringify(body))

describe('DaemonRequestError', () => {
  it('combines error, reason and detail of an intent rejection', () => {
    const e = err(403, { error: 'intent_rejected', reason: 'domain_mismatch', detail: null })
    expect(e.message).toContain('403 intent_rejected — reason: domain_mismatch')
    expect(e.code).toBe('intent_rejected')
    expect(e.reason).toBe('domain_mismatch')
    expect(e.message).toMatch(/Next step: .*different target.*new confirmation/)
  })

  it.each([
    ['missing_token', /call wdc_request_confirmation first/],
    ['expired', /request a new confirmation/],
    ['already_used', /request a new confirmation/],
    ['kind_mismatch', /different operation/],
    ['host_mismatch', /different host/],
    ['signature_mismatch', /not valid/],
  ])('gives a next step for %s', (reason, next) => {
    const e = err(403, { error: 'intent_rejected', reason })
    expect(e.message).toContain(`reason: ${reason}`)
    expect(e.nextStep).toMatch(next)
    expect(e.message).toMatch(next)
  })

  it('tells the agent to wait for approval on 425 pending_confirmation', () => {
    const e = err(425, { error: 'intent_rejected', reason: 'pending_confirmation' })
    expect(e.status).toBe(425)
    expect(e.message).toMatch(/has not approved yet; ask them to approve the request in WDC, then retry with the same intentToken/)
  })

  it('treats a bare 425 as pending confirmation', () => {
    expect(err(425, '').reason).toBe('pending_confirmation')
  })

  it('explains the always_confirm detail', () => {
    const e = err(425, { error: 'intent_rejected', reason: 'pending_confirmation', detail: 'always_confirm' })
    expect(e.message).toMatch(/approve this kind of operation every time/)
  })

  it('points at WDC settings when MCP is disabled', () => {
    const e = err(404, { error: 'mcp_disabled' })
    expect(e.message).toContain('404 mcp_disabled')
    expect(e.message).toMatch(/enable MCP in WDC → Settings/)
  })

  it('surfaces the detail of an MCP-token policy refusal', () => {
    const e = err(403, { error: 'mcp_forbidden', detail: 'operator-only settings: mcp.enabled' })
    expect(e.message).toContain('mcp_forbidden — operator-only settings: mcp.enabled')
    expect(e.message).toMatch(/Next step: .*WDC app/)
  })

  it('shows the hint and capability of a disabled capability group', () => {
    const e = err(403, {
      error: 'mcp_capability_disabled',
      capability: 'databases.write',
      hint: 'Enable "Database changes" in WDC → Settings → MCP to let the agent do this.',
    })
    expect(e.message).toContain('mcp_capability_disabled — capability: databases.write')
    expect(e.message).toContain('Hint: Enable "Database changes" in WDC → Settings → MCP')
    expect(e.capability).toBe('databases.write')
    expect(e.hint).toMatch(/^Enable/)
  })

  it('still gives a next step for a disabled capability without a hint', () => {
    const e = err(403, { error: 'mcp_capability_disabled', capability: 'deploy' })
    expect(e.message).toMatch(/Next step: .*turned off for MCP in WDC/)
  })

  it('includes a hint field next to any error', () => {
    const e = err(400, { error: 'localPaths_required', detail: 'Provide localPaths', hint: 'Configure the host first' })
    expect(e.message).toContain('localPaths_required — Provide localPaths')
    expect(e.message).toContain('Hint: Configure the host first')
    expect(e.nextStep).toBeUndefined()
  })

  it('falls back to message and ProblemDetails title', () => {
    expect(err(500, { message: 'boom' }).message).toBe('Daemon request failed: 500 boom')
    expect(err(400, { title: 'One or more validation errors occurred.' }).message).toContain('validation errors')
  })

  it('keeps plain-text bodies, capped at 300 characters', () => {
    expect(err(502, 'Bad gateway').message).toBe('Daemon request failed: 502 Bad gateway')
    expect(err(500, 'x'.repeat(400)).message.length).toBeLessThan(400)
  })

  it('reports the status when the body is empty', () => {
    expect(err(404, '').message).toBe('Daemon request failed: 404 HTTP 404')
  })

  it('surfaces the capability with its setting key and the daemon hint', () => {
    const e = err(403, {
      error: 'mcp_capability_disabled',
      capability: 'database_admin',
      settingKey: 'mcp.capabilities.database_admin',
      detail: 'POST /api/plugins/mysql/reset-password',
      hint: 'Enable it in WDC → Settings → MCP (mcp.capabilities.database_admin).',
    })
    expect(e.message).toContain('mcp_capability_disabled')
    expect(e.message).toContain('capability: database_admin (mcp.capabilities.database_admin)')
    expect(e.message).toContain('Hint: Enable it in WDC → Settings → MCP')
    expect(e.settingKey).toBe('mcp.capabilities.database_admin')
  })

  it('surfaces the intent kind and target together with the next step', () => {
    const e = err(425, {
      error: 'intent_rejected',
      reason: 'pending_confirmation',
      intentKind: 'node_process',
      intentDomain: 'app.loc',
      hint: 'Ask the user to approve it',
    })
    expect(e.message).toContain('reason: pending_confirmation')
    expect(e.message).toContain('intent: kind node_process on app.loc')
    expect(e.message).toContain('Hint: Ask the user to approve it')
    expect(e.message).toMatch(/Next step: The user has not approved yet/)
    expect(e.intentKind).toBe('node_process')
    expect(e.intentDomain).toBe('app.loc')
  })

  it('does not repeat a detail equal to the error code', () => {
    const e = err(409, { error: 'already_confirmed', detail: 'already_confirmed' })
    expect(e.message).toBe('Daemon request failed: 409 already_confirmed')
  })
})

describe('DaemonClient.request', () => {
  let dir: string
  let portFile: string
  let client: DaemonClient
  let daemon: TestDaemon | undefined

  async function serve(reply: (req: SeenRequest) => Reply) {
    daemon = await startTestDaemon(reply)
    writeFileSync(portFile, `${daemon.port}\ntok\n`, { mode: 0o600 })
    return daemon
  }

  beforeEach(() => {
    dir = mkdtempSync(join(tmpdir(), 'wdc-mcp-client-'))
    portFile = join(dir, 'port')
    client = new DaemonClient([portFile])
  })

  afterEach(async () => {
    await daemon?.close()
    daemon = undefined
    rmSync(dir, { recursive: true, force: true })
  })

  it('throws a DaemonRequestError built from the response body', async () => {
    const d = await serve(() => ({ status: 403, body: JSON.stringify({ error: 'intent_rejected', reason: 'missing_token' }) }))
    await expect(client.delete('/api/sites/shop.loc')).rejects.toBeInstanceOf(DaemonRequestError)
    await expect(client.delete('/api/sites/shop.loc')).rejects.toThrow(/reason: missing_token[\s\S]*wdc_request_confirmation first/)
    expect(d.seen[0]).toMatchObject({ method: 'DELETE', url: '/api/sites/shop.loc' })
    expect(d.seen[0]!.headers.authorization).toBe('Bearer tok')
  })

  it('returns parsed JSON on success', async () => {
    await serve(() => ({ body: '{"ok":true}' }))
    await expect(client.get('/api/status')).resolves.toEqual({ ok: true })
  })

  it('returns null for 204', async () => {
    await serve(() => ({ status: 204 }))
    await expect(client.delete('/api/sites/shop.loc')).resolves.toBeNull()
  })

  it('reads the port file again after a 401', async () => {
    await serve(req => {
      if (req.headers.authorization === 'Bearer fresh') return { body: '{"ok":true}' }
      writeFileSync(portFile, `${daemon!.port}\nfresh\n`, { mode: 0o600 })
      return { status: 401 }
    })
    await expect(client.get('/api/status')).resolves.toEqual({ ok: true })
  })

  it('sends and receives raw bytes unchanged', async () => {
    const bytes = new Uint8Array([0x89, 0x50, 0xff, 0x00, 0x0a])
    const d = await serve(() => ({ contentType: 'application/sql', body: bytes }))
    expect(await client.getBytes('/api/databases/shop/export')).toEqual(bytes)
    await client.postText('/api/databases/shop/import', bytes, 'application/sql')
    expect(new Uint8Array(d.seen[1]!.body)).toEqual(bytes)
    expect(d.seen[1]!.headers['content-type']).toBe('application/sql')
  })

  it('tells a broken connection from a daemon that is not running', async () => {
    const d = await serve(() => ({ drop: true }))
    await expect(client.post('/api/binaries/install', { app: 'php' })).rejects.toThrow(/broke during POST \/api\/binaries\/install.*may have been carried out/)
    await d.close()
    daemon = undefined
    await expect(client.get('/api/status')).rejects.toThrow(/daemon is not running/)
  })
})
