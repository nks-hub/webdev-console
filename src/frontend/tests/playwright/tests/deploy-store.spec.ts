import { createPinia, setActivePinia } from 'pinia'
import { test, expect } from './_fixtures'
import { useDeployStore } from '../../../src/stores/deploy'

// Drives the deploy store the way App.vue does: SSE payloads in, state out.

const reply = (status: number, body: unknown) =>
  async () => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

test.describe('Deploy store', () => {
  const realFetch = globalThis.fetch
  test.beforeEach(() => {
    setActivePinia(createPinia())
    // The API client asks the preload bridge for the daemon port and token.
    Object.assign(globalThis, { window: { daemonApi: { getPort: () => 1, getToken: () => 't' }, location: { search: '' } } })
  })
  test.afterEach(() => {
    globalThis.fetch = realFetch
    Reflect.deleteProperty(globalThis, 'window')
  })

  test('a deploy started elsewhere belongs to its site from the first event', () => {
    const store = useDeployStore()
    store.handleStartedEvent({ deployId: 'd1', domain: 'shop.loc', host: 'production' })
    store.handlePhaseEvent({ deployId: 'd1', phase: 'Building', message: 'copying' })
    const run = store.runs.get('d1')!
    expect([run.domain, run.host, run.latestPhase]).toEqual(['shop.loc', 'production', 'Building'])
  })

  test('a run first seen mid-way learns its site when it ends', () => {
    const store = useDeployStore()
    store.handlePhaseEvent({ deployId: 'd1', phase: 'Switching' })
    store.handleCompleteEvent({ deployId: 'd1', success: true, domain: 'shop.loc', host: 'staging' })
    const run = store.runs.get('d1')!
    expect([run.domain, run.host, run.success]).toEqual(['shop.loc', 'staging', true])
  })

  test('opening a running deploy from the history does not show it as failed', async () => {
    globalThis.fetch = reply(200, { deployId: 'd1', finalPhase: 'Building', success: false, startedAt: 'x', error: null })
    const store = useDeployStore()
    await store.loadAndOpenHistorical('shop.loc', 'd1', 'production')
    expect(store.activeRun).toMatchObject({ isTerminal: false, success: null })
  })

  test('the reason of a failed deploy is read from the daemon answer', async () => {
    globalThis.fetch = reply(200, { deployId: 'd1', finalPhase: 'Failed', success: false, startedAt: 'x', error: 'no space left' })
    const store = useDeployStore()
    await store.loadAndOpenHistorical('shop.loc', 'd1', 'production')
    expect(store.activeRun).toMatchObject({ isTerminal: true, success: false, latestMessage: 'no space left' })
  })

  test('a refused rollback throws the reason and leaves the run as it was', async () => {
    globalThis.fetch = reply(409, { error: 'rollback_failed', detail: 'There is no previous release to roll back to.' })
    const store = useDeployStore()
    store.handleStartedEvent({ deployId: 'd1', domain: 'shop.loc', host: 'production' })
    store.handleCompleteEvent({ deployId: 'd1', success: true })
    await expect(store.rollback('shop.loc', 'd1')).rejects.toThrow(/^There is no previous release/)
    expect(store.runs.get('d1')!.latestPhase).toBe('Done')
  })
})
