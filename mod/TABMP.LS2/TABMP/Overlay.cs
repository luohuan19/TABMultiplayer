using System;
using System.Drawing;
using System.Drawing.Text;
using System.Text;
using DXVision;
using TABMP.MP;
using TABMP.Sim;

namespace TABMP;

/// <summary>
/// The mod's text on the game screen: the info line (top left: role, tick, input delay, ping), notices (top centre,
/// e.g. "repaired - back in sync") and the player list while the ~ key is held. Ctrl+Shift+I toggles the info line.
/// Drawn as the engine's own text objects in the scene, refreshed every 10 frames.
/// </summary>
public static class Overlay
{
	private static DXTextObject _info;

	private static DXTextObject _notice;

	private static DXTextObject _list;

	private static string _lastInfo;

	private static string _lastNotice;

	private static string _lastList;

	private static int _frame;

	private static double _nextInfo;

	private static float _infoW;

	private static float _noticeW;

	private static float _listW;

	private static float _scale = 1f;

	/// <summary>The player's Ctrl+Shift+I choice; null = the launcher's "show info" setting.</summary>
	private static bool? _shown;

	private static bool _keyDown;

	private static bool _listShown;

	public static bool Shown => _shown ?? Session.Instance?.Cfg?.ShowInfo ?? true;

	// Font(string, ...) can silently substitute a Latin font. DXVision draws its
	// own glyphs, so system fallback in the launcher doesn't help the in-game HUD.
	private static Font OverlayFont(float px, FontStyle style)
	{
		if (!UiText.Chinese)
			return new Font("Arial", px, style, GraphicsUnit.Pixel);

		foreach (string name in new[] { "Microsoft YaHei UI", "Microsoft YaHei", "DengXian", "SimSun", "Noto Sans CJK SC", "WenQuanYi Micro Hei" })
		{
			try
			{
				using (FontFamily family = new FontFamily(name))
					return new Font(family, px, family.IsStyleAvailable(style) ? style : FontStyle.Regular, GraphicsUnit.Pixel);
			}
			catch (ArgumentException)
			{
				// This family isn't installed or doesn't support the requested face.
			}
		}
		return DXTextRenderer.DefaultFont;
	}

	/// <summary>Makes one text object: pixel-sized, black border, always on top, not clickable.</summary>
	private static DXTextObject Make(float px, FontStyle style, Color color, float border, ContentAlignment align, float width, float opacity)
	{
		DXTextObject dXTextObject = new DXTextObject();
		try
		{
			dXTextObject.TextRenderer.Font = OverlayFont(px, style);
		}
		catch
		{
			dXTextObject.TextRenderer.Font = DXTextRenderer.DefaultFont;
		}
		dXTextObject.TextRenderer.BorderWidth = border;
		dXTextObject.TextRenderer.ColorBorder = Color.Black;
		dXTextObject.TextRenderer.ColorText = color;
		dXTextObject.TextRenderer.TextAlign = align;
		dXTextObject.TextRenderer.Renderer = TextRenderingHint.AntiAliasGridFit;
		dXTextObject.ImageFilter = DXObject.TImageFilter.Point;
		dXTextObject.State.AreaStyle = DXObjectState.TAreaStyle.AreaInPixels;
		dXTextObject.PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible;
		dXTextObject.Width = width;
		dXTextObject.Opacity = opacity;
		dXTextObject.Z = int.MaxValue;
		return dXTextObject;
	}

	private static void Create()
	{
		// Sizes are for 1080p and scaled up for larger screens.
		_scale = Math.Max(1f, (float)DXScene.ScreenArea.Height / 1080f);
		_infoW = 560f * _scale;
		_noticeW = 900f * _scale;
		_listW = (UiText.Chinese ? 640f : 520f) * _scale;
		_info = Make((UiText.Chinese ? 13f : 11f) * _scale, FontStyle.Regular, Color.FromArgb(196, 202, 212), 1.5f * _scale, ContentAlignment.TopLeft, _infoW, 0.75f);
		_notice = Make((UiText.Chinese ? 15f : 13f) * _scale, FontStyle.Bold, Color.Gold, 2f * _scale, ContentAlignment.TopCenter, _noticeW, 1f);
		_list = Make((UiText.Chinese ? 15f : 13f) * _scale, FontStyle.Bold, Color.FromArgb(235, 238, 245), 2f * _scale, ContentAlignment.TopLeft, _listW, 0.95f);
	}

	/// <summary>The info line: role, tick and tick time, then the co-op status (delay, ping) or the replay status.</summary>
	public static string BuildText()
	{
		Session instance = Session.Instance;
		if (instance == null)
		{
			return "";
		}
		StringBuilder stringBuilder = new StringBuilder();
		string value = UiText.Chinese
			? (instance.Coop ? (instance.CoopRole == "HOST" ? "TABMP 房主" : "TABMP 客户机") : (instance.Recording ? "TABMP 录制" : "TABMP 回放"))
			: (instance.Coop ? ("TABMP co-op " + instance.CoopRole.ToLowerInvariant()) : (instance.Recording ? "TABMP recording" : "TABMP replay"));
		if (instance.State == SessionState.Running)
		{
			stringBuilder.Append(value).Append(UiText.Chinese ? "  ·  模拟帧 " : "  ·  tick ").Append(instance.Lock.NextTick);
			if (Driver.AvgTickMs > 0.0)
			{
				stringBuilder.Append("  ·  ").Append(Driver.AvgTickMs.ToString("0.0")).Append(" ms");
			}
			if (instance.Coop)
			{
				stringBuilder.Append('\n').Append(instance.CoopStatus().Replace(" | ", "  ·  "));
			}
			if (instance.Replaying)
			{
				stringBuilder.Append('\n').Append(instance.ReplayStatus);
			}
		}
		else
		{
			stringBuilder.Append(value).Append('\n').Append(instance.DisplayStatus);
		}
		string relay = instance.RelayStatus;
		if (relay.Length > 0) stringBuilder.Append('\n').Append(relay);
		return stringBuilder.ToString();
	}

	private static string NoticeText()
	{
		Session instance = Session.Instance;
		if (instance == null || instance.Notice == null || !(DateTime.UtcNow < instance.NoticeUntil))
		{
			return "";
		}
		return instance.Notice;
	}

	/// <summary>Updates a text object: re-renders its text only when it changed, and adds it to the current scene if needed.</summary>
	private static void Put(DXGame g, DXTextObject o, ref string last, string text, float width, float x, float y, bool visible)
	{
		if (!visible)
		{
			text = "";
		}
		if (text != last)
		{
			last = text;
			o.Text = (string.IsNullOrEmpty(text) ? " " : text);
			o.Image = null;
			o.Create(width);
		}
		o.X = x;
		o.Y = y;
		if (o.Scene != g.Scene)
		{
			o.RemoveFromParent();
			g.Scene.AddObjectSafe(o);
		}
	}

	/// <summary>Called every frame (see the frame patch); does the work every 10th frame.</summary>
	public static void Update(DXGame g)
	{
		if (g?.Scene == null)
		{
			return;
		}
		try
		{
			int num;
			if (Replay.IsRealKeyDown(DXKeys.ControlKey) && Replay.IsRealKeyDown(DXKeys.ShiftKey))
			{
				// The real keyboard, not the replayed one: overlay keys are local and never part of the game state.
				num = (Replay.IsRealKeyDown(DXKeys.I) ? 1 : 0);
				if (num != 0 && !_keyDown)
				{
					_shown = !Shown;
					_frame = 9;
					Log.Info("Info text " + ((_shown == true) ? "shown" : "hidden") + " (Ctrl+Shift+I)");
				}
			}
			else
			{
				num = 0;
			}
			_keyDown = (byte)num != 0;
		}
		catch
		{
		}
		bool flag = false;
		try
		{
			flag = Replay.IsRealKeyDown(DXKeys.Oemtilde);
		}
		catch
		{
		}
		if (flag != _listShown)
		{
			_listShown = flag;
			_frame = 9;
		}
		if (++_frame % 10 != 0)
		{
			return;
		}
		try
		{
			if (_info == null)
			{
				Create();
			}
			// Creating the text image can be expensive on high-refresh displays.
			// Keep notices and the player list responsive when the info line is hidden.
			bool show = Shown;
			if (!show || string.IsNullOrEmpty(_lastInfo) || Driver.WallMs >= _nextInfo)
			{
				Put(g, _info, ref _lastInfo, show ? BuildText() : "", _infoW, 8f * _scale, 6f * _scale, show);
				_nextInfo = Driver.WallMs + 250;
			}
			Put(g, _notice, ref _lastNotice, NoticeText(), _noticeW, ((float)DXScene.ScreenArea.Width - _noticeW) / 2f, 4f * _scale, visible: true);
			Session instance = Session.Instance;
			string text = ((_listShown && instance != null && instance.Coop) ? instance.PlayerListText() : "");
			Put(g, _list, ref _lastList, text, _listW, ((float)DXScene.ScreenArea.Width - _listW) / 2f, 70f * _scale, text != "");
		}
		catch (Exception ex)
		{
			if (_frame % 600 == 0)
			{
				Log.Warn("Overlay: " + ex.Message);
			}
		}
	}
}
