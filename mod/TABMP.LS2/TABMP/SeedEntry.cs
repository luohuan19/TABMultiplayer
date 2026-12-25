using System;

namespace TABMP;

/// <summary>A map the players have played or saved in the launcher's seed book: seed, theme, length and zombie population.</summary>
public sealed class SeedEntry
{
	public DateTime When;

	public int Seed;

	public int Theme;

	public string ThemeName = "";

	public float Duration = 1f;

	public float Population = 1f;

	public string GameName = "";

	/// <summary>The player's own name for the map (optional).</summary>
	public string Label = "";

	public bool Favourite;

	/// <summary>0.16.0: the map's width in cells (256 = the vanilla size).</summary>
	public int Cells = 256;

	public string Title
	{
		get
		{
			if (string.IsNullOrWhiteSpace(Label))
			{
				if (string.IsNullOrWhiteSpace(GameName))
				{
					return (UiText.Chinese ? "种子 " : "Seed ") + Seed;
				}
				return GameName;
			}
			return Label;
		}
	}

	/// <summary>True when the other entry makes the same map (same seed, theme, duration, population and size).</summary>
	public bool SameMap(SeedEntry o)
	{
		if (o != null && o.Seed == Seed && o.Theme == Theme && o.Cells == Cells && Math.Abs(o.Duration - Duration) < 0.01f)
		{
			return Math.Abs(o.Population - Population) < 0.01f;
		}
		return false;
	}
}
