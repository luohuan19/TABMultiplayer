using System;
using System.Globalization;
using System.Text;

namespace TABMP.MP;

// --auto starts a fresh configuration. Only the local desktop seat
// consumes these UI choices. No simulation or network settings live here.
internal static class NativePreferences
{
    static string Read(string key) => Environment.GetEnvironmentVariable("TABMP_SEAT_" + key);

    static bool Flag(string key, bool fallback) => Read(key) switch
    {
        "0" => false,
        "1" => true,
        _ => fallback
    };

    static string Player(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var name = new StringBuilder(24);
        for (int i = 0; i < value.Length && name.Length < 24; i++)
        {
            char c = value[i];
            if (char.IsControl(c) || c == '|' || c == '=' ||
                (name.Length == 0 && char.IsWhiteSpace(c))) continue;
            if (!char.IsSurrogate(c)) name.Append(c);
            else if (char.IsSurrogatePair(value, i))
            {
                if (name.Length == 23) break;
                name.Append(c).Append(value[++i]);
            }
        }
        return name.ToString().TrimEnd();
    }

    internal static void Apply(Config cfg)
    {
        if (!ReplayClock.NativeSeat || ReplayClock.TestSeat) return;
        cfg.PlayerName = Player(Read("PLAYER"));
        cfg.ShowMoveMarkers = Flag("SHOW_MOVE", cfg.ShowMoveMarkers);
        cfg.ShowBuildMarkers = Flag("SHOW_BUILD", cfg.ShowBuildMarkers);
        cfg.ShowGhosts = Flag("SHOW_GHOSTS", cfg.ShowGhosts);
        cfg.ShowPings = Flag("SHOW_PINGS", cfg.ShowPings);
        cfg.PingSound = Flag("PING_SOUND", cfg.PingSound);
        cfg.ShowInfo = Flag("SHOW_INFO", cfg.ShowInfo);
        if (int.TryParse(Read("PING_SECONDS"), NumberStyles.None, CultureInfo.InvariantCulture, out int seconds)
            && seconds >= 1 && seconds <= 30) cfg.PingSeconds = seconds;
    }
}
