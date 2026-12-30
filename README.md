# NKS WebDev Console

[![Build & Release](https://github.com/nks-hub/webdev-console/actions/workflows/build.yml/badge.svg)](https://github.com/nks-hub/webdev-console/actions/workflows/build.yml)
[![CI](https://github.com/nks-hub/webdev-console/actions/workflows/ci.yml/badge.svg)](https://github.com/nks-hub/webdev-console/actions/workflows/ci.yml)
[![Latest Release](https://img.shields.io/github/v/release/nks-hub/webdev-console?label=release)](https://github.com/nks-hub/webdev-console/releases)
[![License](https://img.shields.io/badge/license-MIT-green.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/.NET-9.0-512BD4)](https://dotnet.microsoft.com/)
[![Electron](https://img.shields.io/badge/Electron-44-47848F)](https://www.electronjs.org/)
[![Vue 3](https://img.shields.io/badge/Vue-3-42b883)](https://vuejs.org/)
[![Cross-platform](https://img.shields.io/badge/platform-Windows%20%7C%20macOS%20%7C%20Linux-blue)](https://github.com/nks-hub/webdev-console/releases)

> Local development environment for **Windows, macOS, and Linux** that manages Apache, PHP, MySQL/MariaDB, SSL, mail catching, Redis, Node, Cloudflare tunnels and DNS for `.local` / `.test` domains, as an alternative to MAMP PRO, XAMPP, WampServer and Laragon.

![Overview page of NKS WebDev Console 0.5.6 with the Czech interface: running services with their ports and versions, and a stopped PostgreSQL service with its error](assets/screenshots/overview.webp)

## Features

- 🖥️ **Cross-platform** - Windows (NSIS + portable), macOS (DMG + ZIP, Apple Silicon), Linux (AppImage)
- 🧩 **Plugin daemon** - Apache, PHP, MySQL, MariaDB, SSL (mkcert), Mailpit, Redis, Node, Caddy, Cloudflare and Hosts editor loaded as isolated `.NET 9` plugin DLLs
- 🐘 **Per-site PHP** - each site can pin its own PHP version, INI overrides (memory, timeouts, upload limits, Xdebug, OPcache, extensions) and Apache Fcgid timeouts
- 🚚 **MAMP PRO migration** - `wdc migrate --from mamp` reads MAMP PRO's SQLite database (or classic MAMP vhost files) and creates the sites with their document root, PHP version, aliases and SSL switch. Databases and certificates are not copied
- 🎛️ **Three interfaces** - Electron GUI, `wdc` CLI and REST API with Bearer-token auth
- 🤖 **MCP server** - 108 tools for Claude Code or any MCP client, shipped with the app: sites, databases, services, SSL, plugins, backups, Cloudflare tunnels, deployments. Every tool call is logged and shown in the GUI's MCP → Activity tab (24h timeline, top tools, p50/p95/p99 latency, CSV export). See `src/daemon/NKS.WebDevConsole.Daemon/Mcp/README.md` for the operator guide.
- ☁️ **Cloudflare** - tunnels, DNS records and routes via `cloudflared`
- 🔐 **Elevated on Windows** - one UAC prompt at launch, no per-operation prompts for hosts-file edits
- 📦 **Self-contained daemon** - .NET 9 published with `--self-contained`, no separate runtime install needed
- 🧪 **Type checking** - strict TypeScript on the frontend, `nullable enable` on the backend, over 1,300 xUnit tests

## Requirements

### Running the pre-built app

- **Windows** 10 / 11 (x64), administrator rights for hosts-file editing
- **macOS** 14+ (Apple Silicon, arm64)
- **Linux**: any glibc 2.28+ distribution (Ubuntu 22.04+, Debian 12+, Fedora 38+)

### Building from source

| Tool     | Version | Notes                                                |
| -------- | ------- | ---------------------------------------------------- |
| .NET SDK | 9.0+    | macOS: `brew install dotnet@9`                       |
| Node.js  | 22.12+  | Minimum for Electron 44; CI uses 22 and 24           |
| Git      | any     |                                                      |

## Installation

### Pre-built releases

Download the latest installer from [GitHub Releases](https://github.com/nks-hub/webdev-console/releases):

- Windows: `NKS-WebDev-Console-<version>-setup-x64.exe` (NSIS) or `*-portable-x64.exe` (keeps its data in a `data` folder next to the .exe and does not update itself)
- macOS: `NKS-WebDev-Console-<version>-mac-arm64.dmg` or `*.zip`
- Linux: `NKS-WebDev-Console-<version>-linux-x86_64.AppImage`

### From source

```bash
git clone https://github.com/nks-hub/webdev-console.git
cd webdev-console

# 1. Build the .NET solution (daemon + plugin SDK + tests)
dotnet build WebDevConsole.sln -c Release

# 2. Install frontend dependencies (~150 MB Electron binary on first run)
cd src/frontend
npm install

# 3. Build the platform installer
npm run dist          # Windows (NSIS + portable)
npm run dist:mac      # macOS (DMG + ZIP)
npm run dist:linux    # Linux (AppImage)
```

Output lands in `src/frontend/release/`.

## Quick Start

Download the installer for your system from [GitHub Releases](https://github.com/nks-hub/webdev-console/releases) (file names are listed under [Installation](#installation)) and start the app. On Windows it asks for administrator rights once, at launch.

On first launch a setup wizard lets you install Apache, PHP, MySQL and mkcert. The site below needs Apache, PHP 8.3 and mkcert.

Create your first site (with the app running, see [CLI](#cli) for installing `wdc`):

```bash
wdc sites create --domain my-app.local --docroot "$HOME/Sites/my-app.local" --php 8.3 --ssl
wdc services start apache
```

In PowerShell use `--docroot "$HOME\Sites\my-app.local"`. A missing document root is created.

Open `https://my-app.local/`. The site is served from the document root with PHP 8.3 through Apache + mod_fcgid and a mkcert-signed SSL certificate.

## Usage

### CLI

Every installer includes `wdc`, a self-contained single-file binary (System.CommandLine) that sits in the app's `resources/cli` folder. It talks to the running daemon, so start the app first.

- **Windows installer:** `<install dir>\resources\cli\wdc.exe`. The installer adds that folder to your user `PATH` (per-user install) or the system `PATH` (all-users install) and removes it on uninstall. Open a new terminal afterwards. The portable build does not touch `PATH`.
- **macOS:** `/Applications/NKS WebDev Console.app/Contents/Resources/cli/wdc`. Not on `PATH`; the installer leaves your shell profile alone.
- **Linux (AppImage):** `resources/cli/wdc` inside the image. Run `./NKS-WebDev-Console-*.AppImage --appimage-extract` once, then use `squashfs-root/resources/cli/wdc`. Not on `PATH`.

On macOS and Linux link it yourself once, for example:

```bash
sudo ln -s "/Applications/NKS WebDev Console.app/Contents/Resources/cli/wdc" /usr/local/bin/wdc
```

The default Windows install dir is `%LOCALAPPDATA%\Programs\NKS WebDev Console` (per-user) or `C:\Program Files\NKS WebDev Console` (all users). From a source checkout, `dotnet run --project src/daemon/NKS.WebDevConsole.Cli -- <command>` runs the same CLI.

```bash
wdc status                                    # daemon and service overview
wdc sites                                     # list all sites
wdc sites create --domain my-app.local \
                 --docroot "$HOME/Sites/my-app.local" --php 8.3 --ssl
wdc services start apache
wdc databases                                 # list databases
wdc binaries catalog                          # available PHP / Apache / MySQL versions
wdc doctor                                    # 13 health checks
wdc sites --json                              # machine-readable output for scripts
```

`wdc --help` lists every command. Output is a table in a terminal and tab-separated lines when piped.

### REST API + auth

The daemon writes its listening port + fresh Bearer token at startup:

| OS      | Port file                          |
| ------- | ---------------------------------- |
| Windows | `%TEMP%\nks-wdc-daemon.port`       |
| macOS   | `$TMPDIR/nks-wdc-daemon.port`      |
| Linux   | `/tmp/nks-wdc-daemon.port`         |

Format: line 1 = port (e.g. `5000`), line 2 = base64 token. The token rotates on every restart.

The Windows portable build, and any instance started with `WDC_INSTANCE=<id>`, uses `nks-wdc-daemon-<id>.port` instead, so it runs next to an installed copy.

```bash
PORT=$(sed -n 1p $TMPDIR/nks-wdc-daemon.port)
TOKEN=$(sed -n 2p $TMPDIR/nks-wdc-daemon.port)
curl -H "Authorization: Bearer $TOKEN" http://localhost:$PORT/api/status
# → {"status":"running","version":"0.2.3","plugins":13,"uptime":215437}
```

OpenAPI spec is exposed at `/openapi/v1.json`.

### MCP server (Claude Code, Claude Desktop, Cursor)

The installer ships the MCP server as `resources/mcp-server/index.js`. Open
**AI clients (MCP)** in the app: the **Connect an AI client** card has the
MCP switch, live status, a connection test and copy buttons with the exact
path for your install. For Claude Code it is:

```bash
claude mcp add --scope user nks-wdc -- node "<WDC resources>/mcp-server/index.js"
```

Options go before the server name and `--` separates the server command.
This needs Node.js 18+ on `PATH`; without Node.js the card switches to
running the server with the WDC binary itself (see
[services/mcp-server/README.md](services/mcp-server/README.md#without-nodejs)).
Claude Desktop (`claude_desktop_config.json`) and Cursor (`.cursor/mcp.json`)
take the same `mcpServers` entry:

```json
{ "mcpServers": { "nks-wdc": { "command": "node", "args": ["<WDC resources>/mcp-server/index.js"] } } }
```

From a source checkout, build the server and point the client at it:

```bash
cd services/mcp-server
npm install && npm run build      # or `npm run bundle` for the single-file build in dist-bundle/
claude mcp add --scope user nks-wdc -- node "$(pwd)/dist/index.js"
```

MCP must be enabled (the switch on the AI clients (MCP) page or in
Settings → AI clients (MCP)); while it is off the daemon refuses every
request made with the MCP token (`mcp_disabled`).

| Module       | Tools | Examples                                                         |
| ------------ | ----- | ---------------------------------------------------------------- |
| sites        | 14    | list, create, update, duplicate, delete, metrics, logs, rollback |
| services     | 8     | list, start, stop, restart, logs, config                         |
| system       | 3     | status, system_info, recent_activity                             |
| databases    | 12    | list, create, drop, browse, query, execute, export, import       |
| mysql        | 7     | list, create, set_password, grant, drop, root password           |
| ssl          | 4     | list_certs, install_ca, generate_cert, revoke_cert               |
| php          | 3     | list_versions, list_extensions, toggle_extension                 |
| composer     | 5     | status, outdated, install, require, remove                       |
| node         | 4     | list, start, restart, stop                                       |
| hosts        | 2     | list, flush_dns                                                  |
| binaries     | 5     | list_catalog, list_installed, install, uninstall, refresh        |
| plugins      | 6     | list, marketplace, enable, disable, install, uninstall           |
| backup       | 6     | create, list, stats, restore, delete                             |
| settings     | 2     | get, update                                                      |
| cloudflare   | 9     | config, zones, DNS records, tunnels                              |
| deploy       | 16    | targets, releases, intents, deploy, rollback, groups, snapshots  |
| confirmation | 2     | request_confirmation, get_confirmation_status                    |

Destructive operations need the operator's approval in WDC: the agent calls
`wdc_request_confirmation`, the user approves the banner (or a trust rule on
the MCP → Rules tab approves it), then the agent repeats the operation with
the returned intent token. With `--readonly` the server leaves out every mutating tool (49 tools remain).

### MAMP PRO migration

```bash
wdc migrate --from mamp --dry-run    # list the sites it finds
wdc migrate --from mamp              # create them in WDC
```

Reads MAMP PRO's `%APPDATA%\Appsolute\MAMPPRO\userdb\mamp.db` and the vhost files of classic MAMP, and never writes to them. Sites that already exist in WDC are skipped. Move databases with `mysqldump` or the import on the Databases page; SSL sites get a new certificate from WDC.

## Architecture

```
webdev-console/
├── src/
│   ├── daemon/                              # C# .NET 9
│   │   ├── NKS.WebDevConsole.Daemon         # ASP.NET Core REST service
│   │   ├── NKS.WebDevConsole.Core           # shared services + models
│   │   ├── NKS.WebDevConsole.Cli            # `wdc` CLI (System.CommandLine)
│   │   └── NKS.WebDevConsole.Plugin.SDK     # plugin contract
│   └── frontend/                            # Electron 44 + Vue 3 + Element Plus
├── services/
│   └── mcp-server/                          # TypeScript stdio MCP server (108 tools)
├── tests/                                   # xUnit tests (Daemon + Core)
├── scripts/                                 # build helpers
└── .github/workflows/                       # CI matrix — Windows, macOS, Linux
```

### Related repositories

NKS WebDev Console ships as four co-operating public repositories:

| Repo | Purpose |
|------|---------|
| [`nks-hub/webdev-console`](https://github.com/nks-hub/webdev-console) | This repo: daemon, CLI, Electron frontend, Plugin SDK |
| [`nks-hub/webdev-console-plugins`](https://github.com/nks-hub/webdev-console-plugins) | 16 official plugins (Apache, PHP, MySQL, …) |
| [`nks-hub/webdev-console-binaries`](https://github.com/nks-hub/webdev-console-binaries) | Versioned runtime binaries (PHP, Apache, Nginx, Caddy, …) |
| [`nks-hub/wdc-catalog-api`](https://github.com/nks-hub/wdc-catalog-api) | FastAPI catalog + config-sync service |

A single `v*` tag push to this repo triggers **Build & Release** (Win/macOS/Linux installers), **Publish Plugin SDK** (GitHub Packages NuGet), **Defender Submission** and **Release Security Scan** in parallel.

## Development

### Run from source

Start the daemon and the Electron frontend with hot reload:

```bash
# Terminal 1: daemon
dotnet run --project src/daemon/NKS.WebDevConsole.Daemon

# Terminal 2: Electron with hot reload
cd src/frontend && npm run dev
```

On Windows, `run.cmd` from the repo root does both (supports `--no-build`, `--daemon-only`, `--frontend-only`).

### Tests

```bash
dotnet test WebDevConsole.sln                        # daemon + core
cd services/mcp-server && npm ci && npm test         # MCP server (vitest)
```

### Cutting a release

```bash
git tag v0.2.3
git push --tags
```

GitHub Actions builds all three platforms and uploads to Releases. macOS code-signing uses `CSC_LINK` + `CSC_KEY_PASSWORD` secrets when present; notarization uses an App Store Connect API key (`APPLE_API_KEY_B64`, `APPLE_API_KEY_ID`, `APPLE_API_ISSUER`) and `APPLE_TEAM_ID`. The release stays a draft until all three platforms are built and uploaded.

### CI matrix

| OS             | Daemon RID  | Output                                            |
| -------------- | ----------- | ------------------------------------------------- |
| `windows-2022` | `win-x64`   | `*-setup-x64.exe` (NSIS) + `*-portable-x64.exe`   |
| `macos-15`     | `osx-arm64` | `*-mac-arm64.dmg` + `*-mac-arm64.zip`             |
| `ubuntu-24.04` | `linux-x64` | `*.AppImage`                                      |

## Contributing

Contributions are welcome! For major changes, please open an issue first. Keep `dotnet test` and the frontend build green; CI runs the matrix build for all three platforms.

1. Fork the repository
2. Create your feature branch (`git checkout -b feature/amazing-feature`)
3. Commit your changes (`git commit -m 'feat: description'`)
4. Push to the branch (`git push origin feature/amazing-feature`)
5. Open a Pull Request

## Support

- 📧 **Email:** dev@nks-hub.cz
- 🐛 **Bug reports:** [GitHub Issues](https://github.com/nks-hub/webdev-console/issues)
- ⭐ **Stars:** if you use NKS WebDev Console, a star on GitHub helps other people find it.

## License

MIT License — see [LICENSE](LICENSE) for details.

## Star history

[![Star History Chart](https://api.star-history.com/svg?repos=nks-hub/webdev-console&type=Date)](https://www.star-history.com/?repos=nks-hub%2Fwebdev-console&type=date)

---

<p align="center">
  Made with ❤️ by <a href="https://github.com/nks-hub">NKS Hub</a>
</p>
