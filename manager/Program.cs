using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Playwright;
using WorkspaceBrowser.Manager;

// CLI args: <storageDir> [upstreamProxy] [headless|headed]
var storageDir = args.Length > 0 ? args[0] : ".";
var upstreamProxy = args.Length > 1 && !string.IsNullOrEmpty(args[1]) ? args[1] : null;
var headless = args.Length > 2 ? args[2] == "headless" : true;

var jsonOptions = new JsonSerializerOptions
{
	PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
	WriteIndented = true
};

// --- Domain parser (eTLD+1 extraction) ---
Console.WriteLine("[manager] Initializing domain parser...");
var domainParser = new DomainParser();
Console.WriteLine("[manager] Domain parser ready");

// --- Config ---
var configPath = Path.Combine(storageDir, "config.json");
var bookmarksPath = Path.Combine(storageDir, "bookmarks.json");

// --- SSE channel ---
var sseChannel = Channel.CreateBounded<SseEvent>(200);

// --- Launch Playwright browser ---
Console.WriteLine("[manager] Launching browser...");
var playwright = await Playwright.CreateAsync();

// Try Edge first, fall back to Chrome
IBrowser? browser = null;
foreach (var channel in new[] { "msedge", "chrome", "chromium" })
{
	try
	{
		browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
		{
			Headless = headless,
			Channel = channel,
			Args = new[]
			{
				"--disable-extensions",
				"--disable-default-apps",
				"--disable-sync",
				"--disable-translate",
				"--no-first-run",
				"--no-default-browser-check",
				"--hide-crash-restore-bubble",
			}
		});
		Console.WriteLine($"[manager] Browser launched (channel: {channel})");
		break;
	}
	catch (Exception ex)
	{
		Console.WriteLine($"[manager] Channel '{channel}' not available: {ex.Message}");
	}
}

if (browser == null)
{
	Console.Error.WriteLine("[manager] No browser available. Install Edge, Chrome, or Chromium.");
	Environment.Exit(1);
	return;
}

// --- Context registry (replaces silo registry) ---
var registry = new ContextRegistry(domainParser, storageDir, upstreamProxy, browser);

// Handle popup tabs — emit SSE so extension creates a panel
registry.OnPopupTab += (tabInfo) =>
{
	var json = JsonSerializer.Serialize(new { tabInfo.TabId, tabInfo.Domain, tabInfo.Url, tabInfo.Title },
		new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
	sseChannel.Writer.TryWrite(new SseEvent("popup", json));
	Console.WriteLine($"[manager] SSE popup event: {json}");
};

// --- Build Kestrel on OS-assigned port ---
var builder = WebApplication.CreateSlimBuilder();
builder.WebHost.UseUrls("http://127.0.0.1:0");
var app = builder.Build();
app.UseWebSockets();
var managerPort = 0;

// =============================================================================
// /_discover
// =============================================================================
app.MapGet("/_discover", () => Results.Ok(new { port = managerPort, type = "manager" }));

// =============================================================================
// /_mgmt/silos — list active contexts
// =============================================================================
app.MapGet("/_mgmt/silos", () => Results.Ok(
	registry.Contexts.Values.Select(c => new
	{
		c.Domain,
		tabs = c.Tabs.Count,
		startedAt = c.StartedAt.ToString("HH:mm:ss"),
		warm = c.LastTabClosed != null
	})
));

// =============================================================================
// POST /_mgmt/silos — get/create context for a URL
// =============================================================================
app.MapPost("/_mgmt/silos", async (HttpContext ctx) =>
{
	var body = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
	var url = body.TryGetProperty("url", out var urlProp) ? urlProp.GetString() : null;
	if (string.IsNullOrEmpty(url))
		return Results.BadRequest("Missing url");

	var ctxInfo = await registry.GetOrCreateContext(url);
	return Results.Ok(new { ctxInfo.Domain });
});

// =============================================================================
// GET /_mgmt/tabs — all tabs across all contexts
// =============================================================================
app.MapGet("/_mgmt/tabs", () => Results.Ok(
	registry.GetAllTabs().Select(t => new { t.TabId, t.Domain, t.Url })
));

// =============================================================================
// POST /_mgmt/tabs/{tabId} — create a tab (opens a page in the browser)
// =============================================================================
app.MapPost("/_mgmt/tabs/{tabId}", async (string tabId, HttpContext ctx) =>
{
	var body = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
	var url = body.TryGetProperty("url", out var urlProp) ? urlProp.GetString() : null;
	if (string.IsNullOrEmpty(url))
		return Results.BadRequest("Missing url");

	var tabInfo = await registry.CreateTab(tabId, url);
	if (tabInfo == null)
		return Results.StatusCode(503);

	return Results.Ok(new { tabInfo.TabId, tabInfo.Domain, tabInfo.Url, tabInfo.Title });
});

// =============================================================================
// GET /_mgmt/tabs/{tabId}/title — get page title + URL
// =============================================================================
app.MapGet("/_mgmt/tabs/{tabId}/title", async (string tabId) =>
{
	var (ctxInfo, pageInfo) = registry.FindTab(tabId);
	if (ctxInfo == null || pageInfo == null)
		return Results.NotFound("Tab not found");

	var title = await ContextRegistry.GetPageTitleSafe(pageInfo.Page);
	return Results.Ok(new { title, url = pageInfo.Page.Url });
});

// =============================================================================
// DELETE /_mgmt/tabs/{tabId} — close a tab
// =============================================================================
app.MapDelete("/_mgmt/tabs/{tabId}", async (string tabId) =>
{
	await registry.RemoveTab(tabId);
	return Results.Ok(new { removed = tabId });
});

// =============================================================================
// POST /_mgmt/exec — execute JS in a page
// =============================================================================
app.MapPost("/_mgmt/exec", async (HttpContext ctx) =>
{
	var body = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
	var tabId = body.TryGetProperty("tabId", out var idProp) ? idProp.GetString() : null;
	var js = body.TryGetProperty("js", out var jsProp) ? jsProp.GetString() : null;

	if (string.IsNullOrEmpty(js))
		return Results.BadRequest("Missing js");

	// If no tabId, pick the first available tab
	if (string.IsNullOrEmpty(tabId))
		tabId = registry.GetAllTabs().FirstOrDefault()?.TabId;

	var (ctxInfo, pageInfo) = registry.FindTab(tabId ?? "");
	if (ctxInfo == null || pageInfo == null)
		return Results.NotFound("Tab not found");

	try
	{
		var result = await pageInfo.Page.EvaluateAsync<JsonElement>(js);
		return Results.Ok(new { result });
	}
	catch (Exception ex)
	{
		return Results.Ok(new { error = ex.Message });
	}
});

// =============================================================================
// GET /_mgmt/screencast/{tabId} — WebSocket frame streaming
// =============================================================================
app.Map("/_mgmt/screencast/{tabId}", async (string tabId, HttpContext ctx) =>
{
	if (!ctx.WebSockets.IsWebSocketRequest)
	{
		ctx.Response.StatusCode = 400;
		await ctx.Response.WriteAsync("WebSocket required");
		return;
	}

	var (ctxInfo, pageInfo) = registry.FindTab(tabId);
	if (ctxInfo == null || pageInfo == null)
	{
		ctx.Response.StatusCode = 404;
		await ctx.Response.WriteAsync("Tab not found");
		return;
	}

	using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
	Console.WriteLine($"[screencast] WebSocket connected for {tabId}");

	// Read initial config message
	var buffer = new byte[1024];
	var initResult = await ws.ReceiveAsync(buffer, CancellationToken.None);
	var initJson = System.Text.Encoding.UTF8.GetString(buffer, 0, initResult.Count);
	var config = JsonSerializer.Deserialize<JsonElement>(initJson);
	var width = config.TryGetProperty("width", out var w) ? w.GetInt32() : 1280;
	var height = config.TryGetProperty("height", out var h) ? h.GetInt32() : 800;
	var quality = config.TryGetProperty("quality", out var q) ? q.GetInt32() : 80;

	// Create or reuse screencast session
	if (pageInfo.Screencast == null)
		pageInfo.Screencast = await ScreencastSession.CreateAsync(pageInfo.Page);

	await pageInfo.Screencast.SetViewportAsync(width, height);
	await pageInfo.Screencast.StartAsync(quality, width, height);

	// Stream frames to WebSocket
	var cts = new CancellationTokenSource();
	try
	{
		await foreach (var frame in pageInfo.Screencast.ReadFramesAsync(cts.Token))
		{
			if (ws.State != System.Net.WebSockets.WebSocketState.Open) break;

			var frameBytes = System.Text.Encoding.UTF8.GetBytes(frame);
			await ws.SendAsync(frameBytes, System.Net.WebSockets.WebSocketMessageType.Text,
				true, cts.Token);
		}
	}
	catch (OperationCanceledException) { }
	catch (System.Net.WebSockets.WebSocketException) { }
	finally
	{
		Console.WriteLine($"[screencast] WebSocket closed for {tabId}");
		if (pageInfo.Screencast != null)
			await pageInfo.Screencast.StopAsync();
	}
});

// =============================================================================
// POST /_mgmt/input/{tabId} — forward mouse/keyboard/wheel input
// =============================================================================
app.MapPost("/_mgmt/input/{tabId}", async (string tabId, HttpContext ctx) =>
{
	var (ctxInfo, pageInfo) = registry.FindTab(tabId);
	if (ctxInfo == null || pageInfo == null)
		return Results.NotFound("Tab not found");

	if (pageInfo.Screencast == null)
		return Results.BadRequest("No screencast session");

	var input = await JsonSerializer.DeserializeAsync<InputEvent>(ctx.Request.Body,
		new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

	if (input == null)
		return Results.BadRequest("Invalid input");

	try
	{
		switch (input.Type)
		{
			case "mouse" when input.Mouse != null:
				if (input.Mouse.Type == "mouseWheel")
					await pageInfo.Screencast.DispatchWheelAsync(
						input.Mouse.X, input.Mouse.Y,
						input.Mouse.DeltaX, input.Mouse.DeltaY,
						input.Mouse.Modifiers);
				else
					await pageInfo.Screencast.DispatchMouseAsync(
						input.Mouse.Type, input.Mouse.X, input.Mouse.Y,
						input.Mouse.Button, input.Mouse.ClickCount,
						input.Mouse.Modifiers);
				break;

			case "key" when input.Key != null:
				await pageInfo.Screencast.DispatchKeyAsync(
					input.Key.Type, input.Key.Key, input.Key.Code,
					input.Key.Text, input.Key.Modifiers);
				break;

			case "insertText" when !string.IsNullOrEmpty(input.Text):
				await pageInfo.Screencast.InsertTextAsync(input.Text);
				break;
		}

		return Results.Ok();
	}
	catch (Exception ex)
	{
		return Results.Ok(new { error = ex.Message });
	}
});

// =============================================================================
// POST /_mgmt/navigate/{tabId} — navigate a page
// =============================================================================
app.MapPost("/_mgmt/navigate/{tabId}", async (string tabId, HttpContext ctx) =>
{
	var body = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
	var url = body.TryGetProperty("url", out var urlProp) ? urlProp.GetString() : null;

	if (string.IsNullOrEmpty(url))
		return Results.BadRequest("Missing url");

	var (ctxInfo, pageInfo) = registry.FindTab(tabId);
	if (ctxInfo == null || pageInfo == null)
		return Results.NotFound("Tab not found");

	try
	{
		await pageInfo.Page.GotoAsync(url, new PageGotoOptions
		{
			WaitUntil = WaitUntilState.DOMContentLoaded,
			Timeout = 30000
		});
		pageInfo.Url = url;
		return Results.Ok(new { url = pageInfo.Page.Url });
	}
	catch (Exception ex)
	{
		return Results.Ok(new { error = ex.Message, url = pageInfo.Page.Url });
	}
});

// =============================================================================
// POST /_mgmt/screencast/{tabId}/resize — resize viewport
// =============================================================================
app.MapPost("/_mgmt/screencast/{tabId}/resize", async (string tabId, HttpContext ctx) =>
{
	var body = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
	var width = body.TryGetProperty("width", out var w) ? w.GetInt32() : 1280;
	var height = body.TryGetProperty("height", out var h) ? h.GetInt32() : 800;

	var (ctxInfo, pageInfo) = registry.FindTab(tabId);
	if (ctxInfo == null || pageInfo == null)
		return Results.NotFound("Tab not found");

	if (pageInfo.Screencast != null)
	{
		await pageInfo.Screencast.StopAsync();
		await pageInfo.Screencast.SetViewportAsync(width, height);
		await pageInfo.Screencast.StartAsync(80, width, height);
	}

	return Results.Ok(new { width, height });
});

// =============================================================================
// POST /_mgmt/open — create context + tab, emit SSE open event
// =============================================================================
app.MapPost("/_mgmt/open", async (HttpContext ctx) =>
{
	var url = ctx.Request.Query["url"].FirstOrDefault();
	if (string.IsNullOrEmpty(url))
	{
		var body = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
		url = body.TryGetProperty("url", out var urlProp) ? urlProp.GetString() : null;
	}
	if (string.IsNullOrEmpty(url))
		return Results.BadRequest("Missing url");

	var tabId = $"tab-{Guid.NewGuid():N}"[..12];
	var tabInfo = await registry.CreateTab(tabId, url);
	if (tabInfo == null)
		return Results.StatusCode(503);

	await sseChannel.Writer.WriteAsync(new SseEvent("open",
		JsonSerializer.Serialize(new { tabInfo.TabId, tabInfo.Domain, url })));

	return Results.Ok(new { tabInfo.TabId, tabInfo.Domain, url });
});

// =============================================================================
// GET /_mgmt/events — SSE stream
// =============================================================================
app.MapGet("/_mgmt/events", async (HttpContext ctx) =>
{
	ctx.Response.ContentType = "text/event-stream";
	ctx.Response.Headers.CacheControl = "no-cache";
	ctx.Response.Headers.Connection = "keep-alive";

	await ctx.Response.WriteAsync($"data: {{\"type\":\"connected\",\"managerPort\":{managerPort}}}\n\n");
	await ctx.Response.Body.FlushAsync();

	var ct = ctx.RequestAborted;
	try
	{
		await foreach (var evt in sseChannel.Reader.ReadAllAsync(ct))
		{
			await ctx.Response.WriteAsync($"event: {evt.Type}\ndata: {evt.Data}\n\n");
			await ctx.Response.Body.FlushAsync();
		}
	}
	catch (OperationCanceledException) { }
});

// =============================================================================
// Bookmarks — CRUD
// =============================================================================
app.MapGet("/_mgmt/bookmarks", () =>
{
	if (!File.Exists(bookmarksPath))
		return Results.Ok(Array.Empty<object>());
	var json = File.ReadAllText(bookmarksPath);
	return Results.Content(json, "application/json");
});

app.MapPost("/_mgmt/bookmarks", async (HttpContext ctx) =>
{
	var body = await new StreamReader(ctx.Request.Body).ReadToEndAsync();
	var dir = Path.GetDirectoryName(bookmarksPath);
	if (dir != null && !Directory.Exists(dir))
		Directory.CreateDirectory(dir);
	File.WriteAllText(bookmarksPath, body);
	return Results.Ok();
});

// =============================================================================
// Settings
// =============================================================================
app.MapGet("/_mgmt/settings", () =>
{
	if (!File.Exists(configPath))
		return Results.Ok(new ManagerConfig());
	var json = File.ReadAllText(configPath);
	return Results.Content(json, "application/json");
});

app.MapPost("/_mgmt/settings", async (HttpContext ctx) =>
{
	var body = await new StreamReader(ctx.Request.Body).ReadToEndAsync();
	var dir = Path.GetDirectoryName(configPath);
	if (dir != null && !Directory.Exists(dir))
		Directory.CreateDirectory(dir);
	File.WriteAllText(configPath, body);
	return Results.Ok();
});

// =============================================================================
// POST /_mgmt/shutdown
// =============================================================================
app.MapPost("/_mgmt/shutdown", async (IHostApplicationLifetime lifetime) =>
{
	Console.WriteLine("[manager] Shutdown requested — saving state and closing browser...");
	await registry.ShutdownAll();
	await browser.CloseAsync();
	playwright.Dispose();
	lifetime.StopApplication();
	return Results.Ok(new { status = "shutting_down" });
});

// =============================================================================
// Start
// =============================================================================
await app.StartAsync();
managerPort = app.Urls.Select(u => new Uri(u)).First().Port;

Console.WriteLine($"MANAGER_PORT:{managerPort}");
Console.WriteLine($"Manager listening on http://127.0.0.1:{managerPort}");
Console.WriteLine($"Storage: {storageDir}");
Console.WriteLine($"Upstream proxy: {upstreamProxy ?? "(none)"}");

// Write port file
var portFilePath = Path.Combine(storageDir, "manager.port");
try
{
	var dir = Path.GetDirectoryName(portFilePath);
	if (dir != null && !Directory.Exists(dir))
		Directory.CreateDirectory(dir);
	File.WriteAllText(portFilePath, managerPort.ToString());
}
catch (Exception ex)
{
	Console.WriteLine($"[manager] Warning: could not write port file: {ex.Message}");
}

await app.WaitForShutdownAsync();

// Cleanup
try { File.Delete(portFilePath); } catch { }
