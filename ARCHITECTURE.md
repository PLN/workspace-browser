# Architecture

## System Overview

```
VS Code Extension (extension.js)
│
│  HTTP API (localhost)         WebSocket (screencast frames)
│  ┌────────────────────────────┐  ┌─────────────────────────┐
▼  ▼                            │  │                         │
Manager (C# / Kestrel)          │  │                         │
├── Playwright Browser ─────────┤  │                         │
│   ├── BrowserContext [example]│  │     VS Code Webview     │
│   │   ├── Page 1 ────────────►├──►     ┌── Nav bar         │
│   │   └── Page 2              │  │     ├── <canvas>        │
│   ├── BrowserContext [google] │  │     │   (JPEG frames)   │
│   │   └── Page 3              │  │     └── Input capture   │
│   └── ...                     │  │         │                │
├── ScreencastSession (CDP) ◄───┘  └─────────┘                │
│   ├── Page.startScreencast                                  │
│   ├── Input.dispatchMouseEvent  ◄───── mouse/key/wheel ─────┘
│   └── Input.dispatchKeyEvent
├── ContextRegistry (domain isolation)
├── DomainParser (eTLD+1 via public suffix list)
└── Sidecar (uBO-core, content filtering)
```

## Components

### Extension (`extension.js`)

Plain JavaScript VS Code extension (no npm dependencies). Responsibilities:
- Spawns the Manager process (`dotnet run`)
- Creates WebviewPanel per tab with nav bar + canvas
- Connects WebSocket to manager for screencast frame relay
- Forwards mouse/keyboard/wheel input via HTTP POST
- Handles clipboard bridge (Ctrl+C/V/X ↔ system clipboard)
- Listens for SSE popup events to create new tabs
- Polls for title/URL changes

### Manager (`manager/`)

C# Kestrel web server using Microsoft Playwright. Single process manages:
- **Browser lifecycle** — launches headless Edge/Chrome, manages shutdown
- **BrowserContext registry** — one context per eTLD+1 domain
- **Page management** — create, navigate, close pages
- **Screencast** — CDP frame streaming over WebSocket
- **Input dispatch** — CDP mouse/keyboard/wheel forwarding
- **State persistence** — Playwright StorageState (cookies + localStorage)
- **API endpoints** — all `/_mgmt/*` routes

### ScreencastSession (`manager/ScreencastSession.cs`)

Wraps a CDP session for one page:
- Starts `Page.startScreencast` with configurable quality/resolution
- Receives `Page.screencastFrame` events, writes base64 JPEG to a bounded channel
- Sends `Page.screencastFrameAck` for CDP flow control
- Dispatches `Input.dispatchMouseEvent`, `Input.dispatchKeyEvent`, `Input.insertText`
- Sets viewport via `Emulation.setDeviceMetricsOverride`

### ContextRegistry (`manager/SiloRegistry.cs`)

Manages per-domain browser contexts:
- Creates BrowserContext with isolated storage per eTLD+1 domain
- Restores state from `silos/{domain}/state.json` on creation
- Saves state on context shutdown
- Handles popup pages (target="_blank") — registers as new tabs, emits SSE
- Warm period — contexts with no tabs stay alive for 5 minutes before cleanup
- Injects context menu script into every page via `AddInitScriptAsync`

### DomainParser (`manager/DomainParser.cs`)

Extracts eTLD+1 domains using the public suffix list (Nager.PublicSuffix):
- `app.example.com` → `example.com`
- `mail.google.com` → `google.com`
- Downloads and caches the public suffix list (7-day TTL)

### Sidecar (`sidecar/`)

TypeScript service using uBlock Origin core (@gorhill/ubo-core):
- Loads filter lists (EasyList, EasyPrivacy, uBlock filters)
- Exposes `/filter/check?url=...&type=...&domain=...` endpoint
- Called from Playwright route handlers to block ads/trackers

## Data Flow

### Frame Path (browser → VS Code)
```
CDP Page.screencastFrame → base64 JPEG
  → ScreencastSession channel (bounded, 3 frames, drop oldest)
  → WebSocket text frame
  → Extension receives, posts to webview
  → Webview: new Image() → canvas.drawImage()
```

### Input Path (VS Code → browser)
```
Canvas mousedown/keydown event
  → Scale coordinates to viewport dimensions
  → postMessage to extension
  → HTTP POST /_mgmt/input/{tabId}
  → ScreencastSession.DispatchMouseAsync / DispatchKeyAsync
  → CDP Input.dispatchMouseEvent / Input.dispatchKeyEvent
```

### Exec Path (agent → browser → agent)
```
HTTP POST /_mgmt/exec {tabId, js}
  → page.EvaluateAsync<JsonElement>(js)
  → return JSON result
```

### Popup Path (browser → new VS Code tab)
```
Page opens target="_blank" link
  → Playwright page.Popup event fires
  → ContextRegistry registers popup as new tab
  → OnPopupTab event → SSE "popup" event
  → Extension receives SSE, calls createScreencastPanel()
  → New webview panel + screencast WebSocket
```

## API Reference

All endpoints are on `http://127.0.0.1:{port}` where port is written to `.vscode/browser/manager.port`.

| Endpoint | Method | Description |
|----------|--------|-------------|
| `/_discover` | GET | Returns `{port, type:"manager"}` |
| `/_mgmt/silos` | GET | List active browser contexts |
| `/_mgmt/silos` | POST | Get/create context for a URL |
| `/_mgmt/tabs` | GET | List all open tabs |
| `/_mgmt/tabs/{tabId}` | POST | Create a tab (body: `{url}`) |
| `/_mgmt/tabs/{tabId}` | DELETE | Close a tab |
| `/_mgmt/tabs/{tabId}/title` | GET | Get page title and URL |
| `/_mgmt/exec` | POST | Execute JS (body: `{tabId, js}`) |
| `/_mgmt/navigate/{tabId}` | POST | Navigate page (body: `{url}`) |
| `/_mgmt/screencast/{tabId}` | WS | Screencast frame stream |
| `/_mgmt/screencast/{tabId}/resize` | POST | Resize viewport (body: `{width, height}`) |
| `/_mgmt/input/{tabId}` | POST | Forward input event |
| `/_mgmt/open` | POST | Create context + tab + SSE event |
| `/_mgmt/events` | GET | SSE stream (popup notifications) |
| `/_mgmt/bookmarks` | GET/POST | Bookmarks CRUD |
| `/_mgmt/settings` | GET/POST | Settings CRUD |
| `/_mgmt/shutdown` | POST | Save state and exit |

## State Management

```
{workspace}/.vscode/browser/
├── manager.port              (runtime, deleted on exit)
├── config.json               (settings)
├── bookmarks.json            (bookmarks)
└── silos/
    ├── example.com/
    │   └── state.json        (Playwright StorageState: cookies + localStorage)
    ├── google.com/
    │   └── state.json
    └── ...
```

## Design Decisions

### Why Playwright (not raw CDP or Puppeteer)?

- .NET SDK fits the existing C# codebase
- BrowserContext provides built-in cookie/localStorage isolation
- StorageState gives free state persistence
- Route interception replaces the entire proxy layer
- Uses system Edge — no browser download needed

### Why CDP Screencast (not iframe proxy)?

The iframe proxy approach (`http://127.0.0.1:{port}/proxy?url=...`) has
fundamental limitations: `window.location` shows localhost, localStorage
is per-origin (changes with port), SPAs like Home Assistant store the
proxy URL in auth tokens. CDP screencast renders the real page in
headless mode and streams JPEG frames — the page sees its real URL.

### Why Per-Domain Contexts (not one shared context)?

Same isolation model as a real browser's profiles. `example.com` cookies
can't leak to `google.com`. Each domain gets its own localStorage,
cache, and service worker scope. State is persisted independently.
