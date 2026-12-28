using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

// Shared by JoinRoom.exe and the optional PowerShell 5.1 adapter.
// Stay compatible with the .NET Framework C# 5 compiler.
public sealed class FiveSeatExport
{
    internal sealed class Unavailable : Exception
    {
        internal Unavailable(string text) : base(text) { }
    }

    public string Name { get; private set; }
    readonly string content;

    FiveSeatExport(string slot, string text)
    {
        Name = "five-seat-" + slot + ".txt";
        content = text;
    }

    // Rebuild the log prefix for verify_native.py. Do not export actual times,
    // thread IDs, system information or the untyped suffix of any message.
    const string Prefix = "00:00:00.000 [INF] [T1] ";
    static readonly Regex Log = new Regex(@"\A[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{3} \[INF\] \[T[0-9]+\] ");
    static readonly Regex Opening = new Regex(
        @"\A(?:SEAT OPENING local=[A-F0-9]{16} restored=[A-F0-9]{16}" +
        @"|SEAT READY slot=([1-5]) players=5 start=[A-F0-9]{16}" +
        @"|NATIVE BEGIN source=False count=[0-9]+ rows=[A-F0-9]{16}" +
        @"|NATIVE READY authorityTick=0 authorityHash=[A-F0-9]{16} localTicks=0)\z");
    static readonly Regex State = new Regex(
        @"\ANATIVE (?:MIRROR|COMPLETE slot=[1-5] localTicks=0) ticks=[0-9]+ rows=[0-9]+ " +
        @"hash=[A-F0-9]{16} colony=[A-F0-9]{16} grid=[A-F0-9]{16} updates=[0-9]+ " +
        @"created=[0-9]+ removed=[0-9]+ poses=[0-9]+ bytes=[0-9]+ maxBytes=[0-9]+ " +
        @"workMs=[0-9]+[.,][0-9] positionsMs=[0-9]+[.,][0-9](?= |\z)");
    static readonly Regex Render = new Regex(
        @"\ANATIVE RENDER players=5 through=[0-9]+ frames=[0-9]+ focusedFrames=[0-9]+ unfocusedFrames=[0-9]+ " +
        @"focusLosses=[0-9]+ intervals=[0-9]+ elapsedMs=[0-9]+\.[0-9] focusedMs=[0-9]+\.[0-9] " +
        @"fps=[0-9]+\.[0-9]{2} p95FrameMs=[0-9]+\.[0-9] p99FrameMs=[0-9]+\.[0-9] " +
        @"over50ms=[0-9]+ maxFrameMs=[0-9]+\.[0-9]\z");
    static readonly Regex Sound = new Regex(
        @"\ANATIVE EVENTS tick=[0-9]+ messages=[0-9]+ alerts=[0-9]+ effects=[0-9]+ unavailable=[0-9]+ " +
        @"droppedSounds=[0-9]+ droppedNotices=[0-9]+ positional=[0-9]+ emptyGroups=[0-9]+ " +
        @"mixerCalls=[0-9]+ mixerAccepted=[0-9]+ soundMissing=[0-9]+ soundErrors=[0-9]+\z");
    static readonly Regex Peak = new Regex(@" sessionRttPeak=[0-9]+\.[0-9]/[0-9]+\.[0-9]/[0-9]+(?= |\z)");
    static readonly Regex Low = new Regex(
        @" fgLow=[0-9]+\.[0-9]/[0-9]+\.[0-9]/(?:-1\.0|[0-9]+\.[0-9])/[0-9]+/[01] " +
        @"fgWindow=[0-9]+\.[0-9]/[0-9]+/[0-9]+\.[0-9] fgFrame=[0-9]+\.[0-9]/[0-9]+\.[0-9]/[0-9]+\.[0-9]/[0-9]+(?= |\z)");

    // Only the launcher's known directory depth. Never follow junctions.
    static bool Plain(string dir)
    {
        return Directory.Exists(dir) && (File.GetAttributes(dir) & FileAttributes.ReparsePoint) == 0;
    }

    static bool LocalDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path)) return false;
        string full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        var drive = new DriveInfo(Path.GetPathRoot(full));
        if (drive.DriveType != DriveType.Fixed && drive.DriveType != DriveType.Ram) return false;
        for (var dir = new DirectoryInfo(full); dir != null; dir = dir.Parent)
            if (!Plain(dir.FullName)) return false;
        return true;
    }

    static FileInfo Find(string local, int recent)
    {
        if (!LocalDirectory(local)) return null;
        string tabmp = Path.Combine(local, "TABMP"), root = Path.Combine(tabmp, "probe");
        if (!Plain(tabmp) || !Plain(root)) return null;
        return Directory.EnumerateDirectories(root)
            .Where(x => Regex.IsMatch(Path.GetFileName(x), @"\A[0-9a-fA-F]{32}\z") && Plain(x))
            .Select(x => Path.Combine(x, "mod")).Where(Plain)
            .Select(x => Path.Combine(x, "logs")).Where(Plain)
            .SelectMany(x => new DirectoryInfo(x).EnumerateFiles("TABMP_replay_woven_seat?.log"))
            .Where(f => Regex.IsMatch(f.Name, @"\ATABMP_replay_woven_seat[1-6]\.log\z") &&
                        (f.Attributes & FileAttributes.ReparsePoint) == 0)
            .OrderByDescending(f => f.LastWriteTimeUtc).ThenBy(f => f.FullName)
            .ElementAtOrDefault(recent - 1);
    }

    public static FiveSeatExport Read(int recent)
    {
        return Read(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), recent);
    }

    internal static FiveSeatExport Read(string local, int recent)
    {
        var file = Find(local, recent);
        if (file == null) throw new Unavailable("找不到本机对局记录。请在实际参战的电脑和用户账户下导出。");
        string slot = null, sound = null, low = null, peak = null;
        bool complete = false, ready = false, closed = false;
        var output = new StringBuilder();
        foreach (string line in File.ReadLines(file.FullName, Encoding.UTF8))
        {
            if (line.Length > 8192) continue;
            var prefix = Log.Match(line);
            if (!prefix.Success) continue;
            string body = line.Substring(prefix.Length);
            if (body.StartsWith("NATIVE RETURN ", StringComparison.Ordinal))
                throw new Unavailable("这是重返上局后的记录。五席验收需要从开局到关房的连续记录。");
            if (body.StartsWith("SEAT RECONNECT ", StringComparison.Ordinal))
            {
                if (!complete || closed || body != "SEAT RECONNECT restored=0")
                    throw new Unavailable("本局连接记录不连续。自动重连的对局请单独验证。");
                closed = true;
                output.Append(Prefix).AppendLine(body);
            }
            var start = Opening.Match(body);
            if (start.Success)
            {
                if (start.Groups[1].Success) slot = start.Groups[1].Value;
                if (body.StartsWith("NATIVE READY ", StringComparison.Ordinal)) ready = true;
                output.Append(Prefix).AppendLine(start.Value);
            }
            var state = State.Match(body);
            if (state.Success)
            {
                output.Append(Prefix).AppendLine(state.Value);
                if (body.StartsWith("NATIVE COMPLETE ", StringComparison.Ordinal)) complete = true;
            }
            // CloseSeat emits its final cumulative report *after* COMPLETE.
            if (complete && Render.IsMatch(body)) output.Append(Prefix).AppendLine(body);
            if (Sound.IsMatch(body)) sound = body;
            if (body.StartsWith("SEAT DISPLAY ", StringComparison.Ordinal))
            {
                var slow = Low.Match(body);
                if (slow.Success) low = slow.Value;
                var rtt = Peak.Match(body);
                if (rtt.Success) peak = rtt.Value;
            }
        }
        if (slot == null || !file.Name.EndsWith("seat" + slot + ".log", StringComparison.Ordinal))
            throw new Unavailable("最近一局缺少五人房间的席位记录。请确认五人都已进入同一个云端房间。");
        if (!complete || !ready || !closed)
            throw new Unavailable("最近一局还没有完整记录。请等房主保存并关房，游戏正常退出后再试。");
        if (sound != null) output.Append(Prefix).AppendLine(sound);
        if (low != null) output.Append(Prefix).Append("SEAT").AppendLine(low);
        if (peak != null) output.Append(Prefix).Append("SEAT").AppendLine(peak);
        return new FiveSeatExport(slot, output.ToString());
    }

    public string Save(string destination)
    {
        if (!LocalDirectory(destination)) throw new Unavailable("请选择本机磁盘上的普通文件夹。");
        string path = Path.Combine(destination, Name);
        if (File.Exists(path)) throw new Unavailable("该文件夹中已有 " + Name + "，请改选新文件夹。旧文件已保留。");
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
        using (var writer = new StreamWriter(stream, new UTF8Encoding(false))) writer.Write(content);
        return path;
    }
}
