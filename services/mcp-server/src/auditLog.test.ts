/**
 * Unit tests for `wrapHandler()` — covers:
 *   1. Successful call propagates result + records ok audit row
 *   2. Failed call re-throws + records error audit row
 *   3. Audit POST failure does not break the wrapped handler
 *   4. Danger level is classified by static map (read default, override)
 *   5. Args are JSON-serialised + hashed
 */

import { describe, it, expect, vi, beforeEach } from 'vitest'

// daemonClient mock — wrapHandler imports it to fire the audit POST.
// Mock factory must be hoisted, so we capture the mock fn inside the
// factory closure and re-import it after vi.mock() resolves.
vi.mock('./daemonClient.js', () => ({
  daemonClient: {
    post: vi.fn(() => Promise.resolve({ id: 'mock-id' })),
  },
}))

// Import AFTER vi.mock so the wrap module sees the mocked client.
import { REDACTED, classify, isSecretKey, redactedJson, wrapHandler } from './auditLog.js'
import { resetIdentityForTests, setClientName } from './callerIdentity.js'
import { readFileSync } from 'node:fs'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { daemonClient } from './daemonClient.js'

const mockPost = vi.mocked(daemonClient.post)

interface AuditPostBody {
  toolName: string
  caller: string
  dangerLevel: string
  resultCode: string
  argsSummary: string
  argsHash: string
  durationMs: number
  sessionId: string
  errorMessage?: string
}

beforeEach(() => {
  mockPost.mockClear()
  mockPost.mockImplementation(() => Promise.resolve({ id: 'mock-id' }))
})

// Wait one microtask + a tick so the fire-and-forget POST scheduled in
// `finally` has a chance to run before assertions.
async function flush(): Promise<void> {
  await new Promise(resolve => setTimeout(resolve, 0))
}

function auditBody(callIndex = 0): AuditPostBody {
  return mockPost.mock.calls[callIndex]![1] as AuditPostBody
}

describe('wrapHandler', () => {
  it('propagates the original handler result', async () => {
    const original = vi.fn(async () => ({ content: [{ type: 'text', text: 'hi' }] }))
    const wrapped = wrapHandler('wdc_get_status', original)

    const result = await wrapped({})
    expect(result).toEqual({ content: [{ type: 'text', text: 'hi' }] })
    expect(original).toHaveBeenCalledOnce()
  })

  it('records ok audit row after success', async () => {
    const original = vi.fn(async () => ({ content: [] }))
    const wrapped = wrapHandler('wdc_get_status', original)

    await wrapped({ foo: 'bar' })
    await flush()

    expect(mockPost).toHaveBeenCalledOnce()
    const [path] = mockPost.mock.calls[0]!
    const body = auditBody()
    expect(path).toBe('/api/mcp/tool-calls')
    expect(body).toMatchObject({
      toolName: 'wdc_get_status',
      caller: 'mcp-server',
      dangerLevel: 'read',
      resultCode: 'ok',
      argsSummary: '{"foo":"bar"}',
    })
    // Hash should be 16-char hex (sha256 truncated).
    expect(body.argsHash).toMatch(/^[0-9a-f]{16}$/)
    // Duration is non-negative integer.
    expect(body.durationMs).toBeGreaterThanOrEqual(0)
    // Session id is a UUID generated at module load.
    expect(body.sessionId).toMatch(/^[0-9a-f-]{36}$/)
  })

  it('classifies destructive tools correctly', async () => {
    const original = vi.fn(async () => ({ content: [] }))
    const wrapped = wrapHandler('wdc_deploy_site', original)

    await wrapped({})
    await flush()

    expect(auditBody()).toMatchObject({
      toolName: 'wdc_deploy_site',
      dangerLevel: 'destructive',
    })
  })

  it('classifies mutate tools correctly', async () => {
    const original = vi.fn(async () => ({ content: [] }))
    const wrapped = wrapHandler('wdc_create_site', original)

    await wrapped({})
    await flush()

    expect(auditBody()).toMatchObject({
      dangerLevel: 'mutate',
    })
  })

  it('re-throws original errors and still records audit', async () => {
    const original = vi.fn(async () => {
      throw new Error('boom')
    })
    const wrapped = wrapHandler('wdc_smoke', original)

    await expect(wrapped({})).rejects.toThrow('boom')
    await flush()

    expect(mockPost).toHaveBeenCalledOnce()
    expect(auditBody()).toMatchObject({
      toolName: 'wdc_smoke',
      resultCode: 'error',
      errorMessage: 'boom',
    })
  })

  it('truncates args summary to 500 chars', async () => {
    const original = vi.fn(async () => ({ content: [] }))
    const wrapped = wrapHandler('wdc_smoke', original)

    const huge = { data: 'x'.repeat(2000) }
    await wrapped(huge)
    await flush()

    const summary = auditBody().argsSummary
    expect(summary.length).toBeLessThanOrEqual(500)
    expect(summary.endsWith('...')).toBe(true)
  })

  it('records error when handler returns isError=true (no throw)', async () => {
    // Regression for the 2026-05-07 audit gap: safe() in formatting.ts
    // catches every thrown daemon error and returns
    //   { isError: true, content: [{ type:'text', text:'Error: …' }] }
    // without rethrowing. Pre-fix this surfaced as resultCode='ok' in
    // the audit log, hiding every failure from operators.
    const original = vi.fn(async () => ({
      isError: true,
      content: [{ type: 'text', text: 'Error: Daemon request failed: 404 not found' }],
    }))
    const wrapped = wrapHandler('wdc_get_site', original)

    const result = await wrapped({ domain: 'phantom.loc' })
    // Result is still passed through unchanged — only the audit row downgrades.
    expect((result as { isError?: boolean }).isError).toBe(true)
    await flush()

    expect(mockPost).toHaveBeenCalledOnce()
    expect(auditBody()).toMatchObject({
      toolName: 'wdc_get_site',
      resultCode: 'error',
      errorMessage: expect.stringContaining('404'),
    })
  })

  it('does not break when audit POST fails', async () => {
    mockPost.mockImplementation(() => Promise.reject(new Error('relay down')))
    const original = vi.fn(async () => ({ content: [{ type: 'text', text: 'ok' }] }))
    const wrapped = wrapHandler('wdc_smoke', original)

    // Should still resolve with the original result despite POST failure.
    const result = await wrapped({})
    expect(result).toEqual({ content: [{ type: 'text', text: 'ok' }] })
    await flush()
    expect(mockPost).toHaveBeenCalledOnce()
  })
})

describe('audit summary redaction', () => {
  it.each([
    'password', 'Password', 'newPwd', 'newPassword', 'currentPwd', 'rootPassword',
    'apiToken', 'tunnelToken', 'intentToken', 'clientSecret', 'PWD', 'DB_PASS', 'APP_KEY', 'apiKey',
  ])('treats %s as a secret key', key => {
    expect(isSecretKey(key)).toBe(true)
  })

  it.each(['userName', 'host', 'database', 'privileges', 'sql', 'domain'])('keeps %s', key => {
    expect(isSecretKey(key)).toBe(false)
  })

  it('replaces secret values at any depth and keeps the rest', () => {
    const json = redactedJson({
      userName: 'app',
      password: 'hunter2-secret',
      nested: { rootPassword: 'r00t-pass', list: [{ apiToken: 'cf-token' }] },
      tunnelToken: { any: 'shape' },
    })
    expect(JSON.parse(json)).toEqual({
      userName: 'app',
      password: REDACTED,
      nested: { rootPassword: REDACTED, list: [{ apiToken: REDACTED }] },
      tunnelToken: REDACTED,
    })
    for (const secret of ['hunter2-secret', 'r00t-pass', 'cf-token', 'shape']) expect(json).not.toContain(secret)
  })

  it.each([
    "CREATE USER 'app'@'localhost' IDENTIFIED BY 'hunter2xx'",
    "ALTER USER app IDENTIFIED WITH mysql_native_password AS 'hunter2xx' REQUIRE NONE",
    "SET PASSWORD FOR 'app'@'%' = PASSWORD('hunter2xx')",
    'mysql://app:hunter2xx@127.0.0.1/shop',
  ])('redacts the secret inside %s', async sql => {
    const wrapped = wrapHandler('wdc_execute', vi.fn(async () => {
      throw new Error("You have an error near ''hunter2xx'' at line 1")
    }))
    await expect(wrapped({ sql })).rejects.toThrow()
    await flush()
    const body = auditBody()
    expect(JSON.stringify(body)).not.toContain('hunter2xx')
    expect(JSON.parse(body.argsSummary).sql.slice(0, 6)).toBe(sql.slice(0, 6))
    expect(body.errorMessage).toContain('You have an error')
  })

  it('never posts a password to the audit log, nor hashes it', async () => {
    const wrapped = wrapHandler('wdc_change_mysql_root_password', vi.fn(async () => ({ content: [] })))
    await wrapped({ currentPwd: 'old-secret-1', newPwd: 'new-secret-2', intentToken: 'intent.token.sig' })
    await flush()

    const body = auditBody()
    expect(JSON.parse(body.argsSummary)).toEqual({ currentPwd: REDACTED, newPwd: REDACTED, intentToken: REDACTED })
    expect(JSON.stringify(body)).not.toContain('secret-')

    // The hash is over the redacted arguments: different passwords, same hash.
    mockPost.mockClear()
    await wrapped({ currentPwd: 'other-1', newPwd: 'other-2', intentToken: 'intent.token.sig' })
    await flush()
    expect(auditBody().argsHash).toBe(body.argsHash)
  })
})

describe('audit caller and danger levels', () => {
  it('records the AI client named in the handshake as the caller', async () => {
    setClientName('Claude Code')
    try {
      await wrapHandler('wdc_get_status', vi.fn(async () => ({ content: [] })))({})
      await flush()
      expect(auditBody().caller).toBe('client:claude-code')
    } finally {
      resetIdentityForTests()
    }
  })

  // The Activity page counts and colours calls by these levels; they must
  // match the Type column of the README tool catalog.
  it('matches the tool types in the README', () => {
    const readme = readFileSync(join(dirname(fileURLToPath(import.meta.url)), '..', 'README.md'), 'utf8')
    const mismatches: string[] = []
    let seen = 0
    for (const line of readme.split(/\r?\n/)) {
      if (!line.startsWith('| `wdc_')) continue
      const cells = line.split('|').map((c) => c.trim()).filter(Boolean)
      const type = cells[cells.length - 1].replace(/\*/g, '').split(/[\s(,]/)[0]
      for (const [, tool] of cells[0].matchAll(/`(wdc_\w+)`/g)) {
        seen++
        if (classify(tool) !== type) mismatches.push(`${tool}: README ${type}, audit ${classify(tool)}`)
      }
    }
    expect(seen).toBeGreaterThan(100)
    expect(mismatches).toEqual([])
  })
})
