using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using DXVision;
using TABMP.Game;

namespace TABMP.MP;

/// <summary>
/// Building "ghosts": while a co-op player is choosing where to place a building, the other players see that
/// footprint on their screens (green, with red cells where it can't go), so they don't build on the same spot.
/// <para>Each PC reads its own placement cursor every frame and sends its state over the co-op channel when it changes
/// (at most every 100 ms) and once a second while it stays the same. A remote ghost that isn't refreshed for 1.5 s is
/// hidden. Ghosts are display only: they are not part of the simulation.</para>
/// </summary>
public static class Ghosts
{
	/// <summary>One player's placement cursor: building type, cell area, overall validity and up to 10x10 blocked cells.</summary>
	private struct State
	{
		public bool On;

		public string Type;

		public RectangleF Area;

		public bool Valid;

		/// <summary>Bit (x*10 + y) set for each blocked cell: cells 0-63 in Bad0, 64-99 in Bad1.</summary>
		public ulong Bad0;

		public ulong Bad1;
	}

	/// <summary>Another player's ghost: its last state, when it arrived, and the scene objects drawing it.</summary>
	private sealed class Remote
	{
		public State S;

		public double At;

		/// <summary>The ghost's root object; <see cref="Tiles"/> are its 10x10 cell tiles (the unused ones hidden).</summary>
		public DXObject Foot;

		public DXObject[,] Tiles;

		// The last successful draw on this layer. Keep-alives only refresh S and At.
		public State Applied;

		public object Layer;
	}

	/// <summary>The last state sent and when (for change detection and the keep-alive).</summary>
	private static State _sent;

	private static double _sentAt;

	/// <summary>Class54.zxcommand_0: the HUD's current command (a placement command while placing).</summary>
	private static FieldInfo _fCmd;

	/// <summary>Class54.ocellAreaCursor_0: the HUD's placement cursor object.</summary>
	private static FieldInfo _fCursor;

	/// <summary>OCellAreaCursor.dxobject_4: the cursor's cell tiles (a blocked cell is drawn with a hue rotation).</summary>
	private static FieldInfo _fTiles;

	private static PropertyInfo _pValid;

	/// <summary>Ghost messages sent and received this session (for the session report).</summary>
	public static int Sent;

	public static int Received;

	/// <summary>The other players' ghosts by player number; filled from the network thread, so guarded by <see cref="_lock"/>.</summary>
	private static readonly Dictionary<int, Remote> _remote = new Dictionary<int, Remote>();

	private static readonly object _lock = new object();

	private static readonly Stopwatch _clock = Stopwatch.StartNew();

	/// <summary>The game's cursor tile image and a tile to copy its image area from (so ghosts look like the game's cursor).</summary>
	private static DXImage _tileImage;

	private static DXObject _tileModel;

	/// <summary>Errors already logged, by place: each is logged once per run.</summary>
	private static readonly HashSet<string> _logged = new HashSet<string>();

	private static double Now => _clock.Elapsed.TotalMilliseconds;

	/// <summary>Called every frame in a co-op session: sends this player's cursor and draws the others'.</summary>
	public static void Frame(Session s)
	{
		try
		{
			Capture(s);
		}
		catch (Exception e)
		{
			LogOnce("capture", e);
		}
		try
		{
			Draw(s);
		}
		catch (Exception e2)
		{
			LogOnce("draw", e2);
		}
	}

	/// <summary>Reads this player's placement cursor and sends it if it changed (rate-limited) or as a keep-alive.</summary>
	private static void Capture(Session s)
	{
		double now = Now;
		State s2 = default(State);
		object obj = Hud.Current();
		if (obj != null)
		{
			_fCmd = _fCmd ?? G.F("Class54::zxcommand_0");
			_fCursor = _fCursor ?? G.F("Class54::ocellAreaCursor_0");
			object value = _fCmd.GetValue(obj);
			DXObject dXObject = _fCursor.GetValue(obj) as DXObject;
			if (value != null && dXObject != null && dXObject.Scene != null && Hud.IsPlacement(value))
			{
				Type type = value.GetType().GetProperty("EntityType")?.GetValue(value) as Type;
				if (type != null)
				{
					_pValid = _pValid ?? dXObject.GetType().GetProperty("IsValid", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
					State state = default(State);
					state.On = true;
					state.Type = type.FullName;
					state.Area = dXObject.Area;
					state.Valid = _pValid == null || (bool)_pValid.GetValue(dXObject);
					s2 = state;
					try
					{
						_fTiles = _fTiles ?? G.F("ZX.GUI.OCellAreaCursor::dxobject_4");
						if (_fTiles.GetValue(dXObject) is DXObject[,] array)
						{
							if (_tileImage == null)
							{
								_tileModel = array[0, 0];
								_tileImage = _tileModel?.Image;
							}
							int num = Math.Min(10, (int)Math.Round(s2.Area.Width));
							int num2 = Math.Min(10, (int)Math.Round(s2.Area.Height));
							for (int i = 0; i < num; i++)
							{
								for (int j = 0; j < num2; j++)
								{
									if (array[i, j] != null && array[i, j].HueRotation != 0f)
									{
										SetBad(ref s2, i * 10 + j);
									}
								}
							}
						}
					}
					catch (Exception e)
					{
						LogOnce("tiles", e);
					}
				}
			}
		}
		// num3 = "don't send now": an unchanged cursor is resent after 1 s; a changed one waits until 100 ms after the last send.
		bool num3;
		if (s2.On == _sent.On && (!s2.On || (!(s2.Type != _sent.Type) && !(s2.Area != _sent.Area) && s2.Valid == _sent.Valid && s2.Bad0 == _sent.Bad0 && s2.Bad1 == _sent.Bad1)))
		{
			if (!s2.On)
			{
				return;
			}
			num3 = !(now - _sentAt > 1000.0);
		}
		else
		{
			num3 = now - _sentAt < 100.0;
		}
		if (!num3)
		{
			_sent = s2;
			_sentAt = now;
			s.CoopSendGhost(s.Me, s2.On, s2.Type ?? "", s2.Area, s2.Valid, s2.Bad0, s2.Bad1);
			Sent++;
		}
	}

	/// <summary>A ghost from another player (network thread). Implausible areas are ignored.</summary>
	public static void OnMessage(int player, bool on, string type, RectangleF area, bool valid, ulong bad0, ulong bad1)
	{
		if (player < 0 || player > 7 || (on && (area.Width <= 0f || area.Height <= 0f || area.Width > 20f || area.Height > 20f || float.IsNaN(area.X) || float.IsNaN(area.Y) || Math.Abs(area.X) > 4096f || Math.Abs(area.Y) > 4096f)))
		{
			return;
		}
		lock (_lock)
		{
			if (!_remote.TryGetValue(player, out var value))
			{
				value = (_remote[player] = new Remote());
			}
			value.S = new State
			{
				On = on,
				Type = type,
				Area = area,
				Valid = valid,
				Bad0 = bad0,
				Bad1 = bad1
			};
			value.At = Now;
		}
		Received++;
	}

	/// <summary>Ghosts are shown only with both ShowGhosts and OrderMarkers on.</summary>
	private static bool Shown(Session s)
	{
		if (s.Cfg.ShowGhosts)
		{
			return s.Cfg.OrderMarkers;
		}
		return false;
	}

	/// <summary>Draws (or hides) each remote ghost in the isometric layer; never this player's own.</summary>
	private static void Draw(Session s)
	{
		DXIsometricGridObject current = DXIsometricGridObject.Current;
		lock (_lock)
		{
			double now = Now;
			foreach (KeyValuePair<int, Remote> item in _remote)
			{
				Remote value = item.Value;
				if (!Shown(s) || current == null || !value.S.On || now - value.At >= 1500.0 || item.Key == s.Me)
				{
					Hide(value);
					continue;
				}
				if (value.Foot == null)
				{
					value.Foot = NativeGhost(out value.Tiles);
				}
				var layer = current.IsometricMiddle;
				if (value.Foot.Scene == null || !ReferenceEquals(value.Layer, layer))
				{
					value.Applied.On = false;
					if (value.Foot.Scene != null)
					{
						value.Foot.RemoveFromParent();
					}
					layer.AddObject(value.Foot);
					value.Layer = layer;
				}
				Apply(value);
			}
		}
	}

	private static void Apply(Remote ghost)
	{
		State previous = ghost.Applied;
		State next = ghost.S;
		bool refresh = !previous.On || !ghost.Foot.Visible;
		bool areaChanged = refresh || previous.Area != next.Area;
		bool cellsChanged = refresh || previous.Area.Size != next.Area.Size || previous.Valid != next.Valid
			|| previous.Bad0 != next.Bad0 || previous.Bad1 != next.Bad1;
		if (!areaChanged && !cellsChanged)
		{
			return;
		}
		// A failed engine setter must force a full repaint on the next frame.
		ghost.Applied.On = false;
		if (areaChanged)
		{
			ghost.Foot.Area = next.Area;
		}
		if (cellsChanged)
		{
			int width = Math.Min(10, (int)Math.Round(next.Area.Width));
			int height = Math.Min(10, (int)Math.Round(next.Area.Height));
			int oldWidth = refresh ? 10 : Math.Min(10, (int)Math.Round(previous.Area.Width));
			int oldHeight = refresh ? 10 : Math.Min(10, (int)Math.Round(previous.Area.Height));
			int columns = Math.Max(width, oldWidth);
			int rows = Math.Max(height, oldHeight);
			for (int x = 0; x < columns; x++)
			{
				for (int y = 0; y < rows; y++)
				{
					bool visible = x < width && y < height;
					bool wasVisible = x < oldWidth && y < oldHeight;
					if (refresh || visible != wasVisible)
					{
						ghost.Tiles[x, y].Visible = visible;
					}
					if (!visible)
					{
						continue;
					}
					int index = x * 10 + y;
					bool blocked = IsBad(next, index);
					if (refresh || !wasVisible || blocked != IsBad(previous, index))
					{
						ghost.Tiles[x, y].HueRotation = blocked ? -80f : 0f;
					}
				}
			}
		}
		if (refresh)
		{
			ghost.Foot.Visible = true;
		}
		ghost.Applied = next;
	}

	/// <summary>The game's cursor tile image, taken from the HUD's cursor; null (plain green tiles) if it can't be found.</summary>
	private static DXImage TileImage()
	{
		if (_tileImage != null)
		{
			return _tileImage;
		}
		try
		{
			object obj = Hud.Current();
			_fCursor = _fCursor ?? G.F("Class54::ocellAreaCursor_0");
			_fTiles = _fTiles ?? G.F("ZX.GUI.OCellAreaCursor::dxobject_4");
			object obj2 = ((obj != null) ? _fCursor.GetValue(obj) : null);
			if (obj2 != null && _fTiles.GetValue(obj2) is DXObject[,] array)
			{
				_tileModel = array[0, 0];
				_tileImage = _tileModel?.Image;
			}
		}
		catch (Exception e)
		{
			LogOnce("tile image", e);
		}
		if (_tileImage == null)
		{
			LogOnce("tile image", new Exception("the game's cursor tile image wasn't found - plain green tiles"));
		}
		return _tileImage;
	}

	/// <summary>Builds a ghost: a root object with 10x10 semi-transparent tiles and a slow pulsing opacity.</summary>
	private static DXObject NativeGhost(out DXObject[,] tiles)
	{
		DXImage dXImage = TileImage();
		DXObject dXObject = new DXObject("_TABMPGhost")
		{
			Size = new SizeF(1f, 1f),
			InheritImageAttributes = false
		};
		tiles = new DXObject[10, 10];
		for (int i = 0; i < 10; i++)
		{
			for (int j = 0; j < 10; j++)
			{
				DXObject dXObject2 = new DXObject
				{
					X = i,
					Y = j,
					Size = new SizeF(1f, 1f),
					InheritImageAttributes = false,
					Opacity = 0.7f,
					Saturation = 2f,
					BlendMode = DXObject.TBlendMode.Normal
				};
				if (dXImage != null && _tileModel != null)
				{
					dXObject2.Image = dXImage;
					dXObject2.ImageArea = _tileModel.ImageArea;
					dXObject2.ImageAreaFactor = _tileModel.ImageAreaFactor;
				}
				else
				{
					dXObject2.Image = DXImage.FromColor(Color.FromArgb(160, 90, 255, 60));
				}
				tiles[i, j] = dXObject2;
				dXObject.AddObject(dXObject2);
			}
		}
		DXClip dXClip = dXObject.Animation.NewClip(loop: true);
		dXClip.NewTransition(1000).RangeOpacity = new DXRange<float?>(1f, 0.8f);
		dXClip.NewTransition(1000).RangeOpacity = new DXRange<float?>(0.8f, 1f);
		dXObject.Animation.FollowGameSpeed = false;
		return dXObject;
	}

	/// <summary>Marks cell k (x*10 + y) as blocked.</summary>
	private static void SetBad(ref State s, int k)
	{
		if (k < 64)
		{
			s.Bad0 |= (ulong)(1L << k);
		}
		else
		{
			s.Bad1 |= (ulong)(1L << k - 64);
		}
	}

	/// <summary>Invalid placements tint all cells red, otherwise only blocked cells are red.</summary>
	private static bool IsBad(in State s, int k)
	{
		if (!s.Valid)
		{
			return true;
		}
		if (k >= 64)
		{
			return (s.Bad1 & (ulong)(1L << k - 64)) != 0;
		}
		return (s.Bad0 & (ulong)(1L << k)) != 0;
	}

	private static void Hide(Remote r)
	{
		r.Applied.On = false;
		if (r.Foot != null && r.Foot.Visible)
		{
			r.Foot.Visible = false;
		}
	}

	/// <summary>Removes all ghosts (at a session start or end).</summary>
	public static void Reset()
	{
		lock (_lock)
		{
			foreach (Remote value in _remote.Values)
			{
				try
				{
					value.Foot?.RemoveFromParent();
				}
				catch
				{
				}
			}
			_remote.Clear();
		}
		_sent = default(State);
		_sentAt = 0.0;
	}

	private static void LogOnce(string what, Exception e)
	{
		if (_logged.Add(what))
		{
			Log.Warn("Ghosts (" + what + "): " + e.Message);
		}
	}

	/// <summary>Writes a ghost message body (the counterpart of <see cref="Read"/>).</summary>
	public static void Write(BinaryWriter w, int player, bool on, string type, RectangleF a, bool valid, ulong bad0, ulong bad1)
	{
		w.Write((byte)player);
		w.Write(on);
		w.Write(type ?? "");
		w.Write(a.X);
		w.Write(a.Y);
		w.Write(a.Width);
		w.Write(a.Height);
		w.Write(valid);
		w.Write(bad0);
		w.Write(bad1);
	}

	/// <summary>Reads a ghost message body; an over-long type name is dropped.</summary>
	public static void Read(BinaryReader r, out int player, out bool on, out string type, out RectangleF a, out bool valid, out ulong bad0, out ulong bad1)
	{
		player = r.ReadByte();
		on = r.ReadBoolean();
		type = r.ReadString();
		if (type.Length > 200)
		{
			type = "";
		}
		a = new RectangleF(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
		valid = r.ReadBoolean();
		bad0 = r.ReadUInt64();
		bad1 = r.ReadUInt64();
	}
}
