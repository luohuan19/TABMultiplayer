using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace TABMP.Launcher;

/// <summary>
/// The launcher's dark look: its colours and fonts, and factory methods for controls already styled with them
/// (positioned in the launcher's 96-dpi layout units; the form scales them).
/// </summary>
internal static class Theme
{
	/// <summary>A panel with a 1-pixel border, for the "cards" that group settings.</summary>
	private sealed class CardBox : Panel
	{
		public CardBox()
		{
			DoubleBuffered = true;
		}

		protected override void OnPaint(PaintEventArgs e)
		{
			base.OnPaint(e);
			using Pen pen = new Pen(Border);
			e.Graphics.DrawRectangle(pen, 0, 0, base.Width - 1, base.Height - 1);
		}
	}

	/// <summary>Window background.</summary>
	public static readonly Color Bg = Color.FromArgb(23, 24, 28);

	/// <summary>Navigation bar background.</summary>
	public static readonly Color Nav = Color.FromArgb(18, 19, 22);

	/// <summary>Card background.</summary>
	public static readonly Color Card = Color.FromArgb(34, 36, 42);

	/// <summary>Input field and normal button background.</summary>
	public static readonly Color Field = Color.FromArgb(44, 47, 54);

	/// <summary>Borders and separators.</summary>
	public static readonly Color Border = Color.FromArgb(58, 61, 70);

	/// <summary>Main text.</summary>
	public static readonly Color Text = Color.FromArgb(232, 232, 236);

	/// <summary>Secondary text (hints, disabled).</summary>
	public static readonly Color Sub = Color.FromArgb(150, 156, 166);

	/// <summary>The accent (orange): primary buttons, checked boxes, focus.</summary>
	public static readonly Color Accent = Color.FromArgb(232, 163, 60);

	public static readonly Color AccentDark = Color.FromArgb(180, 120, 35);

	/// <summary>Status colours: OK, error, warning.</summary>
	public static readonly Color Good = Color.FromArgb(76, 195, 138);

	public static readonly Color Bad = Color.FromArgb(229, 83, 75);

	public static readonly Color Warn = Color.FromArgb(227, 179, 65);

	// Reuse both sets when the launcher changes language. Keep Chinese lines within the fixed-height rows.
	private static readonly Font[] English = { new("Segoe UI", 9.75f), new("Segoe UI", 8.75f),
		new("Segoe UI Semibold", 10f), new("Segoe UI Semibold", 17f), new("Segoe UI Semibold", 11.5f), new("Segoe UI Semibold", 12.5f) };
	private static string ChineseFamily()
	{
		foreach (var name in new[] { "Microsoft YaHei UI", "Microsoft YaHei", "DengXian", "WenQuanYi Micro Hei", "Noto Sans CJK SC", "SimSun" })
		{
			try
			{
				using var family = new FontFamily(name);
				if (family.IsStyleAvailable(FontStyle.Regular)) return family.Name;
			}
			catch (ArgumentException) { }
		}
		return SystemFonts.MessageBoxFont.FontFamily.Name;
	}
	private static readonly string Cjk = ChineseFamily();
	private static readonly Font[] Chinese = { new(Cjk, 9f), new(Cjk, 8.5f),
		new(Cjk, 9.5f, FontStyle.Bold), new(Cjk, 16f, FontStyle.Bold),
		new(Cjk, 11f, FontStyle.Bold), new(Cjk, 12f, FontStyle.Bold) };
	private static Font[] Fonts => UiText.Chinese ? Chinese : English;
	public static Font Body => Fonts[0];
	public static Font Small => Fonts[1];
	public static Font Bold => Fonts[2];
	public static Font H1 => Fonts[3];
	public static Font H2 => Fonts[4];
	public static Font Big => Fonts[5];

	/// <summary>The shared tooltip for every control (long display time for the longer hints).</summary>
	public static readonly ToolTip Tip = new ToolTip
	{
		AutoPopDelay = 15000,
		InitialDelay = 400,
		ReshowDelay = 100,
		ShowAlways = true
	};

	/// <summary>A transparent auto-sized label; <paramref name="w"/> &gt; 0 wraps it at that width.</summary>
	public static Label L(string t, int x, int y, Font f = null, Color? c = null, int w = 0)
	{
		Label label = new Label
		{
			Text = t,
			Location = new Point(x, y),
			Font = (f ?? Body),
			ForeColor = (c ?? Text),
			BackColor = Color.Transparent
		};
		label.AutoSize = true;
		if (w > 0)
		{
			label.MaximumSize = new Size(w, 0);
		}
		return label;
	}

	/// <summary>A flat button; <paramref name="primary"/> makes it the accent-coloured main action.</summary>
	public static Button Btn(string t, int x, int y, int w, int h = 32, bool primary = false)
	{
		Button button = new Button();
		button.Text = t;
		button.Location = new Point(x, y);
		button.Size = new Size(w, h);
		button.FlatStyle = FlatStyle.Flat;
		button.Cursor = Cursors.Hand;
		button.BackColor = (primary ? Accent : Field);
		button.ForeColor = (primary ? Color.FromArgb(20, 20, 20) : Text);
		button.Font = (primary ? Big : Body);
		button.UseVisualStyleBackColor = false;
		button.TabStop = true;
		button.FlatAppearance.BorderColor = (primary ? Accent : Border);
		button.FlatAppearance.MouseOverBackColor = (primary ? Color.FromArgb(245, 180, 80) : Color.FromArgb(56, 60, 68));
		button.FlatAppearance.MouseDownBackColor = (primary ? AccentDark : Color.FromArgb(66, 70, 80));
		return button;
	}

	private sealed class CloudMenuRenderer : ToolStripSystemRenderer
	{
		protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e) { }
		protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
		{
			using var brush = new SolidBrush(e.Item.Selected ? Field : Card);
			e.Graphics.FillRectangle(brush, new Rectangle(Point.Empty, e.Item.Size));
		}
	}

	// The optional cloud component owns its layout. Use the same palette,
	// spacing and action hierarchy as the rest of the launcher.
	internal static void CloudControls(Control root)
	{
		root.Font = Body;
		root.BackColor = Bg;
		root.ForeColor = Text;
		void Apply(Control control)
		{
			if (control is Button b)
			{
				bool primary = b.Name == "primary";
				b.FlatStyle = FlatStyle.Flat;
				b.Cursor = Cursors.Hand;
				b.BackColor = primary ? Accent : Field;
				b.ForeColor = primary ? Bg : b.ForeColor == Color.DarkRed ? Bad : Text;
				if (primary)
				{
					b.EnabledChanged += delegate { b.BackColor = b.Enabled ? Accent : Field; };
					if (!b.Enabled) b.BackColor = Field;
				}
				b.Font = primary ? Bold : Body;
				b.Padding = new Padding(6, 2, 6, 2);
				b.UseVisualStyleBackColor = false;
				b.FlatAppearance.BorderColor = primary ? Accent : Border;
				b.FlatAppearance.MouseOverBackColor = primary ? Color.FromArgb(245, 180, 80) : Border;
			}
			else if (control is TextBox t)
			{
				t.BackColor = t.ReadOnly ? Nav : Field;
				t.ForeColor = Text;
				t.BorderStyle = BorderStyle.FixedSingle;
			}
			else if (control is ComboBox combo)
			{
				combo.FlatStyle = FlatStyle.Flat;
				combo.BackColor = Field;
				combo.ForeColor = Text;
			}
			else if (control is NumericUpDown number)
			{
				number.BorderStyle = BorderStyle.FixedSingle;
				number.BackColor = Field;
				number.ForeColor = Text;
				return;
			}
			else if (control is MenuStrip menu)
			{
				menu.BackColor = Card;
				menu.ForeColor = Text;
				menu.Font = Small;
				menu.Renderer = new CloudMenuRenderer();
			}
			else if (control is Label label)
			{
				label.ForeColor = label.Name == "status" ? Accent : label.Name == "hint" ? Sub : Text;
				if (label.Name == "title") label.Font = H1;
			}
			else if (control.Name == "card") control.BackColor = Card;
			foreach (Control child in control.Controls) Apply(child);
		}
		Apply(root);
	}

	/// <summary>A dark text box.</summary>
	public static TextBox Box(string t, int x, int y, int w)
	{
		return new TextBox
		{
			Text = t,
			Location = new Point(x, y),
			Width = w,
			BackColor = Field,
			ForeColor = Text,
			BorderStyle = BorderStyle.FixedSingle,
			Font = Body
		};
	}

	/// <summary>A dark number box; the value is clamped to the range.</summary>
	public static NumericUpDown Num(int v, int min, int max, int x, int y, int w = 90)
	{
		return new NumericUpDown
		{
			Minimum = min,
			Maximum = max,
			Value = Math.Max(min, Math.Min(max, v)),
			Location = new Point(x, y),
			Width = w,
			BackColor = Field,
			ForeColor = Text,
			BorderStyle = BorderStyle.FixedSingle,
			Font = Body
		};
	}

	/// <summary>A dark drop-down list (or an editable combo box).</summary>
	public static ComboBox Combo(int x, int y, int w, bool editable = false)
	{
		return new ComboBox
		{
			Location = new Point(x, y),
			Width = w,
			DropDownStyle = (editable ? ComboBoxStyle.DropDown : ComboBoxStyle.DropDownList),
			FlatStyle = FlatStyle.Flat,
			BackColor = Field,
			ForeColor = Text,
			Font = Body
		};
	}

	/// <summary>A dark check box whose text wraps at <paramref name="maxWidth"/>.</summary>
	public static DarkCheck Check(string t, bool v, int x, int y, int maxWidth = 660)
	{
		return new DarkCheck(t, v, maxWidth)
		{
			Location = new Point(x, y),
			Font = Body,
			ForeColor = Text
		};
	}

	/// <summary>A bordered card with an optional title.</summary>
	public static Panel CardPanel(string title, int x, int y, int w, int h)
	{
		CardBox cardBox = new CardBox
		{
			Location = new Point(x, y),
			Size = new Size(w, h),
			BackColor = Card
		};
		if (title != null)
		{
			cardBox.Controls.Add(L(title, 16, 12, H2));
		}
		return cardBox;
	}

	[DllImport("dwmapi.dll")]
	private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int val, int size);

	/// <summary>
	/// Asks Windows for a dark title bar (DWMWA_USE_IMMERSIVE_DARK_MODE: attribute 20, or 19 on Windows 10 builds
	/// before 20H1). Ignored where it isn't supported.
	/// </summary>
	public static void DarkTitleBar(IntPtr h)
	{
		try
		{
			int val = 1;
			if (DwmSetWindowAttribute(h, 20, ref val, 4) != 0)
			{
				DwmSetWindowAttribute(h, 19, ref val, 4);
			}
		}
		catch
		{
		}
	}
}
