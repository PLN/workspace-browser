using Microsoft.Playwright;

namespace WorkspaceBrowser.Manager;

/// <summary>Tracks a browser context (one per eTLD+1 domain).</summary>
public class ContextInfo
{
	public required string Domain { get; set; }
	public required IBrowserContext Context { get; set; }
	public DateTime StartedAt { get; set; } = DateTime.Now;
	public DateTime? LastTabClosed { get; set; }
	public Timer? WarmTimer { get; set; }

	/// <summary>Pages (tabs) open in this context (tabId → PageInfo).</summary>
	public Dictionary<string, PageInfo> Tabs { get; set; } = new();
}

/// <summary>Tracks a page (tab) within a browser context.</summary>
public class PageInfo
{
	public required string TabId { get; set; }
	public required string Domain { get; set; }
	public required IPage Page { get; set; }
	public string? Url { get; set; }
	public ScreencastSession? Screencast { get; set; }
}

/// <summary>Tab info returned to extension (no Playwright types exposed).</summary>
public class TabInfo
{
	public required string TabId { get; set; }
	public required string Domain { get; set; }
	public string? Url { get; set; }
	public string? Title { get; set; }
}

/// <summary>SSE event envelope.</summary>
public record SseEvent(string Type, string Data);

/// <summary>Input event from the webview canvas.</summary>
public class InputEvent
{
	public string Type { get; set; } = "";  // mouse, key, wheel, insertText
	public MouseEvent? Mouse { get; set; }
	public KeyEvent? Key { get; set; }
	public string? Text { get; set; }  // for insertText (paste)
}

public class MouseEvent
{
	public string Type { get; set; } = "";  // mousePressed, mouseReleased, mouseMoved, mouseWheel
	public double X { get; set; }
	public double Y { get; set; }
	public string Button { get; set; } = "none";
	public int ClickCount { get; set; }
	public int Modifiers { get; set; }
	public double DeltaX { get; set; }
	public double DeltaY { get; set; }
}

public class KeyEvent
{
	public string Type { get; set; } = "";  // keyDown, keyUp
	public string Key { get; set; } = "";
	public string Code { get; set; } = "";
	public string Text { get; set; } = "";
	public int Modifiers { get; set; }
}

/// <summary>Settings stored in config.json.</summary>
public class ManagerConfig
{
	public string? UpstreamProxy { get; set; }
	public string? Homepage { get; set; }
	public bool DarkMode { get; set; }
	public bool FilteringEnabled { get; set; } = true;
}
