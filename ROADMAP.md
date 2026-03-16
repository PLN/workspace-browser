# Roadmap

## Tier 1 — Daily Usability

Core improvements for comfortable daily browsing.

- [ ] **Keyboard conflict resolution** — VS Code intercepts Ctrl+P, Ctrl+W, F1, etc. before they reach the browser canvas. Add `when`-clause context keys and/or a "browser focus mode" that surrenders shortcuts.
- [ ] **Cursor sync** — Mirror the page's cursor style (pointer, text, wait) on the canvas. Currently always shows `default`.
- [ ] **Find in page** — Ctrl+F search within the browser tab. Use CDP `DOM.performSearch` or a custom overlay.
- [ ] **Download handling** — Headless browser downloads go nowhere. Intercept via Playwright, save to workspace, notify user.
- [ ] **Upload / file picker** — `<input type="file">` needs bridging to VS Code's file picker.
- [ ] **State cleanup** — Reorganize `.vscode/browser/` folder structure. Clean hierarchy with simple data types that sync easily across machines.
- [ ] **Performance tuning** — Adaptive frame quality based on content change rate. Throttle static pages, boost during interaction.

## Tier 2 — Power Features

Deeper browser capabilities.

- [ ] **Extension support** — Load browser extensions (Dark Reader, uBlock Origin) via Playwright persistent contexts with `--load-extension`.
- [ ] **Tab chrome** — Visual tab bar within the webview showing all open browser tabs. Drag to reorder, middle-click to close, tab overflow.
- [ ] **State sync across machines** — Mergeable JSON state files for cookies, bookmarks, and localStorage. Support the same workspace open on two machines.
- [ ] **Media support** — Audio routing from headless browser to system audio. Video performance optimization. Mic/camera bridging for WebRTC.
- [ ] **Print / PDF** — `page.pdf()` is trivial with Playwright. Expose via context menu and Ctrl+P.
- [ ] **Error recovery** — Browser crash detection and automatic restart. Restore open tabs from saved state.

## Tier 3 — Claude Integration

The "agentic" in "agentic browser" — making pages readable and controllable by AI agents.

- [ ] **Structured page reading** — Use Playwright's accessibility tree (`page.accessibility.snapshot()`) for semantic page understanding beyond raw HTML.
- [ ] **Action recording** — Record user interactions as replayable scripts. "Watch me do this, then repeat it."
- [ ] **Web automation** — "Fill out this form", "monitor this dashboard and alert me when X changes", "scrape this table into CSV".
- [ ] **Visual page analysis** — Screenshot + multimodal LLM understanding for pages that resist DOM inspection.

## Tier 4 — Infrastructure

Production readiness.

- [ ] **VS Code Marketplace packaging** — Proper `.vsix` build, marketplace listing, auto-update.
- [ ] **CI/CD** — Build validation, automated testing, release pipeline.
- [ ] **Cross-platform testing** — Linux and macOS support verification. Headless mode on servers.
- [ ] **Resource management** — Memory limits per context, tab hibernation for background tabs, process monitoring.
- [ ] **Request logging and diagnostics** — Network request log, performance metrics, error tracking for debugging.

## Completed

- [x] **Playwright-based browser engine** — Replaced proxy/iframe approach with real Chromium via Microsoft Playwright
- [x] **CDP screencast embedding** — Browser content rendered inside VS Code tabs via JPEG frame streaming
- [x] **Per-domain BrowserContext isolation** — Separate cookies, localStorage, cache per eTLD+1 domain
- [x] **Right-click context menu** — In-page context menus with shadow DOM traversal for link/image detection
- [x] **Shift+right-click forced menu** — Bypasses site-level context menu blocking via `elementFromPoint`
- [x] **Popup / new-tab handling** — `target="_blank"` links open as new VS Code tabs via SSE notification
- [x] **Back/Forward mouse buttons** — Mouse buttons 3/4 mapped to history navigation
- [x] **Clipboard bridge** — Ctrl+C/V/X bridged between VS Code system clipboard and headless browser
- [x] **URL bar navigation** — Type URLs, press Enter to navigate
- [x] **Title and URL polling** — Tab title and URL bar update from page state every 2 seconds
- [x] **State persistence** — Playwright StorageState saves cookies and localStorage per domain
- [x] **Warm period** — Idle contexts stay alive for 5 minutes before cleanup
- [x] **Content filtering sidecar** — uBlock Origin core engine for ad/tracker blocking
- [x] **Domain parser** — eTLD+1 extraction via public suffix list (Nager.PublicSuffix)
