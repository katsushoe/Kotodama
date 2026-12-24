# Configuration

[English](CONFIG.md) | [日本語](CONFIG.ja.md)

Kotodama reads only `<install directory>\config\kotodama.json`. The install directory is the `InstallDirectory` value that the MSI records under `HKCU\Software\Akatsukisoft\Kotodama`; without that value (for example, when Windows signs the user in with a temporary profile) it is `<folder>` if the running program is in `<folder>\bin` and `<folder>\config\kotodama.json` exists, and otherwise `C:\Kotodama`. Startup fails if this required file is missing, invalid JSON, or contains invalid settings. Environment variables, the working directory, and files in the same folder as the executable do not override it. MSI installs the initial file and preserves user changes during upgrade and uninstall.

## Settings

| JSON name | Type | Default | Meaning |
|---|---|---|---|
| `databasePath` | string | `<install directory>\data\kotodama.db` | SQLite knowledge graph and MCP usage logs. The MSI's initial file uses `..\data\kotodama.db` |
| `logDirectory` | string | `<install directory>\logs` | Daily logs. The MSI's initial file uses `..\logs` |
| `dreamTempStore` | string | `Default` | Dream staging: `Default`, `Memory`, `File` |
| `dreamIntervalSeconds` | positive integer | `3600` | Dream execution interval in seconds |
| `transport` | string | `http` | HTTP only; stdio was removed in 0.18.0 |
| `httpUrl` | string | `http://127.0.0.1:39280` | Loopback HTTP/HTTPS listener, without a path |
| `httpToken` | string or null | `null` | When set, MCP requests require Bearer authentication |
| `autoUpdate` | boolean | `true` | Check GitHub Releases and apply a verified newer MSI at tray startup |

Relative paths resolve against the configuration directory. The MCP endpoint is `httpUrl` + `/mcp`. Only loopback listeners are supported, including when authentication is enabled. Tokens are never logged. Restrict configuration-file access to trusted administrators when a token is set.

Right-click the Kotodama notification icon and choose Settings to edit values. Choose Restart afterward to apply changes. See [ADR-0003 (Japanese)](docs/decisions/ADR-0003-startup-update.ja.md) for update constraints.

## Tray MCP server menu

The notification icon tooltip identifies both the product and its state, for example, `Kotodama: MCP server running`. The MCP server submenu begins with a non-selectable `Kotodama` heading. The notification icon itself also shows the MCP server state as a white-ringed round lamp in its bottom-right corner, using the same colors as the table below; no lamp is shown while the state is unknown.

The existing menu order is preserved. MCP server appears above the separator before Exit. Its submenu contains a noninteractive status label, a separator, Check status, Start, and Stop. Both the parent item and status label display a 16×16 pill lamp. Windows UI culture selects the English resource for English; other cultures use the default Japanese resource.

| State | Classification | Lamp base color |
|---|---|---|
| Running | HTTP 2xx and JSON `status` equals `ok`; show `version` when supplied | Green RGB(40,190,70) |
| Not responding | A server process at the same installed executable path exists but Health fails to respond twice in a row | Yellow RGB(240,170,30) |
| Error | HTTP error, invalid JSON, status other than `ok`, or failed start/stop | Red RGB(215,50,45) |
| Stopped | No matching process and no Health response | Gray RGB(150,150,150) |
| Unknown | Not checked yet | The same gray as stopped |

Health uses the configured `httpUrl` + `/health`. Missing/unreadable settings, invalid JSON, non-HTTP(S), and non-loopback URLs fall back to `http://127.0.0.1:39280/health` for status checks only; required startup validation is unchanged. Health times out after two seconds (excluding the time to read the settings file) and returns only status and version without a token. Opening the submenu refreshes status. Check status also displays a balloon: information for running, warning otherwise. Without opening the menu, the tray also re-reads the status every 15 seconds and updates the icon and menu lamps when it changes. This periodic check shows no balloon, and its result is discarded while a start, stop, or check operation is running. To avoid reporting a brief delay on a busy PC as a failure, Not responding is shown only after two consecutive checks without a response. After the first one, the periodic check keeps the current status, logs that it did so, and decides at the next check. Opening the submenu and Check status immediately check once more instead. Each status change writes one log line with the previous and new state and its trigger (`poll`, `menu`, `check`, `start`, `stop`, or `exit`); a change found by the periodic check but discarded because an operation is running is logged too.

The tray launches the adjacent `Kotodama.exe` as a separate HTTP host. It does not operate Task Scheduler or the legacy Windows service. Only processes whose full executable path matches are managed. Start is disabled while running and Stop while stopped. Startup polls Health every 0.5 seconds for up to 20 seconds and reports an error if readiness is not reached.

Stop requires confirmation with No selected by default. It disconnects every Codex and Claude Code session using Kotodama until the server starts again. An installation-specific named event requests graceful shutdown. After at most ten seconds, any remaining matching processes are terminated; failure to stop is an error. Start and Stop remain disabled during an operation, and results appear as balloons. Stopping the server leaves the tray running. Restart also asks for stop confirmation. Exit and automatic updates stop the server before closing the tray. See [ADR-0004 (Japanese)](docs/decisions/ADR-0004-tray-server-process.ja.md) for the architecture decision.

## CLI

`Kotodama call <tool> <arguments.json>` connects using the same `httpUrl` and `httpToken`. `Kotodama backup <output.db>` backs up the configured database. There are no CLI-specific configuration overrides. See [knowledge tags and CLI (Japanese)](KNOWLEDGE_TAGS.ja.md).

Codex `~/.codex/config.toml` and Claude Code `~/.claude/settings.json` belong to those clients. They are updated only when configuring or removing Kotodama integration.
