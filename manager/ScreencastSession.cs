using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Playwright;

namespace WorkspaceBrowser.Manager;

/// <summary>
/// Wraps a CDP session for one page, providing screencast frame streaming
/// and input dispatch (mouse, keyboard, wheel).
/// </summary>
public class ScreencastSession : IAsyncDisposable
{
	private readonly ICDPSession _cdp;
	private readonly Channel<string> _frameChannel;
	private ICDPSessionEvent? _screencastEvent;
	private bool _active;

	public ScreencastSession(ICDPSession cdp)
	{
		_cdp = cdp;
		_frameChannel = Channel.CreateBounded<string>(new BoundedChannelOptions(3)
		{
			FullMode = BoundedChannelFullMode.DropOldest,
			SingleReader = true,
			SingleWriter = true
		});
	}

	/// <summary>Creates a ScreencastSession from a Playwright page.</summary>
	public static async Task<ScreencastSession> CreateAsync(IPage page)
	{
		var cdp = await page.Context.NewCDPSessionAsync(page);
		return new ScreencastSession(cdp);
	}

	/// <summary>Starts streaming screencast frames.</summary>
	public async Task StartAsync(int quality = 80, int maxWidth = 1920, int maxHeight = 1080)
	{
		if (_active) await StopAsync();

		_screencastEvent = _cdp.Event("Page.screencastFrame");
		_screencastEvent.OnEvent += OnScreencastFrame;
		_active = true;

		await _cdp.SendAsync("Page.startScreencast", new Dictionary<string, object>
		{
			["format"] = "jpeg",
			["quality"] = quality,
			["maxWidth"] = maxWidth,
			["maxHeight"] = maxHeight,
			["everyNthFrame"] = 1
		});
	}

	/// <summary>Stops the screencast.</summary>
	public async Task StopAsync()
	{
		if (!_active) return;
		_active = false;

		if (_screencastEvent != null)
		{
			_screencastEvent.OnEvent -= OnScreencastFrame;
			_screencastEvent = null;
		}

		try { await _cdp.SendAsync("Page.stopScreencast"); }
		catch { }
	}

	/// <summary>Reads frames as an async stream of base64 JPEG strings.</summary>
	public IAsyncEnumerable<string> ReadFramesAsync(CancellationToken ct)
		=> _frameChannel.Reader.ReadAllAsync(ct);

	// --- Input dispatch ---

	public async Task DispatchMouseAsync(string type, double x, double y,
		string button = "none", int clickCount = 0, int modifiers = 0)
	{
		var args = new Dictionary<string, object>
		{
			["type"] = type,
			["x"] = x,
			["y"] = y,
			["button"] = button,
			["clickCount"] = clickCount,
			["modifiers"] = modifiers
		};

		await _cdp.SendAsync("Input.dispatchMouseEvent", args);
	}

	public async Task DispatchWheelAsync(double x, double y, double deltaX, double deltaY, int modifiers = 0)
	{
		await _cdp.SendAsync("Input.dispatchMouseEvent", new Dictionary<string, object>
		{
			["type"] = "mouseWheel",
			["x"] = x,
			["y"] = y,
			["deltaX"] = deltaX,
			["deltaY"] = deltaY,
			["modifiers"] = modifiers
		});
	}

	public async Task DispatchKeyAsync(string type, string key = "", string code = "",
		string text = "", int modifiers = 0)
	{
		var args = new Dictionary<string, object>
		{
			["type"] = type,
			["modifiers"] = modifiers
		};

		if (!string.IsNullOrEmpty(key)) args["key"] = key;
		if (!string.IsNullOrEmpty(code)) args["code"] = code;
		if (!string.IsNullOrEmpty(text)) args["text"] = text;

		// For printable characters, also send a 'char' event after keyDown
		await _cdp.SendAsync("Input.dispatchKeyEvent", args);

		if (type == "keyDown" && !string.IsNullOrEmpty(text) && text.Length == 1)
		{
			await _cdp.SendAsync("Input.dispatchKeyEvent", new Dictionary<string, object>
			{
				["type"] = "char",
				["text"] = text,
				["modifiers"] = modifiers
			});
		}
	}

	public async Task InsertTextAsync(string text)
	{
		await _cdp.SendAsync("Input.insertText", new Dictionary<string, object>
		{
			["text"] = text
		});
	}

	public async Task SetViewportAsync(int width, int height)
	{
		await _cdp.SendAsync("Emulation.setDeviceMetricsOverride", new Dictionary<string, object>
		{
			["width"] = width,
			["height"] = height,
			["deviceScaleFactor"] = 1,
			["mobile"] = false
		});
	}

	// --- CDP event handler ---

	private void OnScreencastFrame(object? sender, JsonElement? data)
	{
		if (data == null) return;

		try
		{
			var base64 = data.Value.GetProperty("data").GetString();
			var sessionId = data.Value.GetProperty("sessionId").GetInt32();

			if (base64 != null)
			{
				_frameChannel.Writer.TryWrite(base64);
			}

			// Ack the frame to receive the next one
			_ = Task.Run(async () =>
			{
				try
				{
					await _cdp.SendAsync("Page.screencastFrameAck", new Dictionary<string, object>
					{
						["sessionId"] = sessionId
					});
				}
				catch { }
			});
		}
		catch { }
	}

	public async ValueTask DisposeAsync()
	{
		await StopAsync();
		_frameChannel.Writer.TryComplete();
	}
}
