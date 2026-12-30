using System;
using System.Drawing;
using System.Text;
using DXVision;

namespace TABMP.MP;

// The game runs a single shared colony. Never change Me, the command
// owner or lockstep roster to display a human player's name or colour.
public sealed partial class Session
{
    NativeSocial nativeSocial;
    string[] seatNames;
    bool?[] seatOnline;
    Action<int, string, bool> onPlayer;
    Action<int, float, float> onPing;
    Action<int, bool, RectangleF, bool, ulong, ulong> onGhost;

    internal int NativeIndex => ticket == null ? 0 : ticket.Slot - 1;
    string NativeName(int index) =>
        seatNames != null && (uint)index < (uint)seatNames.Length ? seatNames[index] : null;

    void StartNativeParticipants()
    {
        seatNames = new string[ticket.Players];
        seatOnline = new bool?[ticket.Players];
        onPlayer = NativePlayer;
        onPing = ReceiveNativePing;
        onGhost = ReceiveNativeGhost;
        string name = ReplayClock.TestSeat ? "" : NativeSocial.Clean(Cfg.PlayerName);
        seatNames[NativeIndex] = name;
        seatOnline[NativeIndex] = true;
        if (!seat.SetName(name)) Log.Warn("Could not announce the local display name");
    }

    internal string NativePlayerList()
    {
        if (seatNames == null) return "";
        int online = 0;
        foreach (bool? active in seatOnline) if (active == true) online++;
        var text = new StringBuilder("玩家列表  ·  在线 ").Append(online).Append(" / ").Append(seatNames.Length);
        for (int i = 0; i < seatNames.Length; i++)
        {
            if (seatOnline[i] == false && seatNames[i] == null)
            {
                text.Append("\n\n席位 ").Append(i + 1).Append("  空位");
                continue;
            }
            text.Append("\n\n").Append(Pings.DisplayName(i));
            if (i == 0) text.Append("  房主");
            if (i == NativeIndex) text.Append("  你");
            if (!seatOnline[i].HasValue) text.Append("  正在连接");
            else if (seatOnline[i] == false) text.Append("  暂离");
        }
        return text.ToString();
    }

    void NativePlayer(int slot, string name, bool online)
    {
        int i = slot - 1;
        if ((uint)i >= (uint)seatNames.Length) return;
        bool? previous = seatOnline[i];
        bool vacant = previous == false && seatNames[i] == null;
        string departing = !online && previous.HasValue && name == null ? Pings.DisplayName(i) : null;
        seatOnline[i] = online;
        seatNames[i] = name;
        if (ReplayClock.TestSeat || i == NativeIndex || !previous.HasValue) return;
        if (previous == online && departing == null) return;
        if (!online) Ghosts.OnMessage(i, false, "", RectangleF.Empty, false, 0, 0);
        ShowNotice(departing != null ? departing + "已离开游戏，席位已空出。" :
            Pings.DisplayName(i) + (!online ? "已暂离游戏。" : vacant ? "已加入游戏。" : "已回到游戏。"), 3500);
    }

    internal void NativePing(PointF point) => seat?.Ping(point.X, point.Y);

    void NativePause(bool paused)
    {
        // The original postfix filters ApplyingRemotePause, but its mayor
        // guard is co-op only. Native seats use the replay loader.
        if (seat == null || checkedTick < 0 || seat.Failure != null ||
            seat.EndedAt != 0 || Mayors.NativeModalPause || EndGame.Active) return;
        if (!seat.Pause(paused))
            ShowNotice("暂停状态未发送，请等待连接恢复。", 3000);
    }

    void ReceiveNativePing(int slot, float x, float y)
    {
        if (ReplayClock.TestSeat || slot == ticket.Slot || slot < 1 || slot > ticket.Players) return;
        var point = new PointF(x, y);
        if (DXLevel.Current?.PlayableArea.Contains(point) == true)
            Pings.Show(slot - 1, point, own: false);
    }

    internal void NativeGhost(bool on, RectangleF area, bool valid, ulong bad0, ulong bad1) =>
        seat?.Ghost(on, area, valid, bad0, bad1);

    void ReceiveNativeGhost(int slot, bool on, RectangleF area, bool valid, ulong bad0, ulong bad1)
    {
        if (ReplayClock.TestSeat || slot == ticket.Slot || slot < 1 || slot > ticket.Players) return;
        Ghosts.OnMessage(slot - 1, on, "", area, valid, bad0, bad1);
    }

    void NativeParticipantsFrame()
    {
        seat.ReadSocial(onPlayer, onPing, onGhost);
        if (ReplayClock.TestSeat) return;
        Pings.Frame();
        Ghosts.Frame(this);
    }
}
