using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using DXVision;
using TABMP.Game;
using TABMP.MP;

namespace TABMP;

/// <summary>
/// Map pings: Shift + middle mouse button on the map or the minimap shows a coloured ring there for every player
/// (with the game's notification sound); Ctrl+Shift+P moves the camera to the recent pings in turn. Pings are
/// presentation only - they are sent outside the lockstep and never touch the game state.
/// </summary>
public static class Pings
{
	/// <summary>Each player's colour, by player number (also used for their order markers).</summary>
	public static readonly Color[] Colors = new Color[8]
	{
		Color.FromArgb(40, 190, 255),
		Color.FromArgb(255, 150, 20),
		Color.FromArgb(110, 255, 40),
		Color.FromArgb(255, 60, 220),
		Color.FromArgb(255, 235, 40),
		Color.FromArgb(255, 45, 45),
		Color.FromArgb(40, 255, 210),
		Color.FromArgb(160, 90, 255)
	};

	public static readonly string[] ColorNames = new string[8] { "blue", "orange", "green", "pink", "yellow", "red", "teal", "purple" };

	/// <summary>The id of the game's image gallery used for the ring.</summary>
	public const ulong RingImage = 9638607684254058046uL;

	private static bool _down;

	private static double _lastLocal = -1000000000.0;

	private static FieldInfo _miniMapField;

	private static MethodInfo _sound;

	private static object _soundCat;

	private static bool _broken;

	public static int Sent;

	public static int Shown;

	/// <summary>The last 5 pings, newest first, for Ctrl+Shift+P.</summary>
	private static readonly List<(int player, PointF scene, double at)> _recent = new List<(int, PointF, double)>();

	private static int _jumpIndex;

	private static double _lastJump = -1000000000.0;

	private static bool _jumpDown;

	/// <summary>Colours that are hard to see on the minimap (it is mostly dark blue/green): see <see cref="MiniMapColor"/>.</summary>
	private static readonly bool[] _weakOnMiniMap = new bool[8] { true, false, false, false, false, true, false, true };

	private static int Slot(int player)
	{
		return (player % Colors.Length + Colors.Length) % Colors.Length;
	}

	private static int MiniMapLayers(int player)
	{
		if (!_weakOnMiniMap[Slot(player)])
		{
			return 1;
		}
		return 2;
	}

	/// <summary>The ring colour on the minimap: player 1's light blue is too close to the minimap's own, so it is darker there.</summary>
	private static Color MiniMapColor(int player)
	{
		if (Slot(player) != 0)
		{
			return ColorOf(player);
		}
		return Color.FromArgb(20, 120, 255);
	}

	public static Color ColorOf(int player)
	{
		return Colors[(player % Colors.Length + Colors.Length) % Colors.Length];
	}

	/// <summary>"Name (colour)", e.g. "Johnny (orange)".</summary>
	public static string DisplayName(int player)
	{
		if (!UiText.Chinese) return NameOf(player);
		string name = Session.Instance?.PlayerNameOf(player);
		if (string.IsNullOrEmpty(name)) name = "玩家 " + (player + 1);
		return name + "（" + UiText.ColorName(ColorNames[Slot(player)]) + "）";
	}

	// Keep the original representation in logs and messages sent to peers.
	public static string NameOf(int player)
	{
		string text = Session.Instance?.PlayerNameOf(player);
		return (string.IsNullOrEmpty(text) ? ("Player " + (player + 1)) : text) + " (" + ColorNames[(player % 8 + 8) % 8] + ")";
	}

	/// <summary>Ctrl+Shift+P: camera to the newest ping, then the next older one on each press (starts over after 4 s).</summary>
	private static void JumpKey()
	{
		bool flag = Replay.IsRealKeyDown(DXKeys.ControlKey) && Replay.IsRealKeyDown(DXKeys.ShiftKey) && Replay.IsRealKeyDown(DXKeys.P);
		if (flag && !_jumpDown)
		{
			(int, PointF, double) tuple;
			lock (_recent)
			{
				if (_recent.Count == 0)
				{
					_jumpDown = flag;
					Session.Instance?.ShowNotice("No pings yet (Shift + middle mouse button pings)", 3000, zh: "还没有标记，按 Shift + 鼠标中键可添加标记。");
					return;
				}
				if ((double)Environment.TickCount - _lastJump > 4000.0)
				{
					_jumpIndex = 0;
				}
				tuple = _recent[Math.Min(_jumpIndex, _recent.Count - 1)];
				_jumpIndex = (_jumpIndex + 1) % _recent.Count;
			}
			_lastJump = Environment.TickCount;
			DXScene current = DXScene.Current;
			if (current != null)
			{
				current.SetCameraCenter(tuple.Item2, current.CameraArea.Width);
				Log.Info("Camera to the ping from " + NameOf(tuple.Item1));
			}
		}
		_jumpDown = flag;
	}

	/// <summary>Called every frame while a co-op or recorded game runs: reads the ping input (real mouse and keys, never replayed).</summary>
	public static void Frame()
	{
		Session instance = Session.Instance;
		if (instance == null || !Session.LockstepRunning || instance.Replaying || _broken)
		{
			return;
		}
		try
		{
			JumpKey();
		}
		catch (Exception ex)
		{
			Log.Warn("Jump to ping: " + ex.Message);
		}
		try
		{
			DXMouseState current = DXMouseState.Current;
			int num;
			if (current != null && current.Buttons.Contains(DXMouseState.TButton.Middle))
			{
				num = (Replay.IsRealKeyDown(DXKeys.ShiftKey) ? 1 : 0);
				if (num != 0 && !_down && instance.Now - _lastLocal > 400.0)
				{
					PointF? pointF = MousePoint();
					if (pointF.HasValue)
					{
						_lastLocal = instance.Now;
						Show(instance.Me, pointF.Value, own: true);
						if (instance.Coop)
						{
							instance.CoopSendPing(instance.Me, pointF.Value.X, pointF.Value.Y);
						}
						Sent++;
					}
				}
			}
			else
			{
				num = 0;
			}
			_down = (byte)num != 0;
		}
		catch (Exception e)
		{
			_broken = true;
			Log.Error("Ping input disabled", e);
		}
	}

	private static object MiniMap()
	{
		object obj = Hud.Current();
		if (obj == null)
		{
			return null;
		}
		_miniMapField = _miniMapField ?? G.F("Class54::ominiMap_0");
		return _miniMapField.GetValue(obj);
	}

	/// <summary>The scene point under the mouse - on the minimap if the mouse is over it - or null outside the playable area.</summary>
	private static PointF? MousePoint()
	{
		object obj = Hud.Current();
		DXLevel current = DXLevel.Current;
		if (obj == null || current == null)
		{
			return null;
		}
		Point windowPosition = DXMouseState.Current.WindowPosition;
		if (MiniMap() is DXObject { Visible: not false, Scene: not null } dXObject && dXObject.ContainsPixelInObjectArea(windowPosition))
		{
			return DXHelper_Point.ChangeCoordinates(dXObject.PixelPointToObjectPoint(windowPosition), dXObject.InnerArea, current.PlayableArea);
		}
		PointF pointF = DXWorldGrid.ScenePointFromWorldPoint((PointF)Hud.F_MousePoint.GetValue(obj));
		if (!current.PlayableArea.Contains(pointF))
		{
			return null;
		}
		return pointF;
	}

	/// <summary>Shows a ping: a pulsing ring on the map and on the minimap for the player's ping time, and the sound.</summary>
	public static void Show(int player, PointF scenePoint, bool own)
	{
		DXScene current = DXScene.Current;
		DXLevel current2 = DXLevel.Current;
		if (current == null || current2 == null)
		{
			return;
		}
		Color colorHue = ColorOf(player);
		DXProject.Current.ImageGalleryFromID(9638607684254058046uL);
		Shown++;
		Config config = Session.Instance?.Cfg;
		if (config != null && !config.ShowPings)
		{
			Log.Info("Ping from " + NameOf(player) + " not shown (pings are off in this player's game options)");
			return;
		}
		int num = Math.Max(1, Math.Min(30, config?.PingSeconds ?? 5)) * 1000;
		Log.Info(string.Format("Ping from {0} at ({1:0.0}, {2:0.0}){3}", NameOf(player), scenePoint.X, scenePoint.Y, own ? " (this player)" : ""));
		lock (_recent)
		{
			_recent.Insert(0, (player, scenePoint, Environment.TickCount));
			if (_recent.Count > 5)
			{
				_recent.RemoveAt(5);
			}
			_jumpIndex = 0;
		}
		try
		{
			DXIsometricGridObject current3 = DXIsometricGridObject.Current;
			DXObject_ProjectClip dXObject_ProjectClip = OrderMarkers.NewMarker();
			if (current3 != null && dXObject_ProjectClip != null)
			{
				dXObject_ProjectClip.Center = DXWorldGrid.WorldPointFromScenePoint(scenePoint);
				dXObject_ProjectClip.ColorHue = colorHue;
				dXObject_ProjectClip.ScalingXY = 3f;
				current3.IsometricMiddle.AddObject(dXObject_ProjectClip);
				dXObject_ProjectClip.StartScript(0, loop: true, 1.2f);
				OrderMarkers.RemoveAfter(dXObject_ProjectClip, num);
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Ping on the map: " + ex.Message);
		}
		try
		{
			DXObject_ProjectClip dXObject_ProjectClip2 = OrderMarkers.NewMarker();
			if (MiniMap() is DXObject dXObject && dXObject_ProjectClip2 != null)
			{
				dXObject_ProjectClip2.Z = 16;
				dXObject_ProjectClip2.ColorHue = MiniMapColor(player);
				dXObject_ProjectClip2.InheritImageAttributes = false;
				dXObject.AddObject(dXObject_ProjectClip2);
				dXObject_ProjectClip2.ScalingXY = dXObject.Width * 0.12f / 1.2f;
				dXObject_ProjectClip2.Center = DXHelper_Point.ChangeCoordinates(scenePoint, current2.PlayableArea, dXObject.InnerArea);
				dXObject_ProjectClip2.StartScript(0, loop: true, 1.2f);
				OrderMarkers.RemoveAfter(dXObject_ProjectClip2, num);
			}
		}
		catch (Exception ex2)
		{
			Log.Warn("Ping on the minimap: " + ex2.Message);
		}
		try
		{
			if (_sound == null)
			{
				// Class51 is the game's sound manager; method_24 plays a named interface sound.
				_sound = G.M("Class51::method_24");
				_soundCat = Enum.Parse(G.T("ZX.ZXSoundCategory"), "Interface");
			}
			object value = G.F("Class51::class51_0").GetValue(null);
			if (value != null && (config == null || config.PingSound))
			{
				_sound.Invoke(value, new object[3] { _soundCat, "MapNotification", false });
			}
		}
		catch (Exception ex3)
		{
			Log.Warn("Ping sound: " + (ex3.InnerException ?? ex3).Message);
		}
	}
}
