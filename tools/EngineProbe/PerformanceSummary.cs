using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

// Standalone net48 launcher. Only typed, explicitly selected measurements
// reach the clipboard preview. Do not return paths, log lines or exception text.
internal static class PerformanceSummary
{
    const int MaxRuns = 4096, MaxLogs = 16, TailBytes = 128 * 1024, MaxLine = 4096;
    internal sealed class NoData : Exception
    {
        internal NoData(string reason) : base(reason) { }
    }

    static bool PlainDirectory(string path) => Directory.Exists(path) &&
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;

    internal static string Latest(DateTime since) =>
        Latest(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), since);

    internal static string Latest(string local, DateTime since)
    {
        // JoinRoom creates exactly probe/<guid>/mod/logs/TABMP_replay_woven_seatN.log.
        // Never use the game picker, a ticket path or a log-provided directory.
        if (string.IsNullOrEmpty(local) || !Path.IsPathRooted(local) || local.StartsWith(@"\\", StringComparison.Ordinal))
            throw new NoData("未找到本机应用数据目录。");
        var drive = new DriveInfo(Path.GetPathRoot(local));
        if (drive.DriveType != DriveType.Fixed && drive.DriveType != DriveType.Ram)
            throw new NoData("仅支持读取本机磁盘上的云端房间日志。");
        string tabmp = Path.Combine(local, "TABMP");
        string probe = Path.Combine(tabmp, "probe");
        var candidates = new List<FileInfo>();
        if (PlainDirectory(local) && PlainDirectory(tabmp) && PlainDirectory(probe))
        {
            int inspected = 0;
            foreach (string run in Directory.EnumerateDirectories(probe))
            {
                if (++inspected > MaxRuns)
                    throw new NoData("本机对局目录过多。请先归档较早的对局记录。");
                if (!Guid.TryParseExact(Path.GetFileName(run), "N", out _) || !PlainDirectory(run)) continue;
                string mod = Path.Combine(run, "mod"), logs = Path.Combine(mod, "logs");
                if (!PlainDirectory(mod) || !PlainDirectory(logs)) continue;
                foreach (var file in new DirectoryInfo(logs).EnumerateFiles("TABMP_replay_woven_seat?.log"))
                {
                    if (Regex.IsMatch(file.Name, @"\ATABMP_replay_woven_seat[1-6]\.log\z") &&
                        (file.Attributes & FileAttributes.ReparsePoint) == 0 && file.LastWriteTimeUtc >= since)
                        candidates.Add(file);
                }
            }
        }
        // At most 2 MiB per click, even if an old launcher left many logs.
        // A different generation's SEAT DISPLAY alone is never v4 evidence.
        foreach (var file in candidates.OrderByDescending(f => f.LastWriteTimeUtc).Take(MaxLogs))
        {
            string summary = Parse(Tail(file.FullName));
            if (summary != null) return summary;
        }
        throw new NoData(since == DateTime.MinValue
            ? "未在最近的对局中找到云端房间性能记录。请进入游戏运行几秒后重试。"
            : "本次游戏还没有性能记录。请等画面开始更新后再试。");
    }

    static string Tail(string file)
    {
        using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long end = input.Length;
        int size = (int)Math.Min(end, TailBytes);
        byte[] data = new byte[size];
        input.Position = end - size;
        int count = 0;
        while (count < size)
        {
            int n = input.Read(data, count, size - count);
            if (n == 0) break;
            count += n;
        }
        string text = Encoding.UTF8.GetString(data, 0, count);
        // Ignore partial records both at the tail boundary and during a live write.
        int first = end > size ? text.IndexOf('\n') + 1 : 0;
        int last = text.LastIndexOf('\n');
        return last < first ? "" : text.Substring(first, last - first).TrimStart('\uFEFF');
    }

    static readonly Regex Line = new Regex(
        @"\A[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{3} \[INF\] \[T[0-9]{1,10}\] ");
    static readonly Regex Render = new Regex(
        @"\ANATIVE RENDER players=([1-6]) through=[0-9]{1,12} frames=[0-9]{1,12} " +
        @"(?:focusedFrames=[0-9]{1,12} unfocusedFrames=[0-9]{1,12} focusLosses=[0-9]{1,12} )?" +
        @"intervals=([0-9]{1,12}) (?:elapsedMs=[0-9]{1,12}[.,][0-9] )?focusedMs=([0-9]{1,12}[.,][0-9]) " +
        @"fps=([0-9]{1,4}[.,][0-9]{1,2}) p95FrameMs=([0-9]{1,8}[.,][0-9]) p99FrameMs=([0-9]{1,8}[.,][0-9]) " +
        @"over50ms=([0-9]{1,12}) maxFrameMs=([0-9]{1,8}[.,][0-9])\z");
    static readonly Regex Display = new Regex(
        @"\ASEAT DISPLAY fps=([0-9]{1,4}[.,][0-9]) tps=([0-9]{1,4}[.,][0-9]) smoothFrames=[0-9]{1,12} " +
        @"maxQueue=[0-9]{1,6} maxFrameMs=[0-9]{1,8}[.,][0-9] over50ms=[0-9]{1,8} " +
        @"maxReceiveGapMs=[0-9]{1,8}[.,][0-9] rttMs=(-1[.,]0|[0-9]{1,7}[.,][0-9])(?: |\z)");
    static readonly Regex Window = new Regex(@" nativeActive=[01] nativeWindowMs=([0-9]{1,8}\.[0-9])(?: |\z)");
    static readonly Regex NetworkPeak = new Regex(
        @" sessionRttPeak=([0-9]{1,7}[.,][0-9])/([0-9]{1,8}[.,][0-9])/([0-9]{1,6})(?: |\z)");
    static readonly Regex Repair = new Regex(
        @"\AEDGE REPAIR (?:ended=[a-zA-Z]{1,48} )?notices=[0-9]{1,12} recoveredBytes=([0-9]{1,16})\z");
    static readonly Regex Orders = new Regex(@" orderReplyMs=(?<count>[1-9][0-9]?|1[01][0-9]|12[0-8])/" +
        Fields(@"[0-9]{1,8}\.[0-9]", "average", "p95", "peak", "local") + @"(?: |\z)");
    static readonly Regex Mirror = new Regex(
        @"\ANATIVE MIRROR ticks=([0-9]{1,12}) rows=([0-9]{1,7}) hash=[A-F0-9]{16} " +
        @"colony=[A-F0-9]{16} grid=[A-F0-9]{16} updates=[0-9]{1,16} created=[0-9]{1,12} " +
        @"removed=[0-9]{1,12} poses=[0-9]{1,16} bytes=[0-9]{1,18} maxBytes=[0-9]{1,8} " +
        @"workMs=([0-9]{1,12}[.,][0-9])(?: |\z)");
    static readonly Regex Decode = new Regex(
        @" prefetched=([0-9]{1,12}) inline=([0-9]{1,12}) decodeMs=([0-9]{1,12}[.,][0-9])\z");
    static readonly Regex Spawn = new Regex(
        @"\ANATIVE SPAWN count=([1-9][0-9]{0,8}) totalMs=[0-9]{1,10}[.,][0-9]{2} peakMs=([0-9]{1,8}[.,][0-9]{2}) " +
        @"tick=[0-9]{1,12} model=\S{1,256} createMs=([0-9]{1,8}[.,][0-9]{2}) " +
        @"attachMs=([0-9]{1,8}[.,][0-9]{2}) bindMs=([0-9]{1,8}[.,][0-9]{2})\z");

    // SeatFrameStats.NativeWindow repeats the complete lowest-FPS sample
    // in each display record. Never splice timings from different windows.
    const string Millis = @"[0-9]{1,8}\.[0-9]{2}", Count = @"[0-9]{1,7}";
    static string Fields(string pattern, params string[] names) =>
        string.Join("/", names.Select(name => "(?<" + name + ">" + pattern + ")"));
    static readonly Regex Foreground = new Regex(
        @" fgLow=" + Fields(@"[0-9]{1,4}\.[0-9]", "fps", "tps") +
        @"/(?<rtt>-1\.0|[0-9]{1,7}\.[0-9])/(?<cap>[0-9]{1,4})/(?<smooth>[01])" +
        @"(?: fgWindow=(?<span>[0-9]{1,8}\.[0-9])/(?<samples>[1-9][0-9]{0,6})/(?<median>[0-9]{1,8}\.[0-9]))?" +
        @" fgFrame=" + Fields(@"[0-9]{1,8}\.[0-9]", "p95", "p99", "peak") + "/" + Fields(Count, "longFrames") +
        @" fgWork=" + Fields(Millis, "driver", "orders", "check", "read", "present", "hud") +
        @" fgRead=" + Fields(Millis, "poses", "models", "world") +
        @" fgView=" + Fields(Millis, "draw", "before", "scene", "between", "input", "overlay", "limit", "wait", "camera") +
        @" fgLoad=" + Fields(Count, "commands", "steps", "queue", "changed", "moving") + @"(?: |\z)");

    static double Number(Match m, int group) =>
        double.Parse(m.Groups[group].Value.Replace(',', '.'), CultureInfo.InvariantCulture);

    static string Parse(string tail)
    {
        bool native = false, lostFocus = false;
        Match render = null, display = null, window = null, mirror = null, previous = null, slow = null, orders = null;
        Match decode = null, priorDecode = null, spawn = null, network = null, repair = null;
        using var reader = new StringReader(tail);
        string line;
        while ((line = reader.ReadLine()) != null)
        {
            if (line.Length > MaxLine) continue;
            Match prefix = Line.Match(line);
            if (!prefix.Success) continue;
            string message = line.Substring(prefix.Length);
            if (message.StartsWith("EDGE REPAIR ", StringComparison.Ordinal))
            {
                Match m = Repair.Match(message);
                if (m.Success) repair = m;
            }
            else if (message.StartsWith("NATIVE RENDER ", StringComparison.Ordinal))
            {
                native = true;
                Match m = Render.Match(message);
                if (m.Success) render = m;
            }
            else if (message.StartsWith("NATIVE MIRROR ", StringComparison.Ordinal))
            {
                native = true;
                Match m = Mirror.Match(message);
                if (m.Success)
                {
                    previous = mirror;
                    mirror = m;
                    priorDecode = decode;
                    decode = Decode.Match(message);
                }
            }
            else if (message.StartsWith("NATIVE SPAWN count=", StringComparison.Ordinal))
            {
                Match m = Spawn.Match(message);
                if (m.Success) spawn = m;
            }
            else if (message.StartsWith("SEAT DISPLAY ", StringComparison.Ordinal))
            {
                Match m = Display.Match(message);
                if (m.Success)
                {
                    display = m;
                    window = Window.Match(message);
                    network = NetworkPeak.Match(message);
                    orders = Orders.Match(message);
                    Match low = Foreground.Match(message);
                    if (low.Success) slow = low;
                    // Only the longest frame carries a focus observation.
                    lostFocus = message.Contains(" focus=off ");
                }
            }
            else if (message.StartsWith("NATIVE READY ", StringComparison.Ordinal) ||
                     message.StartsWith("NATIVE RETURN ", StringComparison.Ordinal)) native = true;
        }
        if (!native) return null;
        if (render == null && display == null && mirror == null)
            throw new NoData("本局尚无可用的性能采样。请将游戏切到前台并继续运行几秒后再试。");
        var result = new StringBuilder("TABMP v4.4.10 云端房间");
        if (render != null) result.Append(Format($" · {Number(render, 1):0} 人"));
        result.AppendLine();
        if (render != null && Number(render, 2) > 0 && Number(render, 3) > 0)
        {
            result.AppendLine(Format($"本次聚焦累计 {Number(render, 3) / 1000:F1} 秒，{Number(render, 2):0} 个帧间隔，平均 {Number(render, 4):F1} FPS"));
            result.AppendLine(Format($"帧间隔 P95 {Number(render, 5):F1} ms，P99 {Number(render, 6):F1} ms"));
            result.AppendLine(Format($"最长 {Number(render, 8):F1} ms，超过 50 ms 共 {Number(render, 7):0} 次"));
        }
        else result.AppendLine("暂缺有效聚焦帧间隔，尚不能计算平均帧率和分位数。");
        result.AppendLine("聚焦统计排除了失焦、暂停、保存、投票和重连时段。");
        if (repair != null)
            result.AppendLine(Format($"最近一次分发连接通过补传提前收到 {Number(repair, 1) / 1024:F1} KiB 数据。"));
        if (orders?.Success == true)
        {
            string Value(string name) => orders.Groups[name].Value;
            result.AppendLine($"本机指令入队到应用云端回执（最近 {Value("count")} 条，含拒绝）");
            result.AppendLine($"平均 {Value("average")} ms，P95 {Value("p95")} ms，最长 {Value("peak")} ms，其中收包后本机平均耗时 {Value("local")} ms");
        }
        if (slow != null) DescribeForeground(result, slow);
        if (network?.Success == true)
        {
            result.AppendLine(Format($"本次主机 RTT 峰值 {Number(network, 1):F1} ms"));
            result.AppendLine(Format($"同一采样时段最大收包间隔 {Number(network, 2):F1} ms，最大消息积压 {Number(network, 3):0} 帧"));
        }
        if (display != null)
        {
            double tps = Number(display, 2), rtt = Number(display, 3);
            string duration = window.Success ? Format($" {Number(window, 1) / 1000:F2} 秒") : "";
            result.AppendLine($"最近采样{duration}（可含失焦或暂停）");
            result.AppendLine(Format($"画面 {Number(display, 1):F1} FPS，本机更新 {tps:F1} TPS，") +
                (rtt < 0 ? "主机 RTT 测量中" : Format($"最新主机 RTT {rtt:F1} ms")));
            if (lostFocus) result.AppendLine("该窗口的最长帧检测到失焦。");
            if (tps == 0) result.AppendLine("该窗口未推进，可能在暂停、投票或等待更新。");
        }
        else result.AppendLine("暂无最近窗口的 FPS、TPS 和主机 RTT。");
        if (mirror != null)
        {
            result.Append(Format($"最近镜像采样 {Number(mirror, 2):0} 行"));
            // A returning process starts at an arbitrary authority tick.
            // Only differences between two samples give its per-update cost.
            if (previous != null && Number(mirror, 1) > Number(previous, 1) && Number(mirror, 3) >= Number(previous, 3))
            {
                double ticks = Number(mirror, 1) - Number(previous, 1);
                double cost = (Number(mirror, 3) - Number(previous, 3)) / ticks;
                result.Append(Format($"，两次采样间 {ticks:0} 次更新平均耗时 {cost:F2} ms"));
                if (priorDecode?.Success == true && decode.Success)
                {
                    double background = Number(decode, 1) - Number(priorDecode, 1);
                    double inline = Number(decode, 2) - Number(priorDecode, 2);
                    double elapsed = Number(decode, 3) - Number(priorDecode, 3);
                    if (background > 0 && inline >= 0 && background + inline == ticks && elapsed >= 0)
                    {
                        result.AppendLine();
                        result.Append(Format($"后台预解码 {background:0} 次，平均 {elapsed / background:F2} ms，主线程追帧解码 {inline:0} 次"));
                    }
                }
            }
        }
        if (spawn != null)
        {
            result.AppendLine();
            result.AppendLine(Format($"最近一批新增 {Number(spawn, 1):0} 个实体，最慢一次 {Number(spawn, 2):F2} ms"));
            result.Append(Format($"其中创建 {Number(spawn, 3):F2} ms，挂载 {Number(spawn, 4):F2} ms，绑定 {Number(spawn, 5):F2} ms"));
        }
        return result.ToString().TrimEnd();
    }

    static void DescribeForeground(StringBuilder result, Match m)
    {
        // All values have fixed numeric formats. No free text from a log
        // (including player names or the surrounding message) goes here.
        string V(string name) => m.Groups[name].Value;
        string latency = V("rtt") == "-1.0" ? "测量中" : V("rtt") + " ms";
        string cap = V("cap") == "0" ? "不限帧" : "上限 " + V("cap") + " FPS";
        string smooth = V("smooth") == "1" ? "开" : "关";
        // The active window requires positive FPS and TPS. Either may round
        // to zero after a single very long frame. Older logs omit the span.
        string Rate(string name) => V(name) == "0.0" ? "<0.1" : V(name);
        result.AppendLine($"本局前台帧率最低的时段（{cap}，插值{smooth}）");
        if (m.Groups["span"].Success)
        {
            double seconds = double.Parse(V("span"), CultureInfo.InvariantCulture) / 1000;
            result.AppendLine(Format($"持续 {seconds:F2} 秒，{V("samples")} 个帧间隔，中位数 {V("median")} ms"));
        }
        result.AppendLine($"{Rate("fps")} FPS，{Rate("tps")} TPS，主机 RTT {latency}，指令 {V("commands")} 条");
        result.AppendLine($"帧间隔 P95 {V("p95")} ms，P99 {V("p99")} ms，最长 {V("peak")} ms，超过 50 ms 共 {V("longFrames")} 次");
        result.AppendLine($"每帧平均耗时（ms）  客户端更新 {V("driver")}，绘制 {V("draw")}，绘制前 {V("before")}，场景 {V("scene")}，镜头 {V("camera")}");
        result.AppendLine($"更新中  指令 {V("orders")}，核对位置 {V("check")}，应用状态 {V("read")}，插值和特效 {V("present")}，队友标记 {V("hud")}");
        result.AppendLine($"应用状态中  位置解码 {V("poses")}，实体 {V("models")}，地图等 {V("world")}");
        result.AppendLine($"帧间空档 {V("between")}，输入 {V("input")}，状态栏 {V("overlay")}，限帧 {V("limit")}，逻辑等待 {V("wait")}");
        result.AppendLine($"峰值  消息积压 {V("queue")} 帧，单帧更新 {V("steps")} 次，实体变更 {V("changed")} 条，插值实体 {V("moving")} 个");
    }

    static string Format(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
