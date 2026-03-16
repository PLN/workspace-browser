// @ts-check
const vscode = require("vscode");
const { spawn } = require("child_process");
const path = require("path");
const fs = require("fs");
const http = require("http");
const crypto = require("crypto");

/** @type {import("child_process").ChildProcess | null} */
let managerProcess = null;

/** @type {number} */
let managerPort = 0;

/** @type {Array<() => void>} */
let managerReadyCallbacks = [];

/** @type {string} */
let storageDir = "";

/** @type {number} */
let tabCounter = 0;

/**
 * Per-tab tracking: webview panel + socket for screencast frames.
 * @type {Map<string, { panel: vscode.WebviewPanel, socket: import("net").Socket | null }>}
 */
const tabs = new Map();

/**
 * @param {vscode.ExtensionContext} context
 */
function activate(context) {
	const config = vscode.workspace.getConfiguration("workspaceBrowser");
	const homepage = config.get("homepage", "https://www.google.com");
	const extensionDir = context.extensionPath;
	storageDir = getStorageDir();

	startManager(extensionDir);

	context.subscriptions.push(
		vscode.commands.registerCommand("workspaceBrowser.open", () => {
			openUrl(homepage);
		}),

		vscode.commands.registerCommand("workspaceBrowser.openUrl", async () => {
			const url = await vscode.window.showInputBox({
				prompt: "Enter URL",
				placeHolder: "https://example.com",
				validateInput: (value) => {
					if (!value) return "URL is required";
					if (!value.startsWith("http://") && !value.startsWith("https://"))
						return "URL must start with http:// or https://";
					return null;
				}
			});
			if (url) openUrl(url);
		})
	);
}

function deactivate() {
	for (const [, tab] of tabs) {
		if (tab.socket) tab.socket.destroy();
	}
	tabs.clear();

	if (managerProcess) {
		httpPost(`http://127.0.0.1:${managerPort}/_mgmt/shutdown`, "{}");
		setTimeout(() => {
			if (managerProcess && !managerProcess.killed) managerProcess.kill();
		}, 5000);
	}
}

function getStorageDir() {
	const folders = vscode.workspace.workspaceFolders;
	if (folders && folders.length > 0)
		return path.join(folders[0].uri.fsPath, ".vscode", "browser");
	return path.join(require("os").tmpdir(), "vscode-browser");
}

/**
 * @param {string} extensionDir
 */
function startManager(extensionDir) {
	const managerDir = path.join(extensionDir, "manager");
	const upstreamProxy = vscode.workspace.getConfiguration("workspaceBrowser").get("upstreamProxy", "");
	const headless = vscode.workspace.getConfiguration("workspaceBrowser").get("headless", true);
	const args = ["run", "--project", managerDir, "--", storageDir];
	if (upstreamProxy) args.push(upstreamProxy);
	else args.push("");  // placeholder so headless is at correct index
	args.push(headless ? "headless" : "headed");

	managerProcess = spawn("dotnet", args, {
		stdio: ["ignore", "pipe", "pipe"],
		windowsHide: true
	});

	managerProcess.stdout?.on("data", (data) => {
		for (const line of data.toString().split("\n")) {
			const trimmed = line.trim();
			if (!trimmed) continue;
			console.log(`[manager] ${trimmed}`);
			if (trimmed.startsWith("MANAGER_PORT:")) {
				const port = parseInt(trimmed.substring(13), 10);
				if (port > 0) {
					managerPort = port;
					console.log(`[workspace-browser] Manager on port ${managerPort}`);
					writePortFile(port);
					const cbs = managerReadyCallbacks.splice(0);
					for (const cb of cbs) cb();
					// Connect SSE for popup notifications
					setTimeout(() => connectSse(), 500);
				}
			}
		}
	});

	managerProcess.stderr?.on("data", (data) => {
		const line = data.toString().trim();
		if (line) console.error(`[manager] ${line}`);
	});

	managerProcess.on("exit", (code) => {
		console.log(`[manager] exited with code ${code}`);
		managerProcess = null;
	});
}

/** @param {number} port */
function writePortFile(port) {
	try {
		if (!fs.existsSync(storageDir)) fs.mkdirSync(storageDir, { recursive: true });
		fs.writeFileSync(path.join(storageDir, "manager.port"), port.toString());
	} catch (err) {
		console.error("[workspace-browser] Failed to write port file:", err);
	}
}

// =============================================================================
// Open URL — create tab + webview panel + screencast
// =============================================================================

/** @param {string} url */
function openUrl(url) {
	if (!managerPort) {
		vscode.window.withProgress(
			{ location: vscode.ProgressLocation.Notification, title: "Starting browser..." },
			() => new Promise((resolve) => {
				const timeout = setTimeout(() => {
					managerReadyCallbacks = managerReadyCallbacks.filter((cb) => cb !== ready);
					vscode.window.showWarningMessage("Browser failed to start");
					resolve(undefined);
				}, 30000);
				const ready = () => { clearTimeout(timeout); resolve(undefined); openUrl(url); };
				managerReadyCallbacks.push(ready);
			})
		);
		return;
	}

	const tabId = `tab-${++tabCounter}`;

	httpPost(`http://127.0.0.1:${managerPort}/_mgmt/tabs/${tabId}`, JSON.stringify({ url }), (err, data) => {
		if (err || !data) {
			vscode.window.showErrorMessage(`Failed to open: ${err || "no response"}`);
			return;
		}
		try {
			const info = JSON.parse(data);
			createScreencastPanel(tabId, info.url || url, info.title || info.domain);
		} catch (e) {
			vscode.window.showErrorMessage(`Failed to parse: ${e}`);
		}
	});
}

// =============================================================================
// Webview panel with screencast canvas
// =============================================================================

/**
 * @param {string} tabId
 * @param {string} url
 * @param {string} domain
 */
function createScreencastPanel(tabId, url, domain) {
	const panel = vscode.window.createWebviewPanel(
		"workspaceBrowser",
		domain || "Browser",
		vscode.ViewColumn.One,
		{
			enableScripts: true,
			retainContextWhenHidden: true
		}
	);

	panel.webview.html = getScreencastHtml(url);

	tabs.set(tabId, { panel, socket: null });

	// Handle messages from webview
	panel.webview.onDidReceiveMessage(async (msg) => {
		switch (msg.type) {
			case "ready":
				// Webview reports its dimensions — start screencast
				connectScreencast(tabId, panel, msg.width, msg.height);
				break;

			case "resize":
				httpPost(
					`http://127.0.0.1:${managerPort}/_mgmt/screencast/${tabId}/resize`,
					JSON.stringify({ width: msg.width, height: msg.height })
				);
				break;

			case "mouse":
			case "key":
				httpPost(
					`http://127.0.0.1:${managerPort}/_mgmt/input/${tabId}`,
					JSON.stringify(msg)
				);
				break;

			case "navigate":
				if (msg.url) {
					httpPost(
						`http://127.0.0.1:${managerPort}/_mgmt/navigate/${tabId}`,
						JSON.stringify({ url: msg.url }),
						(err, data) => {
							if (!err && data) {
								try {
									const resp = JSON.parse(data);
									if (resp.url) panel.webview.postMessage({ type: "urlChanged", url: resp.url });
								} catch { }
							}
						}
					);
				}
				break;

			case "back":
				httpPost(`http://127.0.0.1:${managerPort}/_mgmt/exec`,
					JSON.stringify({ tabId, js: "history.back()" }));
				break;

			case "forward":
				httpPost(`http://127.0.0.1:${managerPort}/_mgmt/exec`,
					JSON.stringify({ tabId, js: "history.forward()" }));
				break;

			case "refresh":
				httpPost(`http://127.0.0.1:${managerPort}/_mgmt/exec`,
					JSON.stringify({ tabId, js: "location.reload()" }));
				break;

			case "copy":
				// Get selected text from the page
				httpPost(`http://127.0.0.1:${managerPort}/_mgmt/exec`,
					JSON.stringify({ tabId, js: "window.getSelection().toString()" }),
					async (err, data) => {
						if (!err && data) {
							try {
								const resp = JSON.parse(data);
								if (resp.result) await vscode.env.clipboard.writeText(resp.result);
							} catch { }
						}
					});
				break;

			case "paste":
				{
					const text = await vscode.env.clipboard.readText();
					if (text) {
						httpPost(
							`http://127.0.0.1:${managerPort}/_mgmt/input/${tabId}`,
							JSON.stringify({ type: "insertText", text })
						);
					}
				}
				break;

			case "forceContextMenu":
				httpPost(`http://127.0.0.1:${managerPort}/_mgmt/exec`,
					JSON.stringify({ tabId, js: `window.__showContextMenu(${msg.x}, ${msg.y})` }));
				break;

			case "cut":
				httpPost(`http://127.0.0.1:${managerPort}/_mgmt/exec`,
					JSON.stringify({ tabId, js: "window.getSelection().toString()" }),
					async (err, data) => {
						if (!err && data) {
							try {
								const resp = JSON.parse(data);
								if (resp.result) {
									await vscode.env.clipboard.writeText(resp.result);
									httpPost(`http://127.0.0.1:${managerPort}/_mgmt/exec`,
										JSON.stringify({ tabId, js: "document.execCommand('delete')" }));
								}
							} catch { }
						}
					});
				break;

		}
	});

	// Poll for title + URL changes
	const titleInterval = setInterval(() => {
		if (!tabs.has(tabId)) { clearInterval(titleInterval); return; }
		httpGet(`http://127.0.0.1:${managerPort}/_mgmt/tabs/${tabId}/title`, (err, data) => {
			if (err || !data) return;
			try {
				const info = JSON.parse(data);
				if (info.title && info.title !== panel.title) panel.title = info.title;
				if (info.url) panel.webview.postMessage({ type: "urlChanged", url: info.url });
			} catch { }
		});
	}, 2000);

	// Cleanup on close
	panel.onDidDispose(() => {
		clearInterval(titleInterval);
		const tab = tabs.get(tabId);
		if (tab?.socket) tab.socket.destroy();
		tabs.delete(tabId);
		httpRequest("DELETE", `http://127.0.0.1:${managerPort}/_mgmt/tabs/${tabId}`);
	});
}

/**
 * Connects a raw WebSocket for screencast frame streaming (no 'ws' npm dependency).
 * @param {string} tabId
 * @param {vscode.WebviewPanel} panel
 * @param {number} width
 * @param {number} height
 */
function connectScreencast(tabId, panel, width, height) {
	const tab = tabs.get(tabId);
	if (!tab) return;

	if (tab.socket) tab.socket.destroy();

	const key = crypto.randomBytes(16).toString("base64");
	const req = http.request({
		hostname: "127.0.0.1",
		port: managerPort,
		path: `/_mgmt/screencast/${tabId}`,
		method: "GET",
		headers: {
			"Connection": "Upgrade",
			"Upgrade": "websocket",
			"Sec-WebSocket-Key": key,
			"Sec-WebSocket-Version": "13"
		}
	});

	req.on("upgrade", (res, socket, head) => {
		console.log(`[screencast] Connected for ${tabId}`);
		tab.socket = socket;

		// Send initial config as first WS frame
		wsSendText(socket, JSON.stringify({ width, height, quality: 80 }));

		// Buffer for reading WS frames
		let buffer = Buffer.alloc(0);

		socket.on("data", (chunk) => {
			buffer = Buffer.concat([buffer, chunk]);

			// Parse WebSocket frames
			while (buffer.length >= 2) {
				const firstByte = buffer[0];
				const secondByte = buffer[1];
				const masked = (secondByte & 0x80) !== 0;
				let payloadLen = secondByte & 0x7f;
				let offset = 2;

				if (payloadLen === 126) {
					if (buffer.length < 4) break;
					payloadLen = buffer.readUInt16BE(2);
					offset = 4;
				} else if (payloadLen === 127) {
					if (buffer.length < 10) break;
					payloadLen = Number(buffer.readBigUInt64BE(2));
					offset = 10;
				}

				if (masked) offset += 4;
				if (buffer.length < offset + payloadLen) break;

				const payload = buffer.subarray(offset, offset + payloadLen);
				if (masked) {
					const maskKey = buffer.subarray(offset - 4, offset);
					for (let i = 0; i < payload.length; i++)
						payload[i] ^= maskKey[i & 3];
				}

				const opcode = firstByte & 0x0f;
				if (opcode === 1) {
					// Text frame — base64 JPEG
					const frame = payload.toString("utf8");
					panel.webview.postMessage({ type: "frame", data: frame });
				} else if (opcode === 8) {
					// Close frame
					socket.destroy();
					return;
				}
				// Ping (9) → send pong
				if (opcode === 9) {
					const pong = Buffer.alloc(2);
					pong[0] = 0x8a; // FIN + pong
					pong[1] = 0;
					socket.write(pong);
				}

				buffer = buffer.subarray(offset + payloadLen);
			}
		});

		socket.on("close", () => {
			console.log(`[screencast] Disconnected for ${tabId}`);
			tab.socket = null;
			if (tabs.has(tabId)) {
				setTimeout(() => {
					if (tabs.has(tabId)) connectScreencast(tabId, panel, width, height);
				}, 2000);
			}
		});

		socket.on("error", (err) => {
			console.error(`[screencast] Error:`, err.message);
		});
	});

	req.on("error", (err) => {
		console.error(`[screencast] Connect error:`, err.message);
		setTimeout(() => {
			if (tabs.has(tabId)) connectScreencast(tabId, panel, width, height);
		}, 3000);
	});

	req.end();
}

/**
 * Send a text frame over a raw WebSocket connection (client-side, masked).
 * @param {import("net").Socket} socket
 * @param {string} text
 */
function wsSendText(socket, text) {
	const payload = Buffer.from(text, "utf8");
	const mask = crypto.randomBytes(4);
	let header;

	if (payload.length < 126) {
		header = Buffer.alloc(6);
		header[0] = 0x81; // FIN + text
		header[1] = 0x80 | payload.length; // masked + length
		mask.copy(header, 2);
	} else if (payload.length < 65536) {
		header = Buffer.alloc(8);
		header[0] = 0x81;
		header[1] = 0x80 | 126;
		header.writeUInt16BE(payload.length, 2);
		mask.copy(header, 4);
	} else {
		header = Buffer.alloc(14);
		header[0] = 0x81;
		header[1] = 0x80 | 127;
		header.writeBigUInt64BE(BigInt(payload.length), 2);
		mask.copy(header, 10);
	}

	// Mask the payload
	const masked = Buffer.alloc(payload.length);
	for (let i = 0; i < payload.length; i++)
		masked[i] = payload[i] ^ mask[i & 3];

	socket.write(Buffer.concat([header, masked]));
}

// =============================================================================
// Webview HTML — nav bar + canvas
// =============================================================================

/** @param {string} initialUrl */
function getScreencastHtml(initialUrl) {
	return `<!DOCTYPE html>
<html lang="en">
<head>
	<meta charset="UTF-8">
	<meta name="viewport" content="width=device-width, initial-scale=1.0">
	<meta http-equiv="Content-Security-Policy" content="default-src 'none'; img-src data:; connect-src ws://127.0.0.1:*; script-src 'unsafe-inline'; style-src 'unsafe-inline';">
	<title>Browser</title>
	<style>
		* { margin: 0; padding: 0; box-sizing: border-box; }
		html, body {
			width: 100%; height: 100vh; overflow: hidden;
			font-family: var(--vscode-font-family, sans-serif);
			font-size: var(--vscode-font-size, 13px);
			background: var(--vscode-editor-background, #1e1e1e);
			color: var(--vscode-editor-foreground, #ccc);
			display: flex; flex-direction: column;
		}
		#nav-bar {
			display: flex; align-items: center; gap: 4px;
			padding: 4px 8px;
			background: var(--vscode-titleBar-activeBackground, #3c3c3c);
			border-bottom: 1px solid var(--vscode-panel-border, #444);
			flex-shrink: 0;
		}
		#nav-bar button {
			background: transparent; border: 1px solid transparent;
			color: var(--vscode-editor-foreground, #ccc);
			font-size: 16px; width: 28px; height: 28px;
			border-radius: 4px; cursor: pointer;
			display: flex; align-items: center; justify-content: center;
		}
		#nav-bar button:hover { background: var(--vscode-toolbar-hoverBackground, rgba(255,255,255,0.1)); }
		#url-bar {
			flex: 1; height: 28px; padding: 0 10px;
			border: 1px solid var(--vscode-input-border, #3c3c3c);
			border-radius: 14px;
			background: var(--vscode-input-background, #3c3c3c);
			color: var(--vscode-input-foreground, #ccc);
			font-size: 13px; font-family: inherit; outline: none;
		}
		#url-bar:focus { border-color: var(--vscode-focusBorder, #007acc); }
		#canvas-container {
			flex: 1 1 0; min-height: 0; position: relative; overflow: hidden;
		}
		#screen {
			display: block; width: 100%; height: 100%;
			image-rendering: auto; cursor: default;
		}
		#status-bar {
			position: fixed; bottom: 0; left: 0; max-width: 60%;
			height: 22px; line-height: 22px; padding: 0 8px;
			background: var(--vscode-editorWidget-background, #252526);
			color: var(--vscode-editorWidget-foreground, #ccc);
			border: 1px solid var(--vscode-editorWidget-border, #454545);
			border-bottom: none; border-left: none;
			border-radius: 0 4px 0 0; font-size: 12px;
			overflow: hidden; text-overflow: ellipsis; white-space: nowrap;
			z-index: 1000; pointer-events: none;
			opacity: 0; transition: opacity 0.15s;
		}
		#status-bar.visible { opacity: 1; }
	</style>
</head>
<body>
	<div id="nav-bar">
		<button id="btn-back" title="Back">&#x2190;</button>
		<button id="btn-forward" title="Forward">&#x2192;</button>
		<button id="btn-refresh" title="Refresh">&#x21BB;</button>
		<input id="url-bar" type="text" value="${initialUrl}" spellcheck="false">
	</div>
	<div id="canvas-container">
		<canvas id="screen"></canvas>
	</div>
	<div id="status-bar"></div>
	<script>
	(function() {
		const vscode = acquireVsCodeApi();
		const canvas = document.getElementById('screen');
		const ctx = canvas.getContext('2d');
		const urlBar = document.getElementById('url-bar');
		const container = document.getElementById('canvas-container');

		let canvasW = 0, canvasH = 0;
		let currentFrame = null;
		let rendering = false;

		// Report initial dimensions
		function reportSize() {
			const rect = container.getBoundingClientRect();
			const w = Math.round(rect.width);
			const h = Math.round(rect.height);
			if (w > 0 && h > 0 && (w !== canvasW || h !== canvasH)) {
				canvasW = w;
				canvasH = h;
				vscode.postMessage({ type: 'resize', width: w, height: h });
			}
		}

		// Initial ready signal with dimensions
		setTimeout(() => {
			const rect = container.getBoundingClientRect();
			canvasW = Math.round(rect.width);
			canvasH = Math.round(rect.height);
			vscode.postMessage({ type: 'ready', width: canvasW, height: canvasH });
		}, 100);

		// Resize observer
		new ResizeObserver(reportSize).observe(container);

		// --- Frame rendering ---
		const img = new Image();
		img.onload = function() {
			canvas.width = img.naturalWidth;
			canvas.height = img.naturalHeight;
			ctx.drawImage(img, 0, 0);
			rendering = false;
			if (currentFrame) requestAnimationFrame(renderFrame);
		};

		function renderFrame() {
			if (!currentFrame) { rendering = false; return; }
			rendering = true;
			img.src = 'data:image/jpeg;base64,' + currentFrame;
			currentFrame = null;
		}

		// --- Messages from extension ---
		window.addEventListener('message', function(e) {
			const msg = e.data;
			if (!msg || !msg.type) return;

			if (msg.type === 'frame') {
				currentFrame = msg.data;
				if (!rendering) requestAnimationFrame(renderFrame);
			}
			if (msg.type === 'urlChanged') {
				urlBar.value = msg.url;
			}
		});

		// --- Nav bar ---
		urlBar.addEventListener('keydown', function(e) {
			if (e.key === 'Enter') {
				let url = urlBar.value.trim();
				if (!url.startsWith('http://') && !url.startsWith('https://'))
					url = 'https://' + url;
				urlBar.value = url;
				vscode.postMessage({ type: 'navigate', url });
				canvas.focus();
			}
		});

		document.getElementById('btn-back').addEventListener('click', () => vscode.postMessage({ type: 'back' }));
		document.getElementById('btn-forward').addEventListener('click', () => vscode.postMessage({ type: 'forward' }));
		document.getElementById('btn-refresh').addEventListener('click', () => vscode.postMessage({ type: 'refresh' }));

		// --- Mouse input ---
		function getModifiers(e) {
			return (e.altKey ? 1 : 0) | (e.ctrlKey ? 2 : 0) | (e.metaKey ? 4 : 0) | (e.shiftKey ? 8 : 0);
		}

		function forwardMouse(type, e) {
			const rect = canvas.getBoundingClientRect();
			const scaleX = canvas.width / rect.width;
			const scaleY = canvas.height / rect.height;
			vscode.postMessage({
				type: 'mouse',
				mouse: {
					type,
					x: (e.clientX - rect.left) * scaleX,
					y: (e.clientY - rect.top) * scaleY,
					button: ['left','middle','right'][e.button] || 'none',
					clickCount: (type === 'mousePressed' || type === 'mouseReleased') ? (e.detail || 1) : 0,
					modifiers: getModifiers(e)
				}
			});
		}

		canvas.addEventListener('mousedown', (e) => {
			e.preventDefault();
			// Back/Forward mouse buttons → navigation
			if (e.button === 3) { vscode.postMessage({ type: 'back' }); return; }
			if (e.button === 4) { vscode.postMessage({ type: 'forward' }); return; }
			forwardMouse('mousePressed', e);
		});
		canvas.addEventListener('mouseup', (e) => {
			if (e.button === 3 || e.button === 4) return;
			forwardMouse('mouseReleased', e);
		});
		// Throttle mousemove to avoid flooding HTTP and delaying click delivery
		let moveThrottle = 0;
		canvas.addEventListener('mousemove', (e) => {
			const now = Date.now();
			if (now - moveThrottle < 32) return;  // ~30fps max
			moveThrottle = now;
			forwardMouse('mouseMoved', e);
		});
		// Right-click: suppress VS Code menu, forward to CDP (page renders its own menu)
		// Shift+Right-click: force our context menu via exec (bypasses site blocking)
		canvas.addEventListener('contextmenu', (e) => {
			e.preventDefault();
			if (e.shiftKey) {
				const rect = canvas.getBoundingClientRect();
				const scaleX = canvas.width / rect.width;
				const scaleY = canvas.height / rect.height;
				vscode.postMessage({
					type: 'forceContextMenu',
					x: (e.clientX - rect.left) * scaleX,
					y: (e.clientY - rect.top) * scaleY
				});
			}
		});

		canvas.addEventListener('wheel', (e) => {
			e.preventDefault();
			const rect = canvas.getBoundingClientRect();
			const scaleX = canvas.width / rect.width;
			const scaleY = canvas.height / rect.height;
			vscode.postMessage({
				type: 'mouse',
				mouse: {
					type: 'mouseWheel',
					x: (e.clientX - rect.left) * scaleX,
					y: (e.clientY - rect.top) * scaleY,
					button: 'none', clickCount: 0,
					modifiers: getModifiers(e),
					deltaX: e.deltaX, deltaY: e.deltaY
				}
			});
		}, { passive: false });

		// --- Keyboard input ---
		canvas.setAttribute('tabindex', '0');
		canvas.focus();

		canvas.addEventListener('keydown', (e) => {
			// Clipboard shortcuts — handle specially
			if (e.ctrlKey || e.metaKey) {
				if (e.key === 'c') { e.preventDefault(); vscode.postMessage({ type: 'copy' }); return; }
				if (e.key === 'v') { e.preventDefault(); vscode.postMessage({ type: 'paste' }); return; }
				if (e.key === 'x') { e.preventDefault(); vscode.postMessage({ type: 'cut' }); return; }
			}

			e.preventDefault();
			vscode.postMessage({
				type: 'key',
				key: {
					type: 'keyDown',
					key: e.key, code: e.code,
					text: e.key.length === 1 ? e.key : '',
					modifiers: getModifiers(e)
				}
			});
		});

		canvas.addEventListener('keyup', (e) => {
			e.preventDefault();
			vscode.postMessage({
				type: 'key',
				key: {
					type: 'keyUp',
					key: e.key, code: e.code, text: '',
					modifiers: getModifiers(e)
				}
			});
		});

		// Keep canvas focused
		canvas.addEventListener('click', () => canvas.focus());
	})();
	</script>
</body>
</html>`;
}

// =============================================================================
// SSE — listen for popup tab events from manager
// =============================================================================

function connectSse() {
	if (!managerPort) return;
	http.get(`http://127.0.0.1:${managerPort}/_mgmt/events`, (res) => {
		let buffer = "";
		res.on("data", (chunk) => {
			buffer += chunk.toString();
			const blocks = buffer.split("\n\n");
			buffer = blocks.pop() || "";
			for (const block of blocks) {
				const eventMatch = block.match(/^event:\s*(.+)$/m);
				const dataMatch = block.match(/^data:\s*(.+)$/m);
				if (!dataMatch) continue;
				try {
					const data = JSON.parse(dataMatch[1]);
					const eventType = eventMatch ? eventMatch[1] : "message";
					if (eventType === "popup" && data.tabId && data.url) {
						console.log(`[sse] Popup: ${data.tabId} → ${data.url}`);
						// Page already exists in manager — just create the screencast panel
						createScreencastPanel(data.tabId, data.url, data.title || data.domain || "Browser");
					}
				} catch { }
			}
		});
		res.on("end", () => setTimeout(connectSse, 2000));
		res.on("close", () => setTimeout(connectSse, 2000));
	}).on("error", () => setTimeout(connectSse, 3000));
}

// =============================================================================
// HTTP helpers
// =============================================================================

/** @param {string} url @param {(err: string|null, data: string|null) => void} [callback] */
function httpGet(url, callback) {
	http.get(url, (res) => {
		let data = "";
		res.on("data", (chunk) => data += chunk);
		res.on("end", () => { if (callback) callback(null, data); });
	}).on("error", (err) => { if (callback) callback(err.message, null); });
}

/** @param {string} url @param {string} body @param {(err: string|null, data: string|null) => void} [callback] */
function httpPost(url, body, callback) {
	const req = http.request(url, {
		method: "POST",
		headers: { "Content-Type": "application/json", "Content-Length": Buffer.byteLength(body) }
	}, (res) => {
		let data = "";
		res.on("data", (chunk) => data += chunk);
		res.on("end", () => { if (callback) callback(null, data); });
	});
	req.on("error", (err) => { if (callback) callback(err.message, null); });
	req.write(body);
	req.end();
}

/** @param {string} method @param {string} url @param {(err: string|null, data: string|null) => void} [callback] */
function httpRequest(method, url, callback) {
	const req = http.request(url, { method }, (res) => {
		let data = "";
		res.on("data", (chunk) => data += chunk);
		res.on("end", () => { if (callback) callback(null, data); });
	});
	req.on("error", (err) => { if (callback) callback(err.message, null); });
	req.end();
}

module.exports = { activate, deactivate };
