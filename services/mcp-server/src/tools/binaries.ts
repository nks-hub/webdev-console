// Binary catalog + install/uninstall.
import { z } from 'zod'
import { McpServer } from '@modelcontextprotocol/sdk/server/mcp.js'

import { daemonClient } from '../daemonClient.js'
import type { RegisterOptions } from '../index.js'
import { IntentTokenSchema, intentHeaders } from './confirmation.js'
import { safe } from '../formatting.js'
import { ConfirmYesSchema } from '../schemas.js'

const AppNameSchema = z
  .string()
  .min(1)
  .describe('App identifier like "apache", "php", "mysql", "node", "mkcert"')

const VersionSchema = z
  .string()
  .min(1)
  .describe('Full version string like "2.4.62" — must match a catalog entry')

export function registerBinariesTools(server: McpServer, opts: RegisterOptions): void {
  server.registerTool(
    'wdc_list_catalog',
    {
      title: 'List binary catalog',
      description:
        'Binary versions this machine can install, from the catalog API (Apache, PHP, MySQL, MariaDB, Nginx, ' +
        'Caddy, mkcert, Mailpit, Redis, cloudflared, Node.js, ...).\n\n' +
        'Args:\n  app: Only this app, with full release details.\n\n' +
        'Returns: without app { apps: { <app>: [versions] } }, with app an array of BinaryRelease objects.',
      inputSchema: { app: AppNameSchema.optional() },
      annotations: {
        readOnlyHint: true,
        destructiveHint: false,
        idempotentHint: true,
        openWorldHint: true,
      },
    },
    async ({ app }) =>
      safe(async () => {
        if (app) return daemonClient.get(`/api/binaries/catalog/${encodeURIComponent(app)}?currentPlatform=true`)
        const releases = await daemonClient.get<Array<{ app: string; version: string }>>(
          '/api/binaries/catalog?currentPlatform=true',
        )
        // Versions only: the full list of releases does not fit in one answer.
        const apps: Record<string, string[]> = {}
        for (const r of releases) (apps[r.app] ??= []).push(r.version)
        return { apps }
      }),
  )

  server.registerTool(
    'wdc_list_installed_binaries',
    {
      title: 'List installed binaries',
      description:
        'List all currently installed binaries with app name, version, install path, ' +
        'and detected executable.',
      inputSchema: {},
      annotations: {
        readOnlyHint: true,
        destructiveHint: false,
        idempotentHint: true,
        openWorldHint: false,
      },
    },
    async () => safe(() => daemonClient.get('/api/binaries/installed')),
  )

  if (opts.readonly) return

  server.registerTool(
    'wdc_refresh_catalog',
    {
      title: 'Refresh binary catalog',
      description:
        'Force a refresh of the binary catalog cache from the configured catalog API URL. ' +
        'Returns the new release count and last-fetch timestamp. Changes only the cached catalog, ' +
        'not installed binaries.',
      inputSchema: {},
      annotations: {
        // It rewrites the catalog cache (a POST), so it is not read-only and
        // is left out in --readonly mode.
        readOnlyHint: false,
        destructiveHint: false,
        idempotentHint: true,
        openWorldHint: true,
      },
    },
    async () => safe(() => daemonClient.post('/api/binaries/catalog/refresh')),
  )

  server.registerTool(
    'wdc_install_binary',
    {
      title: 'Install binary from catalog',
      description:
        'Download and extract a binary from the catalog. Synchronous — returns when ' +
        'extraction completes. Use wdc_list_catalog first to find valid {app, version} pairs.\n\n' +
        'Needs the user\'s approval: wdc_request_confirmation(operation: "binary_install", target: app), ' +
        'then pass the approved intentToken.\n\n' +
        'Args:\n  app: App identifier.\n  version: Full version string.\n  intentToken: Approved intent.',
      inputSchema: {
        app: AppNameSchema,
        version: VersionSchema,
        intentToken: IntentTokenSchema,
      },
      annotations: {
        readOnlyHint: false,
        destructiveHint: false,
        idempotentHint: true,
        openWorldHint: true,
      },
    },
    async ({ app, version, intentToken }) =>
      safe(() => daemonClient.post('/api/binaries/install', { app, version }, intentHeaders(intentToken))),
  )

  server.registerTool(
    'wdc_uninstall_binary',
    {
      title: 'Uninstall binary (destructive)',
      description:
        'DESTRUCTIVE: Remove an installed binary version. Sites currently using it will ' +
        'fail to start until reconfigured.\n\n' +
        'Needs the user\'s approval: wdc_request_confirmation(operation: "binary_uninstall", ' +
        'target: "<app> <version>"), then pass the approved intentToken.\n\n' +
        'Args:\n  app: App identifier.\n  version: Version to remove.\n  confirm: Must be "YES".\n' +
        '  intentToken: Approved intent.\n\n' +
        'You MUST list sites that use this binary before passing confirm="YES".',
      inputSchema: {
        app: AppNameSchema,
        version: VersionSchema,
        confirm: ConfirmYesSchema,
        intentToken: IntentTokenSchema,
      },
      annotations: {
        readOnlyHint: false,
        destructiveHint: true,
        idempotentHint: true,
        openWorldHint: false,
      },
    },
    async ({ app, version, intentToken }) =>
      safe(() =>
        daemonClient.delete(
          `/api/binaries/${encodeURIComponent(app)}/${encodeURIComponent(version)}`,
          intentHeaders(intentToken),
        ),
      ),
  )

}
