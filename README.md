# Workspace Browser

**An agentic browser inside VS Code.**

Workspace Browser embeds a full Chromium browser inside VS Code tabs using Microsoft Playwright and CDP screencast. Pages load real URLs with native cookies and localStorage — no proxy tricks, no URL rewriting. An HTTP API gives Claude (or any agent) full control: navigate, execute JavaScript, read the DOM, and interact with pages programmatically.

> **Status:** Early development (v0.3.0). Functional for daily use, rough edges remain.

## Features

- **Embedded browsing** — Web pages render inside VS Code tabs via CDP screencast
- **Real URLs** — `window.location` shows the actual domain, not `localhost`
- **Per-domain isolation** — Each eTLD+1 gets its own BrowserContext (cookies, localStorage, cache)
- **Agent API** — HTTP endpoints for navigation, JS execution, and page interaction
- **Popup handling** — `target="_blank"` links open as new VS Code tabs
- **Context menus** — In-page right-click menus with shadow DOM support; Shift+right-click to force
- **Input forwarding** — Mouse, keyboard, scroll, clipboard (Ctrl+C/V/X)
- **Back/Forward** — Nav bar buttons and mouse back/forward buttons
- **Content filtering** — Optional uBlock Origin core sidecar for ad blocking
- **State persistence** — Cookies and localStorage survive across sessions
- **Pop-out mode** — Set `headless: false` for a separate browser window

## Requirements

- VS Code 1.80+
- .NET 10 SDK
- Microsoft Edge or Google Chrome
- [Bun](https://bun.sh) (optional, for content filtering sidecar)

## Quick Start

1. Clone this repository into your VS Code extensions directory or open it as a workspace
2. Reload Window (`Ctrl+Shift+P` → "Reload Window")
3. Press `Shift+Alt+W` or run "Browser: Open Browser" from the command palette

## Configuration

| Setting | Default | Description |
|---------|---------|-------------|
| `workspaceBrowser.homepage` | `https://claude.ai` | Default homepage URL |
| `workspaceBrowser.upstreamProxy` | *(empty)* | Upstream HTTP proxy (e.g. `http://proxy:8080`) |
| `workspaceBrowser.headless` | `true` | Embedded in VS Code tabs. Set `false` for separate window. |

## Agent API

The manager exposes an HTTP API on a localhost port (written to `.vscode/browser/manager.port`):

```bash
# Open a page
curl -X POST http://127.0.0.1:$PORT/_mgmt/tabs/my-tab \
  -H "Content-Type: application/json" \
  -d '{"url":"https://example.com"}'

# Execute JavaScript
curl -X POST http://127.0.0.1:$PORT/_mgmt/exec \
  -H "Content-Type: application/json" \
  -d '{"tabId":"my-tab","js":"document.title"}'

# Navigate
curl -X POST http://127.0.0.1:$PORT/_mgmt/navigate/my-tab \
  -H "Content-Type: application/json" \
  -d '{"url":"https://other-site.com"}'
```

See [ARCHITECTURE.md](ARCHITECTURE.md) for the full API reference.

## Documentation

- [ARCHITECTURE.md](ARCHITECTURE.md) — System design, components, data flow, API reference
- [ROADMAP.md](ROADMAP.md) — Planned features and priorities

## License

[MIT](LICENSE)
