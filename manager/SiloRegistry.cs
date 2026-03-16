using System.Collections.Concurrent;
using Microsoft.Playwright;

namespace WorkspaceBrowser.Manager;

/// <summary>
/// Manages browser contexts (one per eTLD+1 domain) using Playwright.
/// Replaces the process-based silo architecture with in-process browser contexts.
/// </summary>
public class ContextRegistry
{
	private readonly ConcurrentDictionary<string, ContextInfo> _contexts = new();
	private readonly DomainParser _domainParser;
	private readonly string _storageDir;
	private readonly string? _upstreamProxy;
	private readonly IBrowser _browser;
	private readonly TimeSpan _warmPeriod = TimeSpan.FromMinutes(5);

	/// <summary>Fired when a popup/new-tab page is created by the browser (e.g. target="_blank").</summary>
	public event Action<TabInfo>? OnPopupTab;

	public ContextRegistry(DomainParser domainParser, string storageDir, string? upstreamProxy, IBrowser browser)
	{
		_domainParser = domainParser;
		_storageDir = storageDir;
		_upstreamProxy = upstreamProxy;
		_browser = browser;
	}

	public IReadOnlyDictionary<string, ContextInfo> Contexts => _contexts;

	/// <summary>
	/// Gets or creates a browser context for the given URL's domain.
	/// If a warm context exists, reactivates it.
	/// </summary>
	public async Task<ContextInfo> GetOrCreateContext(string url)
	{
		var domain = _domainParser.GetDomain(url);

		if (_contexts.TryGetValue(domain, out var existing))
		{
			// Cancel warm timer if reactivating
			if (existing.WarmTimer != null)
			{
				await existing.WarmTimer.DisposeAsync();
				existing.WarmTimer = null;
				existing.LastTabClosed = null;
				Console.WriteLine($"[manager] Reactivated warm context for {domain}");
			}
			return existing;
		}

		// Create new browser context with isolated storage
		var stateDir = Path.Combine(_storageDir, "silos", domain);
		var statePath = Path.Combine(stateDir, "state.json");

		var options = new BrowserNewContextOptions
		{
			IgnoreHTTPSErrors = true,
			UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36"
		};

		// Restore state (cookies + localStorage) if available
		if (File.Exists(statePath))
		{
			options.StorageStatePath = statePath;
			Console.WriteLine($"[manager] Restoring state for [{domain}] from {statePath}");
		}

		// Upstream proxy
		if (!string.IsNullOrEmpty(_upstreamProxy))
		{
			options.Proxy = new Proxy { Server = _upstreamProxy };
		}

		var context = await _browser.NewContextAsync(options);

		// Register network interception for ad blocking
		await context.RouteAsync("**/*", async route =>
		{
			await route.ContinueAsync();
		});

		// Inject context menu script into every page
		await context.AddInitScriptAsync(ContextMenuScript);

		var ctxInfo = new ContextInfo
		{
			Domain = domain,
			Context = context
		};

		_contexts[domain] = ctxInfo;
		Console.WriteLine($"[manager] Created context for [{domain}]");
		return ctxInfo;
	}

	/// <summary>Creates a new page (tab) in the appropriate context.</summary>
	public async Task<TabInfo?> CreateTab(string tabId, string url)
	{
		var ctxInfo = await GetOrCreateContext(url);

		var page = await ctxInfo.Context.NewPageAsync();

		// Register in Tabs IMMEDIATELY — before navigation — so the context.Page
		// handler doesn't close this page thinking it's an untracked popup.
		var pageInfo = new PageInfo
		{
			TabId = tabId,
			Domain = ctxInfo.Domain,
			Page = page,
			Url = url
		};
		ctxInfo.Tabs[tabId] = pageInfo;

		// Navigate to the URL
		try
		{
			await page.GotoAsync(url, new PageGotoOptions
			{
				WaitUntil = WaitUntilState.DOMContentLoaded,
				Timeout = 30000
			});
		}
		catch (Exception ex)
		{
			Console.WriteLine($"[manager] Navigation to {url} failed: {ex.Message}");
		}

		// Handle popups (target="_blank") — register as new tab
		page.Popup += (_, popup) =>
		{
			_ = Task.Run(async () =>
			{
				try { await popup.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new() { Timeout = 10000 }); }
				catch { }

				var popupUrl = popup.Url;
				if (string.IsNullOrEmpty(popupUrl) || popupUrl == "about:blank")
				{
					try { await popup.CloseAsync(); } catch { }
					return;
				}

				var popupTabId = $"popup-{Guid.NewGuid():N}"[..14];
				Console.WriteLine($"[manager] Popup from {tabId}: {popupUrl} → {popupTabId}");

				var popupInfo = new PageInfo
				{
					TabId = popupTabId,
					Domain = ctxInfo.Domain,
					Page = popup,
					Url = popupUrl
				};
				ctxInfo.Tabs[popupTabId] = popupInfo;

				// Wire up the popup page like a regular tab
				popup.FrameNavigated += (_, frame) =>
				{
					if (frame == popup.MainFrame)
						popupInfo.Url = popup.Url;
				};

				popup.Close += async (_, _) =>
				{
					if (ctxInfo.Tabs.Remove(popupTabId))
						await CheckWarmPeriod(ctxInfo);
				};

				// Recursively handle popups from this popup too
				popup.Popup += (_, nestedPopup) =>
				{
					// For nested popups, navigate the popup page instead
					_ = Task.Run(async () =>
					{
						try { await nestedPopup.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new() { Timeout = 5000 }); }
						catch { }
						var nestedUrl = nestedPopup.Url;
						try { await nestedPopup.CloseAsync(); } catch { }
						if (!string.IsNullOrEmpty(nestedUrl) && nestedUrl != "about:blank")
						{
							try { await popup.GotoAsync(nestedUrl); popupInfo.Url = popup.Url; }
							catch { }
						}
					});
				};

				var title = await GetPageTitleSafe(popup);
				OnPopupTab?.Invoke(new TabInfo
				{
					TabId = popupTabId,
					Domain = ctxInfo.Domain,
					Url = popupUrl,
					Title = title
				});
			});
		};

		// Track URL changes
		page.FrameNavigated += (_, frame) =>
		{
			if (frame == page.MainFrame)
				pageInfo.Url = page.Url;
		};

		// Listen for page close
		page.Close += async (_, _) =>
		{
			if (ctxInfo.Tabs.Remove(tabId))
			{
				Console.WriteLine($"[manager] Page closed: {tabId}");
				await CheckWarmPeriod(ctxInfo);
			}
		};

		Console.WriteLine($"[manager] Created tab {tabId} in [{ctxInfo.Domain}]: {url}");

		return new TabInfo
		{
			TabId = tabId,
			Domain = ctxInfo.Domain,
			Url = url,
			Title = await GetPageTitleSafe(page)
		};
	}

	/// <summary>Removes a tab. If last tab in context, starts warm-period timer.</summary>
	public async Task RemoveTab(string tabId)
	{
		foreach (var (_, ctxInfo) in _contexts)
		{
			if (!ctxInfo.Tabs.TryGetValue(tabId, out var pageInfo))
				continue;

			ctxInfo.Tabs.Remove(tabId);

			// Stop screencast if active
			if (pageInfo.Screencast != null)
			{
				await pageInfo.Screencast.DisposeAsync();
				pageInfo.Screencast = null;
			}

			try { await pageInfo.Page.CloseAsync(); }
			catch { }

			await CheckWarmPeriod(ctxInfo);
			return;
		}
	}

	/// <summary>Gets all tabs across all contexts.</summary>
	public IEnumerable<TabInfo> GetAllTabs()
		=> _contexts.Values.SelectMany(c => c.Tabs.Values.Select(p => new TabInfo
		{
			TabId = p.TabId,
			Domain = p.Domain,
			Url = p.Url
		}));

	/// <summary>Finds a page by tab ID.</summary>
	public (ContextInfo? ctx, PageInfo? page) FindTab(string tabId)
	{
		foreach (var ctx in _contexts.Values)
		{
			if (ctx.Tabs.TryGetValue(tabId, out var page))
				return (ctx, page);
		}
		return (null, null);
	}

	/// <summary>Saves state and closes a context.</summary>
	public async Task ShutdownContext(string domain)
	{
		if (!_contexts.TryRemove(domain, out var ctxInfo))
			return;

		if (ctxInfo.WarmTimer != null)
			await ctxInfo.WarmTimer.DisposeAsync();

		await SaveState(ctxInfo);
		await ctxInfo.Context.CloseAsync();
		Console.WriteLine($"[manager] Context [{domain}] shut down");
	}

	/// <summary>Saves state and closes all contexts.</summary>
	public async Task ShutdownAll()
	{
		var domains = _contexts.Keys.ToList();
		foreach (var domain in domains)
			await ShutdownContext(domain);
	}

	/// <summary>Resolves the eTLD+1 domain for a URL.</summary>
	public string ResolveDomain(string url) => _domainParser.GetDomain(url);

	private async Task HandlePopupAsync(ContextInfo ctxInfo, IPage page)
	{
		// Skip pages we already track (i.e., ones we created ourselves)
		if (ctxInfo.Tabs.Values.Any(t => t.Page == page))
			return;

		// Wait for the page to have a URL
		try { await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new() { Timeout = 10000 }); }
		catch { }

		var url = page.Url;
		var tabId = $"popup-{Guid.NewGuid():N}"[..14];

		var pageInfo = new PageInfo
		{
			TabId = tabId,
			Domain = ctxInfo.Domain,
			Page = page,
			Url = url
		};

		ctxInfo.Tabs[tabId] = pageInfo;

		page.FrameNavigated += (_, frame) =>
		{
			if (frame == page.MainFrame)
				pageInfo.Url = page.Url;
		};

		page.Close += async (_, _) =>
		{
			if (ctxInfo.Tabs.Remove(tabId))
				await CheckWarmPeriod(ctxInfo);
		};

		var title = await GetPageTitleSafe(page);
		Console.WriteLine($"[manager] Popup tab {tabId} in [{ctxInfo.Domain}]: {url}");

		OnPopupTab?.Invoke(new TabInfo
		{
			TabId = tabId,
			Domain = ctxInfo.Domain,
			Url = url,
			Title = title
		});
	}

	/// <summary>Gets a page's title, handling exceptions.</summary>
	public static async Task<string?> GetPageTitleSafe(IPage page)
	{
		try { return await page.TitleAsync(); }
		catch { return null; }
	}

	private async Task CheckWarmPeriod(ContextInfo ctxInfo)
	{
		if (ctxInfo.Tabs.Count > 0) return;

		ctxInfo.LastTabClosed = DateTime.Now;
		Console.WriteLine($"[manager] Context [{ctxInfo.Domain}] has no tabs — starting {_warmPeriod.TotalMinutes}min warm period");

		ctxInfo.WarmTimer = new Timer(async _ =>
		{
			Console.WriteLine($"[manager] Warm period expired for [{ctxInfo.Domain}] — shutting down");
			await ShutdownContext(ctxInfo.Domain);
		}, null, _warmPeriod, Timeout.InfiniteTimeSpan);
	}

	private const string ContextMenuScript = @"
(function() {
	if (window.__ctxMenuInjected) return;
	window.__ctxMenuInjected = true;

	var menu = null;

	function hide() { if (menu) { menu.remove(); menu = null; } }

	function createMenu(items, x, y) {
		hide();
		menu = document.createElement('div');
		menu.style.cssText = 'position:fixed;z-index:2147483647;background:#2d2d30;border:1px solid #454545;border-radius:4px;padding:4px 0;box-shadow:0 2px 8px rgba(0,0,0,0.5);min-width:180px;font:13px -apple-system,BlinkMacSystemFont,""Segoe UI"",sans-serif;color:#ccc;';
		for (var i = 0; i < items.length; i++) {
			var item = items[i];
			if (item.sep) {
				var sep = document.createElement('div');
				sep.style.cssText = 'height:1px;margin:4px 8px;background:#454545;';
				menu.appendChild(sep);
			} else {
				var btn = document.createElement('div');
				btn.textContent = item.label;
				btn.style.cssText = 'padding:5px 24px;cursor:pointer;white-space:nowrap;';
				btn.addEventListener('mouseenter', function() { this.style.background='#094771'; this.style.color='#fff'; });
				btn.addEventListener('mouseleave', function() { this.style.background='none'; this.style.color='#ccc'; });
				(function(action, data) {
					btn.addEventListener('mousedown', function(e) {
						e.preventDefault(); e.stopPropagation();
						hide();
						if (action === 'open') window.location.href = data;
						else if (action === 'openNew') window.open(data, '_blank');
						else if (action === 'copyLink') { try { navigator.clipboard.writeText(data); } catch(e2) {} }
						else if (action === 'back') history.back();
						else if (action === 'forward') history.forward();
						else if (action === 'reload') location.reload();
						else if (action === 'selectAll') document.execCommand('selectAll');
						else if (action === 'copy') document.execCommand('copy');
					});
				})(item.action, item.data || '');
				menu.appendChild(btn);
			}
		}
		// Position — keep within viewport
		document.body.appendChild(menu);
		var rect = menu.getBoundingClientRect();
		if (x + rect.width > window.innerWidth) x = window.innerWidth - rect.width - 4;
		if (y + rect.height > window.innerHeight) y = window.innerHeight - rect.height - 4;
		menu.style.left = Math.max(0, x) + 'px';
		menu.style.top = Math.max(0, y) + 'px';
	}

	// Pierce shadow DOM to find deepest element at coordinates
	function deepElementFromPoint(x, y) {
		var el = document.elementFromPoint(x, y);
		while (el && el.shadowRoot) {
			var deeper = el.shadowRoot.elementFromPoint(x, y);
			if (!deeper || deeper === el) break;
			el = deeper;
		}
		return el;
	}

	// Walk up through shadow DOM boundaries to find an anchor
	function findAnchorUp(el) {
		while (el) {
			if (el.tagName === 'A' && el.href) return el;
			if (el.closest) {
				var a = el.closest('a[href]');
				if (a) return a;
			}
			// Cross shadow boundary
			el = el.parentElement || (el.getRootNode && el.getRootNode().host) || null;
		}
		return null;
	}

	// Callable from exec to force-show menu (bypasses site blocking)
	window.__showContextMenu = function(x, y) {
		var el = deepElementFromPoint(x, y);
		buildAndShow(el, x, y);
	};

	document.addEventListener('contextmenu', function(e) {
		e.preventDefault();
		buildAndShow(e.target, e.clientX, e.clientY, e);
	}, true);

	function buildAndShow(el, x, y, e) {
		// Find anchor: try composedPath first (real events), then walk up shadow DOM
		var a = null;
		if (e && e.composedPath) {
			var path = e.composedPath();
			for (var i = 0; i < path.length; i++) {
				if (path[i].tagName === 'A' && path[i].href) { a = path[i]; break; }
			}
		}
		if (!a) a = findAnchorUp(el);
		var img = el && el.closest ? el.closest('img[src]') : null;
		var sel = window.getSelection().toString();

		var items = [];
		if (a && a.href) {
			var text = (a.textContent || '').trim().substring(0, 40);
			items.push({ label: text ? 'Open \u201c' + text + '\u201d' : 'Open Link', action: 'open', data: a.href });
			items.push({ label: 'Open Link in New Tab', action: 'openNew', data: a.href });
			items.push({ label: 'Copy Link Address', action: 'copyLink', data: a.href });
			items.push({ sep: true });
		}
		if (img && img.src) {
			items.push({ label: 'Copy Image Address', action: 'copyLink', data: img.src });
			items.push({ sep: true });
		}
		items.push({ label: '\u2190  Back', action: 'back' });
		items.push({ label: '\u2192  Forward', action: 'forward' });
		items.push({ label: '\u21bb  Reload', action: 'reload' });
		items.push({ sep: true });
		if (sel.length > 0) {
			items.push({ label: 'Copy', action: 'copy' });
		}
		items.push({ label: 'Select All', action: 'selectAll' });

		createMenu(items, x, y);
	}

	document.addEventListener('mousedown', function(e) {
		if (menu && !menu.contains(e.target)) hide();
	}, true);

	document.addEventListener('keydown', function(e) {
		if (e.key === 'Escape') hide();
	}, true);
})();
";

	private async Task SaveState(ContextInfo ctxInfo)
	{
		try
		{
			var stateDir = Path.Combine(_storageDir, "silos", ctxInfo.Domain);
			if (!Directory.Exists(stateDir))
				Directory.CreateDirectory(stateDir);

			var statePath = Path.Combine(stateDir, "state.json");
			var state = await ctxInfo.Context.StorageStateAsync();
			File.WriteAllText(statePath, state);
			Console.WriteLine($"[manager] Saved state for [{ctxInfo.Domain}]");
		}
		catch (Exception ex)
		{
			Console.WriteLine($"[manager] Failed to save state for [{ctxInfo.Domain}]: {ex.Message}");
		}
	}
}
