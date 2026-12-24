import { expect, it, vi } from 'vitest'

vi.mock('../daemonClient.js', async (importOriginal) => ({
  ...(await importOriginal<object>()),
  daemonClient: (await import('../testing/recorder.js')).recorder.client,
}))

import { recorder } from '../testing/recorder.js'
import { fakeServer, resultBody } from '../testing/fakeServer.js'
import { registerComposerTools } from './composer.js'

it('wdc_composer_outdated leaves out packages that are up to date', async () => {
  recorder.reset(() => ({
    composerAvailable: true,
    installed: [
      { name: 'acme/current', version: '2.0', latest: '2.0', latestStatus: 'up-to-date' },
      { name: 'acme/old', version: '1.0', latest: '1.4', latestStatus: 'semver-safe-update' },
    ],
  }))
  const { server, call } = fakeServer()
  registerComposerTools(server, { readonly: true, deployScopes: ['*'] })

  expect(resultBody(await call('wdc_composer_outdated', { domain: 'shop.loc' }))).toMatchObject({
    composerAvailable: true,
    installed: [{ name: 'acme/old' }],
  })
})
