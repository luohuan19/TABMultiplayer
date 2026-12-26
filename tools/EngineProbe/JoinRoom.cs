// Standalone net48 WinExe. Do not load the game or the Mod into the GUI process.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using TABMP.MP;

internal static class JoinRoom
{
    const string Launcher = "They Are Billions Unofficial Multiplayer Mod.exe";
    const string Mod = "TABMP.Multiplayer.dll";
    const int MiB = 1024 * 1024;
    static readonly int[] FpsOptions = { 0, 60, 90, 120 };
    static readonly string[] Files = { "header.txt", "session.zxsav", "session.zxcheck", "start.bin", "grid.bin" };
    static readonly string Source = AppDomain.CurrentDomain.BaseDirectory;

    sealed class Seat
    {
        public int Slot, Players, Ticks, Port;
        public Guid Token;
        public byte[] Ticket;
        public byte[] PublicTicket;
        public PublicRoom Gateway;
    }

    sealed class Request
    {
        public string Game, Zip, Ssh, Port, Room;
        public Guid Client;
        public string Password = Environment.GetEnvironmentVariable("TABMP_CLOUD_PASSWORD");
        public IPAddress Address = IPAddress.Loopback;
        public Seat Preview;
        public bool Public;
        public bool Tunnel => !Public && Ssh != null && IPAddress.IsLoopback(Address);
        public int Slot = 1;
        public int? Fps;
        public bool Headless, TestOrders, Compact, Classic, Performance, CheckOnly;

        public void Validate()
        {
            if (Performance && (Headless || Classic || CheckOnly || Compact))
                throw new ArgumentException("--performance 不能与 --headless、--classic、--check-only 或 --compact 同时使用。");
            if (Public && (!string.IsNullOrEmpty(Port) || !Address.Equals(IPAddress.Loopback)))
                throw new ArgumentException("公网地址和端口由席位包指定。");
            if (Public && Preview != null && Preview.Gateway == null)
                throw new ArgumentException("席位包未启用公网入口，请向房主获取本局公网席位包。");
            if (Headless && Classic) throw new ArgumentException("--classic 仅适用于桌面模式，不能与 --headless 同时使用。");
            if (Headless && Fps.HasValue) throw new ArgumentException("--fps 仅适用于桌面模式，不能与 --headless 同时使用。");
            if (Room != null)
            {
                if (!Public || Ssh != null || !string.IsNullOrEmpty(Zip) || Client == Guid.Empty)
                    throw new ArgumentException("房间号加入使用公网加密连接，自动分配席位。");
                RoomInvite.Validate(Room, Password);
            }
            else if (Ssh != null)
            {
                RoomTunnel.Alias(Ssh);
                if (Tunnel && !string.IsNullOrEmpty(Port)) throw new ArgumentException("自动 SSH 模式会自行分配端口。");
            }
            else if (string.IsNullOrEmpty(Zip)) throw new ArgumentException("请选择房主提供的席位 ZIP。");
            if (!string.IsNullOrEmpty(Port)) Integer(Port, 1, 65535, "连接端口");
        }
    }

    static string Number(int n) { return n.ToString(CultureInfo.InvariantCulture); }

    static string Duration(int ticks) => ticks == 0 ? "不限时" : "最多 " + Number(ticks) + " 帧";

    static int FrameLimit(string text)
    {
        foreach (int value in FpsOptions)
            if (text == Number(value)) return value;
        throw new ArgumentException("--fps 只能设置为 0（不限）、60、90 或 120。");
    }

    static int Integer(string text, int min, int max, string label)
    {
        int n;
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out n) ||
            n < min || n > max || Number(n) != text)
            throw new InvalidDataException(label + "须为 " + min + " 到 " + max + " 之间的整数。");
        return n;
    }

    static Seat Parse(byte[] bytes)
    {
        foreach (byte b in bytes)
            if (b != 10 && (b < 33 || b > 126)) throw new InvalidDataException("席位文件含有非法字符。");
        string[] v = Encoding.ASCII.GetString(bytes).Split('\n');
        Guid token;
        if (v.Length != 7 || v[0] != "TABMP-SEAT-1" || v[6] != "" ||
            !Guid.TryParseExact(v[5], "D", out token) || token == Guid.Empty)
            throw new InvalidDataException("无法识别席位文件，请重新获取席位包。");
        int players = Integer(v[2], 1, 6, "玩家数");
        return new Seat {
            Token = token, Ticket = bytes,
            Slot = Integer(v[1], 1, players, "席位号"), Players = players,
            Ticks = v[3] == "0" ? 0 : Integer(v[3], 240, 100000, "模拟帧数"),
            Port = Integer(v[4], 1, 65535, "服务端端口")
        };
    }

    // Verify the actual expansion as well as the central directory. Never extract to an archive-supplied path.
    static void Copy(ZipArchiveEntry entry, Stream output)
    {
        using (var input = entry.Open())
        {
            byte[] buffer = new byte[65536];
            long remaining = entry.Length;
            int count;
            while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (count > remaining) throw new InvalidDataException("席位包文件超出声明大小。");
                output.Write(buffer, 0, count);
                remaining -= count;
            }
            if (remaining != 0) throw new InvalidDataException("席位包文件不完整。");
        }
    }

    static Seat ReadSeat(ZipArchive archive)
    {
        var missing = new HashSet<string>(Files, StringComparer.Ordinal) { "seat.txt" };
        var gateway = archive.GetEntry("public.txt");
        if (gateway != null) missing.Add("public.txt");
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            int max = entry.FullName == "public.txt" ? PublicRoom.MaxBytes : entry.FullName == "seat.txt" ? 128 :
                entry.FullName == "header.txt" ? MiB : 128 * MiB;
            if (!missing.Remove(entry.FullName) || entry.Length <= 0 || entry.Length > max ||
                (total += entry.Length) > 256L * MiB)
                throw new InvalidDataException("席位包包含重复、多余或大小异常的文件。");
        }
        if (missing.Count != 0) throw new InvalidDataException("席位包缺少文件，请使用完整的 ZIP。");
        using (var ticket = new MemoryStream())
        {
            Copy(archive.GetEntry("seat.txt"), ticket);
            var seat = Parse(ticket.ToArray());
            if (gateway != null)
            {
                using (var data = new MemoryStream())
                {
                    Copy(gateway, data);
                    seat.PublicTicket = data.ToArray();
                    seat.Gateway = PublicRoom.Parse(seat.PublicTicket);
                }
            }
            return seat;
        }
    }

    internal static void CheckInvitedSeat(string path, int slot, int total, int ticks)
    {
        using var input = File.OpenRead(path);
        using var archive = OpenArchive(input);
        var seat = ReadSeat(archive);
        if (slot < 2 || seat.Slot != slot || seat.Players != total || seat.Ticks != ticks || seat.Gateway == null)
            throw new InvalidDataException("席位与本次开房设置不符，请确认房间仍在运行。");
    }

    static ZipArchive OpenArchive(Stream input)
    {
        if (input.Length > 257L * MiB) throw new InvalidDataException("席位包过大。");
        return new ZipArchive(input, ZipArchiveMode.Read);
    }

    static void Extract(ZipArchive archive, Seat seat, string destination)
    {
        foreach (string name in Files)
            using (var output = new FileStream(Path.Combine(destination, name), FileMode.CreateNew))
                Copy(archive.GetEntry(name), output);
        foreach (string name in new[] { "hashes.bin", "commands.bin" })
            new FileStream(Path.Combine(destination, name), FileMode.CreateNew).Dispose();
        using (var output = new FileStream(Path.Combine(destination, "seat.txt"), FileMode.CreateNew))
            output.Write(seat.Ticket, 0, seat.Ticket.Length);
    }

    static IPAddress NetBird(string text)
    {
        IPAddress address;
        if (!IPAddress.TryParse(text, out address) || address.ToString() != text ||
            IPAddress.IsLoopback(address) || !RoomProbe.Allowed(address))
            throw new ArgumentException("请输入服务器的 NetBird IPv4 地址，范围为 100.64.0.0 到 100.127.255.255。");
        return address;
    }

    static int LocalPort(string port, Seat seat)
    {
        return string.IsNullOrEmpty(port) ? seat.Port : Integer(port, 1, 65535, "连接端口");
    }

    static string GameFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("请选择游戏安装目录。");
        string game = Path.GetFullPath(path);
        string exe = Path.Combine(game, "TheyAreBillions.exe");
        if (!File.Exists(exe)) throw new FileNotFoundException("游戏目录中没有 TheyAreBillions.exe。");
        // Same supported GOG build as TABMP.ModInfo. Avoid launching an unattended error dialog.
        using (var md5 = MD5.Create())
        using (var input = File.OpenRead(exe))
            if (BitConverter.ToString(md5.ComputeHash(input)).Replace("-", "") != "9DE0E110979177FB693F9A99D4EFF8BD")
                throw new InvalidDataException("云端房间只支持 64 位 GOG 1.1.4 版游戏。");
        return game.TrimEnd('\\', '/') + "\\.";
    }

    // .NET Framework rejects loading the same assembly from a second byte
    // array in the reflection-only context. Keep only the first inspection,
    // and never use its MVID to preflight a different image on a retry.
    static readonly object InspectionLock = new object();
    static byte[] inspectedImage;
    static Guid inspectedModule;

    static Guid ModVersion(byte[] image)
    {
        lock (InspectionLock)
        {
            if (inspectedImage == null)
            {
                var assembly = Assembly.ReflectionOnlyLoad(image);
                inspectedImage = image;
                if (assembly.GetType("TABMP.MP.SeatTicket") != null)
                    inspectedModule = assembly.ManifestModule.ModuleVersionId;
            }
            else if (!inspectedImage.SequenceEqual(image))
                throw new InvalidDataException("云端联机组件已更换，请关闭并重新打开加入程序。");
            if (inspectedModule == Guid.Empty)
                throw new InvalidDataException("未找到匹配的云端联机组件，请重新解压完整安装包。");
            return inspectedModule;
        }
    }

    static int Run(Request request, Action<string> progress, Action<string> report)
    {
        request.Validate();
        progress(request.CheckOnly ? "正在检查云端联机组件…" : "正在检查游戏和云端联机组件…");
        string game = request.CheckOnly ? null : GameFolder(request.Game);
        // Check the exact module that the game will load. Never load its dependencies into the GUI.
        byte[] modBytes = File.ReadAllBytes(Path.Combine(Source, Mod));
        Guid module = ModVersion(modBytes);
        using var invite = request.Room == null ? null : new RoomInvite(request.Room, request.Password, request.Client);
        if (invite != null && request.CheckOnly)
        {
            progress("正在核对房间号、密码和空闲席位…");
            invite.Check();
            progress("房间号和密码检查通过，本次检查未占用席位。加入时将自动核对游戏版本。");
            return 0;
        }
        string zip = request.Zip;
        bool download = invite == null && string.IsNullOrEmpty(zip);
        if (download) progress("正在通过 SSH 获取本次房间的席位 " + request.Slot + "…");
        // Preview is informational only. Hold the same read-only handle from validation
        // through preflight and extraction, with no writable sharing or second open.
        using (var fetched = download ? SeatDownload.Fetch(request.Ssh, request.Slot, out zip) : null)
        using (var input = invite != null ? invite.Claim(progress) : File.OpenRead(zip))
        using (var archive = OpenArchive(input))
        {
            var seat = ReadSeat(archive);
            invite?.Verify(seat.Slot, seat.Gateway);
            if (request.Preview != null && (!seat.Ticket.SequenceEqual(request.Preview.Ticket) ||
                !(seat.PublicTicket ?? Array.Empty<byte>()).SequenceEqual(request.Preview.PublicTicket ?? Array.Empty<byte>())))
                throw new InvalidDataException("席位包在选择后已更改。请重新选择并确认席位信息。");
            if (request.Public)
            {
                if (seat.Gateway == null)
                    throw new InvalidDataException("此房间未启用公网入口，请检查开房模式和本局席位包。");
                request.Address = seat.Gateway.Address;
            }
            if (download && seat.Slot != request.Slot)
                throw new InvalidDataException("下载的席位与所选号码不符，请联系房主。");
            // Only a per-seat credential enters the private game process.
            // Never copy the room password into game arguments or a seat ZIP.
            if (!string.IsNullOrEmpty(request.Password))
            {
                seat.Token = RoomPassword.Bind(seat.Token, request.Password);
                var lines = Encoding.ASCII.GetString(seat.Ticket).Split('\n');
                lines[5] = seat.Token.ToString("D");
                seat.Ticket = Encoding.ASCII.GetBytes(string.Join("\n", lines));
            }
            if (request.Tunnel) progress("正在建立 SSH 隧道…");
            using (var tunnel = request.Tunnel ? RoomTunnel.Start(request.Ssh, seat.Port) : null)
            {
                int port = request.Public ? seat.Gateway.Port : tunnel == null ? LocalPort(request.Port, seat) : tunnel.Port;
                progress("正在核对房间、席位 " + seat.Slot + " 和游戏版本…");
                try
                {
                    RoomProbe.Check(request.Address, port, seat.Token, seat.Slot, seat.Players, seat.Ticks, module,
                        request.Public ? 12000 : 6000, request.Public ? seat.Gateway : null);
                }
                catch (Exception error)
                {
                    string reason = tunnel?.Failure();
                    if (reason != null) throw new IOException(reason, error);
                    throw;
                }
                if (request.CheckOnly)
                {
                    progress("连接检查通过，席位 " + seat.Slot + " 可用。本次检查未占用席位。");
                    return 0;
                }
                progress("预检通过，正在载入席位 " + seat.Slot + " / " + seat.Players + "。请等待游戏窗口。");
                int result = Launch(request, game, archive, seat, modBytes, port, progress, report);
                if (result == 0) invite?.Complete();
                return result;
            }
        }
    }

    static string DesktopArguments(Request request)
    {
        if (request.Headless) return " --window 800x600";
        string window = Environment.GetEnvironmentVariable("TABMP_CLOUD_WINDOW");
        string monitor = Environment.GetEnvironmentVariable("TABMP_CLOUD_MONITOR");
        // Same launcher marker as CloudHost. Only --threads leaves the replay's
        // update order alone. Standalone seats keep automatic selection.
        string threads = Environment.GetEnvironmentVariable("TABMP_CLOUD_MODE") is "new" or "load"
            ? Environment.GetEnvironmentVariable("TABMP_CLOUD_THREADS") : null;
        if (request.Compact) window = "800x600";
        else if (request.Performance) window = "1280x720";
        else if (window != "game" && window != "1600x900" && window != "1920x1080") window = "1280x720";
        return (window == "game" ? "" : " --window " + window)
            + (monitor != null && monitor.Length == 1 && monitor[0] >= '0' && monitor[0] <= '8'
                ? " --monitor " + monitor : "")
            + (threads is "2" or "3" or "4" or "6" or "8" ? " --threads " + threads : "");
    }

    static int Launch(Request request, string game, ZipArchive archive, Seat seat, byte[] modBytes, int port,
                      Action<string> progress, Action<string> report)
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(local)) throw new IOException("找不到本地应用数据目录。");
        string root = Path.Combine(local, "TABMP", "probe", Guid.NewGuid().ToString("N"));
        if (Directory.Exists(root)) throw new IOException("无法创建独立的运行目录。");
        string mod = Directory.CreateDirectory(Path.Combine(root, "mod")).FullName;
        string start = Directory.CreateDirectory(Path.Combine(root, "start")).FullName;
        try
        {
            // The launcher reads configuration from its own folder, regardless of WorkingDirectory.
            foreach (var name in new[] { Launcher, "0Harmony.dll", "Mono.Cecil.dll" })
                File.Copy(Path.Combine(Source, name), Path.Combine(mod, name), false);
            using (var output = new FileStream(Path.Combine(mod, Mod), FileMode.CreateNew))
                output.Write(modBytes, 0, modBytes.Length);
            Extract(archive, seat, start);
            if (request.Public)
                using (var output = new FileStream(Path.Combine(start, "public.txt"), FileMode.CreateNew))
                    output.Write(seat.PublicTicket, 0, seat.PublicTicket.Length);
            var info = new ProcessStartInfo {
                FileName = Path.Combine(mod, Launcher), WorkingDirectory = mod, UseShellExecute = false,
                Arguments = "--auto --unattended --woven --game-dir \"" + game + "\"" +
                    DesktopArguments(request) + " --instance seat" + Number(seat.Slot) +
                    " --bot-seed " + Number(450 + seat.Slot) + " --replay \"" + start +
                    "\" --max-ticks " + Number(seat.Ticks) + " --ticks-per-frame 1 --no-draw-trace"
            };
            RoomTunnel.CleanEnvironment(info);
            info.EnvironmentVariables["TABMP_ENGINE_PROBE"] = request.Headless ? "headless-seat" : "desktop-authority";
            info.EnvironmentVariables["TABMP_SEAT_ADDRESS"] = request.Address.ToString();
            info.EnvironmentVariables["TABMP_SEAT_PORT"] = Number(port);
            if (request.Public) info.EnvironmentVariables["TABMP_SEAT_PUBLIC"] = "1";
            if (!request.Headless) info.EnvironmentVariables["TABMP_SEAT_FPS"] = Number(request.Fps ?? 0);
            if (request.Classic) info.EnvironmentVariables["TABMP_SEAT_CLASSIC"] = "1";
            if (request.Performance) info.EnvironmentVariables["TABMP_SEAT_PERFORMANCE"] = "1";
            if (request.TestOrders) info.EnvironmentVariables["TABMP_SEAT_ORDERS"] = "1";
            using (var child = Process.Start(info))
            {
                progress("游戏已启动，席位 " + seat.Slot + "，" + Duration(seat.Ticks) + "。请保持此窗口打开。");
                child.WaitForExit();
                string result = Path.Combine(start, "verified.txt");
                // The engine only writes verified.txt after the server's
                // last frame. A host can finish a timed room early.
                if (child.ExitCode == 0 && File.Exists(result) && new FileInfo(result).Length <= 19 &&
                    long.TryParse(File.ReadAllText(result), NumberStyles.None, CultureInfo.InvariantCulture, out long actual) &&
                    actual > 0 && (seat.Ticks == 0 || actual <= seat.Ticks))
                {
                    progress("本机已通过全部 " + actual + " 帧校验。" + DisplayReport(mod));
                    return 0;
                }
                int code = child.ExitCode == 0 ? 3 : child.ExitCode;
                progress(Failure(mod, code));
                return code;
            }
        }
        finally
        {
            report(root);
            try { File.Delete(Path.Combine(start, "seat.txt")); }
            finally { if (request.Public) File.Delete(Path.Combine(start, "public.txt")); }
        }
    }

    // Only display the counters. Never copy arbitrary game log lines into the UI.
    static string DisplayReport(string mod)
    {
        try
        {
            var latencies = new List<double>();
            foreach (string path in Directory.EnumerateFiles(Path.Combine(mod, "logs"), "TABMP_replay*.log"))
            {
                latencies.Clear();
                foreach (string line in File.ReadLines(path))
                {
                    if (line.Contains("SEAT DISPLAY"))
                    {
                        var rtt = Regex.Match(line, @"\brttMs=([0-9]{1,7}[.,][0-9]) ");
                        if (rtt.Success)
                            latencies.Add(double.Parse(rtt.Groups[1].Value.Replace(',', '.'), CultureInfo.InvariantCulture));
                    }
                    if (!line.Contains("SEAT SUMMARY")) continue;
                    var match = Regex.Match(line, @"SEAT SUMMARY frames=[0-9]+ maxFrameMs=([0-9]+\.[0-9]+) over50ms=([0-9]+) over100ms=([0-9]+) over250ms=([0-9]+) ");
                    if (match.Success)
                    {
                        string report = $"画面更新最长间隔 {match.Groups[1].Value} 毫秒，超过 50 毫秒 {match.Groups[2].Value} 次，其中超过 100 毫秒 {match.Groups[3].Value} 次。";
                        if (double.TryParse(match.Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var gap) && gap > 50)
                            report += LongFrame(line, gap);
                        if (latencies.Count >= 5)
                        {
                            latencies.Sort();
                            int middle = latencies.Count / 2;
                            double median = (latencies[middle] + latencies[(latencies.Count - 1) / 2]) / 2;
                            double high = latencies[(int)Math.Ceiling(latencies.Count * 0.95) - 1];
                            report += $" 主机延迟采样中位数 {median:F0} ms，P95 为 {high:F0} ms。";
                        }
                        return report;
                    }
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return "下方为诊断目录。";
    }

    // Only name a phase that accounted for a majority of the same longest
    // frame. The stage is observable, the underlying cause is not.
    static string LongFrame(string line, double gap)
    {
        string focus = line.Contains(" focus=off ") ? "最长间隔内游戏曾失去焦点。" : "";
        var names = new Dictionary<string, string> {
            ["driverMs"] = "逻辑驱动", ["overlayMs"] = "信息条", ["drawMs"] = "绘制",
            ["logicWaitMs"] = "等待逻辑", ["smoothMs"] = "插值", ["sceneMs"] = "场景更新",
            ["limitMs"] = "主动限帧", ["preDrawMs"] = "绘制前处理", ["finishMs"] = "画面收尾",
            ["betweenMs"] = "两次渲染调用之间", ["startMs"] = "画面准备", ["cameraMs"] = "场景准备",
            ["setupMs"] = "逻辑准备", ["inputMs"] = "输入处理"
        };
        foreach (Match m in Regex.Matches(line, @"\b([a-zA-Z]+Ms)=([0-9]{1,9}\.[0-9])\b"))
            if (names.TryGetValue(m.Groups[1].Value, out var name) &&
                double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) > gap / 2)
                return focus + $"最长间隔中「{name}」占 {m.Groups[2].Value} 毫秒。";
        return focus;
    }

    // Translate known causes only. Game logs can include local paths or account names.
    static string Failure(string mod, int code)
    {
        try
        {
            foreach (string path in Directory.EnumerateFiles(Path.Combine(mod, "logs"), "TABMP_replay*.log"))
            foreach (string line in File.ReadLines(path))
            {
                if (!line.Contains("SEAT stopped")) continue;
                var mismatch = Regex.Match(line, @"(?:Authority mismatch|Invalid seat verification) at tick ([0-9]+)");
                if (mismatch.Success) return "第 " + mismatch.Groups[1].Value + " 帧本机状态与服务器不一致。请保留诊断目录供排查。";
                if (line.Contains("queue full")) return "本机未能及时处理服务器帧或确认消息。请尝试小窗口并检查网络。";
                if (line.Contains("boundary") || line.Contains("Unexpected seat frame"))
                    return "本机模拟帧顺序异常，已停止运行。请保留诊断目录供排查。";
                if (line.Contains("timed out") || line.Contains("超时") || line.Contains("Timeout"))
                    return "连接超时。请确认房间仍在等待玩家，且网络连接正常。";
                if (line.Contains("InvalidDataException") || line.Contains("protocol"))
                    return "席位或房间数据不一致，请检查版本及席位包。";
                return "与房间的连接已中断。请联系房主确认当前进度和房间状态。";
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return "游戏提前退出，退出码 " + code + "。请查看下方诊断目录中的 mod\\logs。";
    }

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length == 0 || (args.Length == 2 && args[0] == "--game-dir" && args[1].Length > 0))
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new Window(args.Length == 0 ? "" : args[1]));
            return 0;
        }
        // Keep automated runs free of GUI initialisation, including under Wine without DISPLAY.
        try
        {
            const string usage = "JoinRoom.exe (--game-dir <GOG> | --check-only) (--room <12345678> | --seat <ZIP> [--ssh <alias> | --netbird <IP> | --public] | " +
                                 "--ssh <alias> [--slot <1..6>] [--netbird <IP> | --public]) [--port <1..65535>] " +
                                 "[[--performance | [--compact] [--classic]] [--fps <0|60|90|120>] | --headless [--test-orders]]";
            var options = new Dictionary<string, string>();
            for (int i = 0; i < args.Length; i++)
            {
                string key = args[i];
                if (options.ContainsKey(key)) throw new ArgumentException(usage);
                if (key == "--headless" || key == "--test-orders" || key == "--compact" || key == "--classic" ||
                    key == "--performance" || key == "--public" || key == "--check-only") options.Add(key, "");
                else if ((key == "--game-dir" || key == "--seat" || key == "--port" || key == "--ssh" ||
                          key == "--netbird" || key == "--room" || key == "--slot" || key == "--fps") && ++i < args.Length && args[i].Length > 0)
                    options.Add(key, args[i]);
                else throw new ArgumentException(usage);
            }
            bool ssh = options.ContainsKey("--ssh"), direct = options.ContainsKey("--netbird");
            bool overInternet = options.ContainsKey("--public");
            bool file = options.ContainsKey("--seat");
            bool check = options.ContainsKey("--check-only");
            bool invited = options.TryGetValue("--room", out var room);
            if (check == options.ContainsKey("--game-dir") || (!file && !ssh && !invited) ||
                (invited && (file || ssh || direct || overInternet || options.ContainsKey("--port") || options.ContainsKey("--slot"))) ||
                (check && options.Keys.Any(k => k == "--classic" || k == "--compact" || k == "--headless" || k == "--fps")) ||
                (overInternet && (direct || options.ContainsKey("--port") || (file && ssh))) ||
                (options.ContainsKey("--slot") && file) || (ssh && (direct ? file : options.ContainsKey("--port"))) ||
                (options.ContainsKey("--test-orders") && !options.ContainsKey("--headless")))
                throw new ArgumentException(usage);
            var request = new Request {
                Game = check ? null : options["--game-dir"], CheckOnly = check, Zip = file ? options["--seat"] : null,
                Ssh = ssh ? RoomTunnel.Alias(options["--ssh"]) : null,
                Public = overInternet || invited, Room = room, Client = Guid.NewGuid(),
                Address = direct ? NetBird(options["--netbird"]) : IPAddress.Loopback,
                Slot = options.ContainsKey("--slot") ? Integer(options["--slot"], 1, 6, "席位号") : 1,
                Fps = options.ContainsKey("--fps") ? FrameLimit(options["--fps"]) : (int?)null,
                Port = options.ContainsKey("--port") ? options["--port"] : "",
                Headless = options.ContainsKey("--headless"), TestOrders = options.ContainsKey("--test-orders"),
                Compact = options.ContainsKey("--compact"), Classic = options.ContainsKey("--classic"),
                Performance = options.ContainsKey("--performance")
            };
            return Run(request, Console.Error.WriteLine, path => Console.Error.WriteLine("TABMP run " + path));
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }

    sealed class Window : Form
    {
        // Keep the client ID stable if a reply is lost and the user retries.
        readonly Guid client = Guid.NewGuid();
        readonly TextBox game = new TextBox(), zip = new TextBox { ReadOnly = true };
        readonly TextBox room = new TextBox { MaxLength = 8 };
        readonly Button pasteInvite = new Button { Text = "粘贴邀请", AutoSize = true };
        readonly TextBox guestPassword = new TextBox { UseSystemPasswordChar = true, MaxLength = 256 };
        readonly Button chooseZip = new Button { Text = "选择 ZIP", AutoSize = true };
        readonly TextBox alias = new TextBox { Text = "mc", MaxLength = 63 };
        readonly TextBox password = new TextBox { UseSystemPasswordChar = true, MaxLength = 256,
            Text = Environment.GetEnvironmentVariable("TABMP_CLOUD_PASSWORD") ?? "" };
        readonly TextBox port = new TextBox { MaxLength = 5 }, address = new TextBox { MaxLength = 15 };
        readonly ComboBox route = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        readonly ComboBox fps = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        readonly NumericUpDown slot = new NumericUpDown { Minimum = 1, Maximum = 6, Value = 1, Width = 56 };
        readonly FlowLayoutPanel seats = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        readonly Button clear = new Button { AutoSize = true, Text = "清除已选 ZIP" };
        readonly CheckBox performance = new CheckBox { AutoSize = true, Text = "性能优先（1280×720，关闭单位插值）" };
        readonly CheckBox compact = new CheckBox { AutoSize = true, Text = "使用 800 × 600 小窗口" };
        readonly CheckBox classic = new CheckBox { AutoSize = true, Text = "兼容模式（使用旧版绘制和追帧方式）" };
        readonly TextBox command = new TextBox { ReadOnly = true, Dock = DockStyle.Fill };
        readonly TextBox results = new TextBox { ReadOnly = true, Dock = DockStyle.Fill, Visible = false };
        readonly Label hint = Paragraph(), status = Paragraph(), seatInfo = Paragraph();
        readonly Button join = new Button { Text = "加入房间", AutoSize = true, Padding = new Padding(14, 3, 14, 3) };
        readonly Button check = new Button { Text = "只检查连接", AutoSize = true, Padding = new Padding(8, 3, 8, 3) };
        readonly TableLayoutPanel fields = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 3, AutoSize = true };
        readonly Label aliasLabel, portLabel, addressLabel, roomLabel, guestPasswordLabel, passwordLabel, zipLabel;
        Seat preview;
        bool Automatic => route.SelectedIndex == 0;
        bool Manual => route.SelectedIndex == 1;
        bool ByRoom => route.SelectedIndex == 4;
        bool Public => route.SelectedIndex == 3 || ByRoom;

        static Label Paragraph()
        {
            return new Label { AutoSize = true, MaximumSize = new Size(635, 0), Anchor = AnchorStyles.Left };
        }

        internal Window(string gameDirectory)
        {
            game.Text = gameDirectory;
            Text = "TABMP 云端房间 v3.9.5";
            Font = new Font("Microsoft YaHei UI", 10);
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.Font;
            AutoScroll = true;
            ClientSize = new Size(696, 590);
            MinimumSize = new Size(535, 390);
            Padding = new Padding(16);
            Controls.Add(fields);
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            Wide(new Label { Text = "加入前请关闭其他游戏实例。只加入可信房主的房间。", AutoSize = true });
            Row("游戏目录", game, new Button { Text = "选择目录", AutoSize = true }, PickGame);
            route.Items.AddRange(new object[] { "自动 SSH 转发", "手动 SSH 隧道", "NetBird 直连", "公网直连（TLS 加密）" });
            if (RoomInvite.Configured) route.Items.Add("房间号加入（TLS 加密）");
            Row("连接方式", route);
            roomLabel = Row("房间号", room, pasteInvite, PasteInvitation);
            guestPasswordLabel = Row("房间密码", guestPassword);
            passwordLabel = Row("房间密码（可选）", password);
            aliasLabel = Row("SSH 别名", alias);
            addressLabel = Row("NetBird 地址", address);
            portLabel = Row("本机端口", port);
            zipLabel = Row("席位包", zip, chooseZip, PickSeat);
            seats.Controls.Add(new Label { Text = "自动获取席位", AutoSize = true, Anchor = AnchorStyles.Left });
            seats.Controls.Add(slot);
            seats.Controls.Add(clear);
            Wide(seats);
            Wide(hint);
            Wide(command);
            foreach (int value in FpsOptions)
                fps.Items.Add(value == 0 ? "不限（默认）" : Number(value) + " FPS");
            fps.SelectedIndex = 0;
            Row("画面帧率上限", fps);
            Wide(new Label { Text = "默认平滑显示单位移动，随模拟速度调整。游戏中按 Ctrl+Shift+J 切换。", AutoSize = true });
            Wide(performance);
            Wide(compact);
            Wide(classic);
            performance.CheckedChanged += delegate { compact.Enabled = classic.Enabled = !performance.Checked; };
            compact.CheckedChanged += delegate { performance.Enabled = !compact.Checked && !classic.Checked; };
            classic.CheckedChanged += delegate { performance.Enabled = !compact.Checked && !classic.Checked; };
            Wide(seatInfo);
            Wide(status);
            Wide(results);
            var actions = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            actions.Controls.Add(join);
            actions.Controls.Add(check);
            string hostAlias = Environment.GetEnvironmentVariable("TABMP_CLOUD_HOST_ALIAS");
            if (string.IsNullOrEmpty(hostAlias))
            {
                var host = new Button { Text = "房主开房与存档", AutoSize = true, Padding = check.Padding };
                host.Click += delegate {
                    using var window = new CloudHost(game.Text.Trim(), alias.Text.Trim(), password.Text);
                    window.ShowDialog(this);
                };
                actions.Controls.Add(host);
            }
            else alias.Text = hostAlias;
            Wide(actions);
            seatInfo.ForeColor = Color.FromArgb(32, 90, 126);
            clear.Click += delegate { zip.Clear(); preview = null; RefreshControls(); };
            foreach (var box in new[] { game, port, alias, address, room, guestPassword, password })
                box.TextChanged += delegate { RefreshControls(); };
            route.SelectedIndexChanged += delegate { RefreshControls(); };
            slot.ValueChanged += delegate { RefreshControls(); };
            join.Click += Join;
            check.Click += Join;
            AcceptButton = join;
            FormClosing += delegate(object sender, FormClosingEventArgs e) {
                if (!fields.Enabled && e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    MessageBox.Show(this, "请等待连接检查结束或先退出游戏。启动器会关闭本次自动创建的隧道。");
                }
            };
            route.SelectedIndex = !string.IsNullOrEmpty(hostAlias) ? 3 : RoomInvite.Configured ? 4 : gameDirectory.Length == 0 ? 0 : 3;
            if (ByRoom && gameDirectory.Length > 0) ActiveControl = room;
        }

        void Wide(Control control)
        {
            control.Margin = new Padding(3, 5, 3, 5);
            fields.Controls.Add(control, 0, fields.RowCount++);
            fields.SetColumnSpan(control, 3);
        }

        Label Row(string label, Control box, Button button = null, EventHandler click = null)
        {
            int row = fields.RowCount++;
            var caption = new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left };
            fields.Controls.Add(caption, 0, row);
            box.Dock = DockStyle.Fill;
            fields.Controls.Add(box, 1, row);
            if (button != null)
            {
                button.Click += click;
                fields.Controls.Add(button, 2, row);
            }
            return caption;
        }

        void PickGame(object sender, EventArgs e)
        {
            using (var dialog = new FolderBrowserDialog { Description = "选择包含 TheyAreBillions.exe 的目录", ShowNewFolderButton = false })
                if (dialog.ShowDialog(this) == DialogResult.OK) game.Text = dialog.SelectedPath;
        }

        void PasteInvitation(object sender, EventArgs e)
        {
            try
            {
                RoomInvite.ParseInvitation(Clipboard.GetText(), out var code, out var secret);
                room.Text = code;
                guestPassword.Text = secret;
                RefreshControls();
            }
            catch (Exception)
            {
                status.Text = "无法读取邀请，请复制房主发来的完整两行邀请，或手动填写房间号和密码。";
            }
        }

        void PickSeat(object sender, EventArgs e)
        {
            using (var dialog = new OpenFileDialog { Filter = "席位包 (*.zip)|*.zip", RestoreDirectory = true })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                preview = null;
                zip.Text = dialog.FileName;
                try
                {
                    using (var input = File.OpenRead(zip.Text))
                    using (var archive = OpenArchive(input))
                        preview = ReadSeat(archive);
                }
                catch (Exception error) { MessageBox.Show(this, error.Message, "无法读取席位包"); }
                RefreshControls();
            }
        }

        Request Selection()
        {
            return new Request {
                Game = game.Text.Trim().Trim('"'), Zip = ByRoom ? null : zip.Text, Preview = ByRoom ? null : preview,
                Room = ByRoom ? room.Text.Trim() : null, Client = client,
                Password = ByRoom ? guestPassword.Text : password.Text,
                Ssh = !ByRoom && (Automatic || (!Manual && zip.Text.Length == 0)) ? RoomTunnel.Alias(alias.Text.Trim()) : null,
                Public = this.Public,
                Address = Automatic || Manual || Public ? IPAddress.Loopback : NetBird(address.Text.Trim()),
                Port = Automatic || Public ? "" : port.Text.Trim(), Slot = (int)slot.Value,
                Fps = FpsOptions[fps.SelectedIndex],
                Compact = compact.Checked, Classic = classic.Checked, Performance = performance.Checked
            };
        }

        void RefreshControls()
        {
            bool useFile = !ByRoom && zip.Text.Length != 0;
            roomLabel.Visible = room.Visible = pasteInvite.Visible = ByRoom;
            guestPasswordLabel.Visible = guestPassword.Visible = ByRoom;
            passwordLabel.Visible = password.Visible = !ByRoom;
            zipLabel.Visible = zip.Visible = chooseZip.Visible = !ByRoom;
            aliasLabel.Visible = alias.Visible = !ByRoom && (Automatic || Manual || !useFile);
            addressLabel.Visible = address.Visible = !Automatic && !Manual && !Public;
            portLabel.Visible = port.Visible = !Automatic && !Public;
            portLabel.Text = Manual ? "本机端口" : "服务端端口";
            seats.Visible = !Manual && !ByRoom;
            slot.Enabled = !useFile;
            clear.Enabled = useFile;
            command.Visible = Manual && preview != null;
            command.Clear();
            hint.Text = ByRoom
                ? "点击「粘贴邀请」或输入 8 位房间号和密码。点击「加入房间」后，系统会分配队友席位并下载本局数据。"
                : Automatic
                ? "请使用已有登录密钥和转发权限的 SSH 别名，并事先核对主机指纹。留空 ZIP 会按号码获取当前房间的席位。"
                : Manual
                ? "端口留空时使用席位包中的端口。若尚未建隧道，请在 PowerShell 执行下方命令并保持终端打开。"
                : Public
                ? "只使用房主私发的本局席位 ZIP。地址、端口和证书指纹从包中读取。留空 ZIP 时仅用 SSH 取票，游戏经公网直连。"
                : "输入游戏服务器的 NetBird IPv4，端口可留空。选择席位 ZIP 即可直连。留空 ZIP 时仅用 SSH 获取席位，游戏走 NetBird。";
            seatInfo.Text = ByRoom || preview == null ? "" :
                "已选席位 " + preview.Slot + " / " + preview.Players + "，" + Duration(preview.Ticks) + "。";
            status.Text = "";
            results.Visible = false;
            join.Enabled = check.Enabled = false;
            join.Text = "加入房间";
            try
            {
                if (useFile && preview == null) throw new InvalidDataException("请选择有效的席位 ZIP。");
                var request = Selection();
                request.Validate();
                if (Manual)
                    command.Text = "ssh -N -o ExitOnForwardFailure=yes -L 127.0.0.1:" + Number(LocalPort(request.Port, preview))
                        + ":127.0.0.1:" + Number(preview.Port) + " " + RoomTunnel.Alias(alias.Text.Trim());
                check.Enabled = true;
                if (request.Game.Length == 0) status.Text = "可先检查连接。加入游戏前请选择包含 TheyAreBillions.exe 的 GOG 游戏目录。";
                else
                {
                    status.Text = ByRoom ? "点击「只检查连接」可验证房间号和密码，不占用席位。" : "加入前会先检查房间和席位，预检不会占用席位。";
                    join.Enabled = true;
                }
            }
            catch (Exception error) { status.Text = error.Message; }
        }

        async void Join(object sender, EventArgs e)
        {
            string root = null;
            fields.Enabled = false;
            results.Visible = false;
            bool checkOnly = sender == check;
            if (!checkOnly) join.Text = "重试";
            try
            {
                var request = Selection();
                request.CheckOnly = checkOnly;
                if (checkOnly) request.Performance = false;
                Action<string> progress = text => Invoke((Action)(() => status.Text = text));
                int result = await Task.Run(() => Run(request, progress, path => root = path));
                if (result == 0) join.Text = "加入房间";
            }
            catch (Exception error) { status.Text = (checkOnly ? "检查失败。 " : "未能加入。 ") + error.Message; }
            finally
            {
                fields.Enabled = true;
                results.Text = root;
                results.Visible = root != null;
            }
        }
    }
}
