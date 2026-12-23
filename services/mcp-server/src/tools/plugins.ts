// Plugin management — list, enable/disable, marketplace install.
import { z } from 'zod'
import { McpServer } from '@modelcontextprotocol/sdk/server/mcp.js'

import { daemonClient } from '../daemonClient.js'
import type { RegisterOptions } from '../index.js'
import { IntentTokenSchema, intentHeaders } from './confirmation.js'
import { safe } from '../formatting.js'
import { ConfirmYesSchema, capabilityNote } from '../schemas.js'

// Installing and uninstalling plugins are the daemon's plugin_install capability.
const PLUGIN_INSTALL = capabilityNote('Plugin install and uninstall')

const PluginIdSchema = z
  .string()
  .min(1)
  .max(128)
  .regex(/^[a-zA-Z0-9._-]+$/, {
    message: 'Plugin id allows only [a-zA-Z0-9._-]',
  })
  // Reject "." and ".." — the character class above accepts them as valid,
  // but sending them into a URL path segment invites traversal even when
  // the server-side router normalizes, so hard-fail at the MCP edge.
  .refine((s) => s !== '.' && s !== '..' && !s.includes('..'), {
    message: 'Plugin id must not be "." / ".." or contain ".."',
  })
  .describe('Plugin id like "nks.wdc.apache"')

const PluginDownloadUrlSchema = z
  .string()
  .url()
  .refine((s) => /^https?:\/\//i.test(s), {
    message: 'Plugin download URL must use http:// or https:// scheme',
  })
  .describe('HTTPS URL (http://localhost permitted for dev)')

export function registerPluginsTools(server: McpServer, opts: RegisterOptions): void {
  server.registerTool(
    'wdc_list_plugins',
    {
      title: 'List plugins',
      description:
        'List all loaded WDC plugins with id, name, version, enabled state, ' +
        'capabilities, supported platforms, and UI definition.',
      inputSchema: {},
      annotations: {
        readOnlyHint: true,
        destructiveHint: false,
        idempotentHint: true,
        openWorldHint: false,
      },
    },
    async () => safe(() => daemonClient.get('/api/plugins')),
  )

  server.registerTool(
    'wdc_get_plugin_marketplace',
    {
      title: 'Get plugin marketplace',
      description:
        'Fetch the plugin marketplace catalog (third-party plugins available for install).\n\n' +
        'Returns: { source, reachable, count, plugins: [...] }.',
      inputSchema: {},
      annotations: {
        readOnlyHint: true,
        destructiveHint: false,
        idempotentHint: true,
        openWorldHint: true,
      },
    },
    async () => safe(() => daemonClient.get('/api/plugins/marketplace')),
  )

  if (opts.readonly) return

  server.registerTool(
    'wdc_enable_plugin',
    {
      title: 'Enable plugin',
      description:
        'Enable a previously-disabled plugin by id. The plugin services start participating ' +
        'in the dashboard + Start All flow.\n\nArgs:\n  id: Plugin id.',
      inputSchema: {
        id: PluginIdSchema,
      },
      annotations: {
        readOnlyHint: false,
        destructiveHint: false,
        idempotentHint: true,
        openWorldHint: false,
      },
    },
    async ({ id }) => safe(() => daemonClient.post(`/api/plugins/${encodeURIComponent(id)}/enable`)),
  )

  server.registerTool(
    'wdc_disable_plugin',
    {
      title: 'Disable plugin',
      description:
        'Disable a plugin so its services are hidden from the dashboard and skipped by ' +
        'Start All. Plugin DLL stays loaded — only user-visible state changes.\n\n' +
        'Args:\n  id: Plugin id.',
      inputSchema: {
        id: PluginIdSchema,
      },
      annotations: {
        readOnlyHint: false,
        destructiveHint: false,
        idempotentHint: true,
        openWorldHint: false,
      },
    },
    async ({ id }) =>
      safe(() => daemonClient.post(`/api/plugins/${encodeURIComponent(id)}/disable`)),
  )

  server.registerTool(
    'wdc_install_plugin_from_marketplace',
    {
      title: 'Install plugin from marketplace',
      description:
        'Download and install the plugin version listed in the marketplace catalog. The daemon ' +
        'takes the archive and its hash from the catalog and refuses any other. It needs a ' +
        'restart after the install for the plugin to be active.\n\n' +
        `${PLUGIN_INSTALL} Each install needs the user's approval: ` +
        'wdc_request_confirmation(operation: "plugin_install", target: id).\n\n' +
        'Args:\n  id: Plugin id.\n  downloadUrl, sha256: Optional; when given they must match the catalog entry.',
      inputSchema: {
        id: PluginIdSchema,
        downloadUrl: PluginDownloadUrlSchema.optional(),
        sha256: z
          .string()
          .regex(/^[0-9a-fA-F]{64}$/, 'sha256 must be 64 hex characters')
          .optional()
          .describe('SHA-256 of the plugin archive, from the marketplace entry'),
        intentToken: IntentTokenSchema,
      },
      annotations: {
        readOnlyHint: false,
        destructiveHint: false,
        idempotentHint: false,
        openWorldHint: true,
      },
    },
    async ({ id, downloadUrl, sha256, intentToken }) =>
      safe(() =>
        daemonClient.post(
          '/api/plugins/install',
          { id, ...(downloadUrl && { downloadUrl }), ...(sha256 && { sha256 }) },
          intentHeaders(intentToken),
        ),
      ),
  )

  server.registerTool(
    'wdc_uninstall_plugin',
    {
      title: 'Uninstall plugin (destructive)',
      description:
        'DESTRUCTIVE: Remove an installed plugin from disk. Disable it first (wdc_disable_plugin); the ' +
        'daemon refuses while it is enabled or while an enabled plugin depends on it. The plugin stays ' +
        'loaded until the daemon restarts.\n\n' +
        `${PLUGIN_INSTALL} Each uninstall needs the user's approval: ` +
        'wdc_request_confirmation(operation: "plugin_uninstall", target: id).\n\n' +
        'Args:\n  id: Plugin id.\n  confirm: Must be "YES".\n  intentToken: Approved intent.\n\n' +
        'Returns: the daemon\'s result, including restartRequired.',
      inputSchema: {
        id: PluginIdSchema,
        confirm: ConfirmYesSchema,
        intentToken: IntentTokenSchema,
      },
      annotations: { readOnlyHint: false, destructiveHint: true, idempotentHint: false, openWorldHint: false },
    },
    async ({ id, intentToken }) =>
      safe(() => daemonClient.delete(`/api/plugins/${encodeURIComponent(id)}`, intentHeaders(intentToken))),
  )
}
