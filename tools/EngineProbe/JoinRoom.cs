// Optional WinForms page and standalone net48 WinExe. The cloud game runs out of process.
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

[assembly: AssemblyTitle("TABMP 云端房间")]
[assembly: AssemblyProduct("TABMP Cloud Room")]
[assembly: AssemblyVersion("4.4.11.0")]
[assembly: AssemblyFileVersion("4.4.11.0")]
[assembly: AssemblyInformationalVersion("4.4.11")]

internal static class JoinRoom
{
    // Font(string, size) silently falls back to a Latin-only default on
    // some installations. Choose the first installed Chinese family once.
    static readonly Lazy<Font> ChineseFont = new Lazy<Font>(() =>
    {
        foreach (string name in new[] { "Microsoft YaHei UI", "Microsoft YaHei",
            "DengXian", "Noto Sans CJK SC", "Source Han Sans SC", "WenQuanYi Micro Hei", "SimSun" })
        {
            try
            {
                using var family = new FontFamily(name);
                if (family.IsStyleAvailable(FontStyle.Regular)) return new Font(family, 10f);
            }
            catch (ArgumentException) { } // GDI+ cannot find this family.
        }
        return new Font(SystemFonts.MessageBoxFont.FontFamily, 10f);
    });

    internal static Font RoomFont => ChineseFont.Value;

    const string Launcher = "They Are Billions Unofficial Multiplayer Mod.exe";
    const string Mod = "TABMP.Multiplayer.dll";
    const int MiB = 1024 * 1024;
    static readonly int[] FpsOptions = { 0, 60, 80, 90, 120 };
    static readonly string[] Files = { "header.txt", "session.zxsav", "session.zxcheck", "start.bin", "grid.bin" };
    static readonly string Source = Path.GetDirectoryName(typeof(JoinRoom).Assembly.Location);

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
        public Func<string, string> Read = Environment.GetEnvironmentVariable;
        public string HostAlias = Environment.GetEnvironmentVariable("TABMP_CLOUD_HOST_ALIAS");
        public string HostRoom = Environment.GetEnvironmentVariable("TABMP_CLOUD_ROOM_ID");
        public string Player = Environment.GetEnvironmentVariable("TABMP_CLOUD_PLAYER");
        public Guid Client;
        public string Password = Environment.GetEnvironmentVariable("TABMP_CLOUD_PASSWORD");
        public IPAddress Address = IPAddress.Loopback;
        public Seat Preview;
        public bool Public;
        public bool OriginFirst;
        public bool Tunnel => !Public && Ssh != null && IPAddress.IsLoopback(Address);
        public int Slot = 1;
        public int? Fps;
        public bool Headless, TestOrders, Compact, Classic, Performance, CheckOnly, Rejoin;

        public void Validate()
        {
            if (Performance && (Headless || Classic || CheckOnly || Compact))
                throw new ArgumentException("--performance 不能与 --headless、--classic、--check-only 或 --compact 同时使用。");
            if (Rejoin)
            {
                if (!NativeRecall.Enabled || (Headless && (Classic || Fps.HasValue)) || Public || Room != null ||
                    Ssh != null || !string.IsNullOrEmpty(Zip) || !string.IsNullOrEmpty(Port))
                    throw new ArgumentException("回席仅使用上次云端房间的原连接方式。");
                return;
            }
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

    static string Duration(int ticks) => ticks == 0 ? "由云端控制结束时间" : "最多 " + Number(ticks) + " 帧";

    static int FrameLimit(string text)
    {
        foreach (int value in FpsOptions)
            if (text == Number(value)) return value;
        throw new ArgumentException("--fps 只能设置为 0（不限）、60、80、90 或 120。");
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

    static void Extract(ZipArchive archive, NativeRecall previous, string destination)
    {
        if (previous != null) previous.Restore(destination);
        else
            foreach (string name in Files)
                using (var output = new FileStream(Path.Combine(destination, name), FileMode.CreateNew))
                    Copy(archive.GetEntry(name), output);
        foreach (string name in new[] { "hashes.bin", "commands.bin" })
            new FileStream(Path.Combine(destination, name), FileMode.CreateNew).Dispose();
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

    // SeatTicket was already present in the v3.9.5 client. A directory with
    // files from both packages must not negotiate an old room using that DLL.
    static bool RoomComponents(Assembly assembly) =>
        assembly.GetType("TABMP.MP.SeatTicket") != null &&
        assembly.GetType("TABMP.MP.NativePacket") != null &&
        assembly.GetType("TABMP.Sim.RouteHeap") != null &&
        assembly.GetType("TABMP.Sim.TilePhase+TileWrite") != null &&
        assembly.GetType("TABMP.MP.NativeWorld")?.GetField("CloudBuild",
            BindingFlags.Static | BindingFlags.NonPublic)?.GetRawConstantValue() is string build &&
        build == "4.4.11" &&
        assembly.GetType("TABMP.Sim.Enhancers+Geometry") != null &&
        assembly.GetType(typeof(NativeRecall).FullName) != null &&
        // Inspect the inline constant only. Never initialize the game on the launcher thread.
        assembly.GetType("TABMP.MP.NativeWorld")?.GetField("Version",
            BindingFlags.Static | BindingFlags.NonPublic)?.GetRawConstantValue() is int version &&
        version == 0x49564154;

    static Guid ModVersion(byte[] image)
    {
        lock (InspectionLock)
        {
            if (inspectedImage == null)
            {
                // Geometry is a value type containing PointF, SizeF and Rectangle.
                // The reflection-only loader needs their framework assembly to
                // resolve its layout even though the launcher already uses it.
                Assembly.ReflectionOnlyLoad(typeof(System.Drawing.Rectangle).Assembly.FullName);
                var assembly = Assembly.ReflectionOnlyLoad(image);
                inspectedImage = image;
                if (RoomComponents(assembly))
                    inspectedModule = assembly.ManifestModule.ModuleVersionId;
            }
            else if (!inspectedImage.SequenceEqual(image))
                throw new InvalidDataException("云端联机组件已更换，请关闭并重新打开加入程序。");
            if (inspectedModule == Guid.Empty)
                throw new InvalidDataException("云端组件与 v4.4.11 不匹配。请将房主提供的同一份完整安装包解压到新目录。");
            return inspectedModule;
        }
    }

    internal static void CheckHostComponents()
    {
        if (!NativeRecall.Enabled)
            throw new InvalidOperationException("已停用云端同步。请从主启动器打开云端房间后再开房。");
        ModVersion(File.ReadAllBytes(Path.Combine(Source, Mod)));
    }

    // Merely finding last.bin does not establish that it belongs to this
    // room, module or attempt. The actual return still verifies the files
    // and asks the authority whether the original seat can be reclaimed.
    internal static bool CanRecover(string hostId, string attempt = null)
    {
        if (!NativeRecall.Available) return false;
        try
        {
            Guid module;
            lock (InspectionLock) module = inspectedModule;
            if (module == Guid.Empty) module = ModVersion(File.ReadAllBytes(Path.Combine(Source, Mod)));
            return NativeRecall.AvailableFor(module, hostId, attempt);
        }
        catch (Exception) { return false; }
    }

    static int Return(Request request, string game, byte[] modBytes, Guid module,
                      Action<string> progress, Action<string> report)
    {
        string host = request.HostRoom;
        var previous = NativeRecall.LastGame(module, host);
        var seat = Parse(previous.Ticket);
        if (!string.IsNullOrEmpty(host) && seat.Slot != 1)
            throw new InvalidDataException("此房间没有可恢复的房主席位。");
        request.Password = null;
        request.Address = previous.Address;
        request.Ssh = previous.Tunnel == null ? null : RoomTunnel.Alias(previous.Tunnel);
        request.Public = previous.Gateway != null;
        if (request.Public)
        {
            seat.PublicTicket = previous.Gateway;
            seat.Gateway = PublicRoom.Parse(previous.Gateway);
        }
        if (request.Tunnel && seat.Port != previous.Port)
            throw new InvalidDataException("上局隧道信息不完整。");
        progress("正在验证上局席位 " + seat.Slot + " 是否已离线。无需重新输入密码。");
        using var tunnel = request.Tunnel ? RoomTunnel.Start(request.Ssh, seat.Port) : null;
        int port = tunnel?.Port ?? previous.Port;
        string route;
        try
        {
            route = RoomProbe.Check(request.Address, port, seat.Token, seat.Slot, seat.Players, seat.Ticks, module,
                request.Public ? 12000 : 6000, seat.Gateway, returning: true,
                onReleasing: () => progress("服务器正在等待上一次连接恢复。原席位释放后会自动重返，请保持窗口打开。"),
                originFirst: request.OriginFirst);
        }
        catch (InvalidDataException error)
        {
            throw new InvalidDataException("暂时无法重返上局。请确认房间仍在运行。若刚退出游戏，请等原连接释放后重试。", error);
        }
        if (request.CheckOnly)
        {
            progress("回席验证通过，原席位可以重新加入。验证线路为" + route + "。");
            return 0;
        }
        progress("回席验证线路为" + route + "。正在核对并载入上局地图，随后将接收云端最新状态。");
        return Launch(request, game, null, seat, modBytes, port, progress, report, previous);
    }

    static int Run(Request request, Action<string> progress, Action<string> report)
    {
        request.Validate();
        progress(request.CheckOnly ? "正在检查云端联机组件…" : "正在检查游戏和云端联机组件…");
        string game = request.CheckOnly ? null : GameFolder(request.Game);
        // Check the exact module that the game will load. Never load its dependencies into the GUI.
        byte[] modBytes = File.ReadAllBytes(Path.Combine(Source, Mod));
        Guid module = ModVersion(modBytes);
        if (request.Rejoin) return Return(request, game, modBytes, module, progress, report);
        string host = request.HostAlias;
        if (!string.IsNullOrEmpty(host) && (request.Room != null || request.Slot != 1 ||
            (request.Ssh != null && request.Ssh != host)))
            throw new InvalidOperationException("请从房主管理窗口使用本局的 1 号席位。");
        using var invite = request.Room == null ? null : new RoomInvite(request.Room, request.Password, request.Client);
        if (invite != null && request.CheckOnly)
        {
            progress("正在核对房间号、密码和空闲席位…");
            invite.Check();
            progress($"房间号和密码检查通过，入场线路为{invite.EntryName}。本次未占用席位，加入时会另行检查游戏线路和版本。");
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
            if (!string.IsNullOrEmpty(host))
            {
                progress("正在核对房主管理窗口对应的 1 号席位…");
                CloudHost.VerifyHostSeat(host, request.HostRoom, input, seat.Slot);
            }
            invite?.Verify(seat.Slot, seat.Gateway);
            if (request.Preview != null && (!seat.Ticket.SequenceEqual(request.Preview.Ticket) ||
                !(seat.PublicTicket ?? Array.Empty<byte>()).SequenceEqual(request.Preview.PublicTicket ?? Array.Empty<byte>())))
                throw new InvalidDataException("席位包在选择后已更改。请重新选择并确认席位信息。");
            if (request.Public)
            {
                if (seat.Gateway == null)
                    throw new InvalidDataException("此房间未启用公网入口，请检查开房模式和本局席位包。");
                // A hand-picked archive is not authenticated by SSH or the
                // pinned invite service. Only use its original public route,
                // both here and in the game process (including re-entry).
                if (seat.Gateway.Edge != null && invite == null && !download && string.IsNullOrEmpty(host))
                {
                    seat.PublicTicket = seat.Gateway.DirectTicket();
                    seat.Gateway = PublicRoom.Parse(seat.PublicTicket);
                }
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
                string route;
                try
                {
                    route = RoomProbe.Check(request.Address, port, seat.Token, seat.Slot, seat.Players, seat.Ticks, module,
                        request.Public ? 12000 : 6000, request.Public ? seat.Gateway : null, originFirst: request.OriginFirst);
                }
                catch (Exception error)
                {
                    string reason = tunnel?.Failure();
                    if (reason != null) throw new IOException(reason, error);
                    throw;
                }
                if (request.CheckOnly)
                {
                    progress("连接检查通过，席位 " + seat.Slot + " 可用。本次检查未占用席位。验证线路为" + route + "。");
                    return 0;
                }
                progress("预检通过，验证线路为" + route + "。正在载入席位 " + seat.Slot + " / " + seat.Players + "。请等待游戏窗口。");
                int result = Launch(request, game, archive, seat, modBytes, port, progress, report);
                if (result == 0) invite?.Complete();
                return result;
            }
        }
    }

    // These preferences follow the local player into a fresh join or
    // return process. Never persist a player name, credential or address.
    static class DisplayChoices
    {
        static string FilePath()
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(root)) throw new IOException("未找到本地应用数据目录。");
            return Path.Combine(root, "TABMP", "CloudRooms", "display-v4.dat");
        }

        // A host launched by the automatic return button gets no chance to
        // select a route. Remember just that choice separately. New rooms
        // always start unchecked, and older launchers can read display-v4.
        static string HostRoutePath() => Path.Combine(Path.GetDirectoryName(FilePath()), "host-origin-v4.dat");

        internal static bool HostOriginFirst()
        {
            try
            {
                string file = HostRoutePath();
                if (!File.Exists(file) || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) return false;
                using var input = File.OpenRead(file);
                return input.Length == 1 && input.ReadByte() == 1;
            }
            catch (Exception) { return false; }
        }

        internal static void SaveHostRoute(bool direct)
        {
            try
            {
                string file = HostRoutePath();
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                File.Delete(file);
                if (!direct) return;
                using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write);
                output.WriteByte(1);
            }
            catch (Exception) { } // This preference never blocks admission.
        }

        internal static bool Load(Request request)
        {
            try
            {
                string file = FilePath();
                if (!File.Exists(file) || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) return false;
                using var input = File.OpenRead(file);
                if (input.Length != 3 || input.ReadByte() != 4) return false;
                int fps = input.ReadByte(), flags = input.ReadByte();
                if (Array.IndexOf(FpsOptions, fps) < 0 || flags < 0 || flags > 4) return false;
                request.Fps = fps;
                request.Compact = (flags & 1) != 0;
                request.Classic = (flags & 2) != 0;
                request.Performance = flags == 4;
                return true;
            }
            catch (Exception) { return false; }
        }

        internal static bool Save(Request request)
        {
            int fps = request.Fps ?? 0;
            if (Array.IndexOf(FpsOptions, fps) < 0 || request.Performance && (request.Compact || request.Classic))
                return false;
            try
            {
                string file = FilePath();
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                string pending = file + "." + Guid.NewGuid().ToString("N");
                using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write))
                {
                    output.WriteByte(4);
                    output.WriteByte((byte)fps);
                    output.WriteByte((byte)((request.Compact ? 1 : 0) | (request.Classic ? 2 : 0) |
                                            (request.Performance ? 4 : 0)));
                }
                try
                {
                    if (File.Exists(file)) File.Replace(pending, file, null);
                    else File.Move(pending, file);
                    return true;
                }
                finally { File.Delete(pending); }
            }
            catch (Exception) { return false; }
        }
    }

    static void CopyDisplayOptions(ProcessStartInfo info, Request request)
    {
        if (request.Headless || !NativeRecall.Enabled) return;
        if (!string.IsNullOrWhiteSpace(request.Player))
            info.EnvironmentVariables["TABMP_SEAT_PLAYER"] = request.Player;
        foreach (string key in new[] { "SHOW_MOVE", "SHOW_BUILD", "SHOW_GHOSTS", "SHOW_PINGS",
                                      "PING_SOUND", "PING_SECONDS", "SHOW_INFO" })
        {
            string value = request.Read("TABMP_CLOUD_" + key);
            if (value != null && value.Length <= 2)
                info.EnvironmentVariables["TABMP_SEAT_" + key] = value;
        }
    }

    static string DesktopArguments(Request request)
    {
        if (request.Headless) return " --window 800x600";
        string window = request.Read("TABMP_CLOUD_WINDOW");
        string monitor = request.Read("TABMP_CLOUD_MONITOR");
        // Same launcher marker as CloudHost. Only --threads leaves the replay's
        // update order alone. Standalone seats keep automatic selection.
        string threads = request.Read("TABMP_CLOUD_MODE") is "new" or "load"
            ? request.Read("TABMP_CLOUD_THREADS") : null;
        if (request.Compact) window = "800x600";
        else if (request.Performance) window = "1280x720";
        else if (window != "game" && window != "1600x900" && window != "1920x1080") window = "1280x720";
        return (window == "game" ? "" : " --window " + window)
            + (monitor != null && monitor.Length == 1 && monitor[0] >= '0' && monitor[0] <= '8'
                ? " --monitor " + monitor : "")
            + (threads is "2" or "3" or "4" or "6" or "8" ? " --threads " + threads : "");
    }

    static int Launch(Request request, string game, ZipArchive archive, Seat seat, byte[] modBytes, int port,
                      Action<string> progress, Action<string> report, NativeRecall previous = null)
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
            Extract(archive, previous, start);
            bool secure = NativeRecall.Enabled && NativeRecall.StageGame(start, ModVersion(modBytes), seat.Ticket,
                request.Public ? seat.PublicTicket : null, request.Address, request.Tunnel ? seat.Port : port,
                request.Tunnel ? request.Ssh : null,
                seat.Slot == 1 ? request.HostRoom : null, previous);
            if (!secure)
            {
                if (previous != null) throw new InvalidDataException("无法保护回席凭证，请使用原 Windows 用户重试。");
                // Keep the original private, temporary handoff for platforms
                // lacking user-bound data protection. Never put a return key here.
                using (var output = new FileStream(Path.Combine(start, "seat.txt"), FileMode.CreateNew))
                    output.Write(seat.Ticket, 0, seat.Ticket.Length);
                if (request.Public)
                    using (var output = new FileStream(Path.Combine(start, "public.txt"), FileMode.CreateNew))
                        output.Write(seat.PublicTicket, 0, seat.PublicTicket.Length);
            }
            var info = new ProcessStartInfo {
                FileName = Path.Combine(mod, Launcher), WorkingDirectory = mod, UseShellExecute = false,
                Arguments = "--auto --unattended --woven --game-dir \"" + game + "\"" +
                    DesktopArguments(request) + " --instance seat" + Number(seat.Slot) +
                    " --bot-seed " + Number(450 + seat.Slot) + " --replay \"" + start +
                    "\" --max-ticks " + Number(seat.Ticks) + " --ticks-per-frame 1 --no-draw-trace"
            };
            RoomTunnel.CleanEnvironment(info);
            CopyDisplayOptions(info, request);
            info.EnvironmentVariables["TABMP_ENGINE_PROBE"] = request.Headless ? "headless-seat" : "desktop-authority";
            info.EnvironmentVariables["TABMP_NATIVE_ROOM"] = NativeRecall.Enabled ? "1" : "0";
            if (secure) info.EnvironmentVariables["TABMP_RECALL_STAGE"] = "1";
            info.EnvironmentVariables["TABMP_SEAT_ADDRESS"] = request.Address.ToString();
            info.EnvironmentVariables["TABMP_SEAT_PORT"] = Number(port);
            if (request.Public) info.EnvironmentVariables["TABMP_SEAT_PUBLIC"] = "1";
            bool preferOrigin = request.Public && seat.Gateway?.Edge != null && request.OriginFirst;
            info.EnvironmentVariables["TABMP_SEAT_ORIGIN_FIRST"] = preferOrigin ? "1" : "0";
            if (seat.Slot == 1 && !string.IsNullOrEmpty(request.HostRoom))
                DisplayChoices.SaveHostRoute(preferOrigin);
            if (!request.Headless && Environment.GetEnvironmentVariable("TABMP_PROBE_VISUAL") == "1")
                info.EnvironmentVariables["TABMP_PROBE_VISUAL"] = "1";
            if (!request.Headless) info.EnvironmentVariables["TABMP_SEAT_FPS"] = Number(request.Fps ?? 0);
            if (request.Classic) info.EnvironmentVariables["TABMP_SEAT_CLASSIC"] = "1";
            if (request.Performance) info.EnvironmentVariables["TABMP_SEAT_PERFORMANCE"] = "1";
            if (request.TestOrders)
            {
                info.EnvironmentVariables["TABMP_SEAT_ORDERS"] = "1";
                // A scripted economy already issues the ordinary HUD requests
                // in the isolated room. Its headless seats still need to vote.
                if (request.Headless && Environment.GetEnvironmentVariable("TABMP_PROBE_PLAY") == "1")
                    info.EnvironmentVariables["TABMP_SEAT_BALLOT_ONLY"] = "1";
                else if (request.Headless && Environment.GetEnvironmentVariable("TABMP_SEAT_TEST_COMBAT") == "1")
                    info.EnvironmentVariables["TABMP_SEAT_TEST_COMBAT"] = "1";
            }
            using (var child = Process.Start(info))
            {
                progress("游戏已启动，席位 " + seat.Slot + "，" + Duration(seat.Ticks) + "。请保持此窗口打开。" +
                    (NativeRecall.Enabled && !secure ? "当前系统无法保护回席信息，本次不能重返上局。" : ""));
                child.WaitForExit();
                string left = Path.Combine(start, "left.txt");
                if (child.ExitCode == 0 && File.Exists(left) && new FileInfo(left).Length <= 8)
                {
                    string action = File.ReadAllText(left);
                    if (action == "kept" || (action == "released" && seat.Slot != 1))
                    {
                        progress(action == "released" ? "已离开房间并让出席位。可凭房间号和密码重新加入。" :
                            !secure || !CanRecover(request.HostRoom) ? "已退出游戏。本机没有可用的回席记录，房主仍可管理房间。" :
                            seat.Slot == 1 ? "已退出游戏。可在房主管理页重返、保存或结束房间。" :
                            "已退出游戏，当前席位保留。可点击“重返上局”。");
                        return 0;
                    }
                }
                string result = Path.Combine(start, "verified.txt");
                // The engine only writes verified.txt after the server's
                // last frame. A host can finish a timed room early.
                if (child.ExitCode == 0 && File.Exists(result) && new FileInfo(result).Length <= 19 &&
                    long.TryParse(File.ReadAllText(result), NumberStyles.None, CultureInfo.InvariantCulture, out long actual) &&
                    actual > 0 && (seat.Ticks == 0 || actual <= seat.Ticks))
                {
                    progress((NativeRecall.Enabled
                        ? "云端对局已结束。本机已接收权威更新至第 " + actual + " 帧，游戏模拟由云端运行。"
                        : "本机已通过全部 " + actual + " 帧校验。") + DisplayReport(mod));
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
            NativeRecall.Discard(start);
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
                // The window adds the return instructions only for a matching local record.
                if (line.Contains(RoomProbe.NativeResumeDeclined)) return RoomProbe.NativeResumeDeclined;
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
            using var main = new Form {
                Text = "TABMP 云端房间 v4.4.11 · 联机版", Font = RoomFont,
                StartPosition = FormStartPosition.CenterScreen, AutoScaleMode = AutoScaleMode.Dpi,
                AutoScaleDimensions = new SizeF(96, 96), ClientSize = new Size(780, 755), MinimumSize = new Size(590, 440)
            };
            main.Controls.Add(new CloudRoomPage(main, null, null, args.Length == 0 ? "" : args[1]));
            Application.Run(main);
            return 0;
        }
        // Keep automated runs free of GUI initialisation, including under Wine without DISPLAY.
        try
        {
            const string usage = "JoinRoom.exe (--game-dir <GOG> | --check-only) (--rejoin-last | --room <12345678> | --seat <ZIP> [--ssh <alias> | --netbird <IP> | --public] | " +
                                 "--ssh <alias> [--slot <1..6>] [--netbird <IP> | --public]) [--port <1..65535>] " +
                                 "[[--performance | [--compact] [--classic]] [--fps <0|60|80|90|120>] | --headless [--test-orders]]";
            var options = new Dictionary<string, string>();
            for (int i = 0; i < args.Length; i++)
            {
                string key = args[i];
                if (options.ContainsKey(key)) throw new ArgumentException(usage);
                if (key == "--headless" || key == "--test-orders" || key == "--compact" || key == "--classic" ||
                    key == "--performance" || key == "--public" || key == "--check-only" || key == "--rejoin-last") options.Add(key, "");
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
            bool rejoin = options.ContainsKey("--rejoin-last");
            if (check == options.ContainsKey("--game-dir") || (!file && !ssh && !invited && !rejoin) ||
                (rejoin && (file || ssh || direct || overInternet || invited || options.ContainsKey("--port") || options.ContainsKey("--slot"))) ||
                (invited && (file || ssh || direct || overInternet || options.ContainsKey("--port") || options.ContainsKey("--slot"))) ||
                (check && options.Keys.Any(k => k == "--classic" || k == "--compact" || k == "--headless" || k == "--fps")) ||
                (overInternet && (direct || options.ContainsKey("--port") || (file && ssh))) ||
                (options.ContainsKey("--slot") && file) || (ssh && (direct ? file : options.ContainsKey("--port"))) ||
                (options.ContainsKey("--test-orders") && !options.ContainsKey("--headless")))
                throw new ArgumentException(usage);
            var request = new Request {
                Game = check ? null : options["--game-dir"], CheckOnly = check, Zip = file ? options["--seat"] : null,
                Rejoin = rejoin,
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

    internal sealed class Window : UserControl
    {
        // Keep the client ID stable if a reply is lost and the user retries.
        readonly Guid client = Guid.NewGuid();
        readonly TextBox game = new TextBox(), zip = new TextBox { ReadOnly = true };
        readonly TextBox player = new TextBox { MaxLength = 24 };
        readonly TextBox room = new TextBox { MaxLength = 8 };
        readonly Button pasteInvite = new Button { Text = "粘贴邀请", AutoSize = true };
        readonly TextBox guestPassword = new TextBox { UseSystemPasswordChar = true, MaxLength = 256 };
        readonly Button chooseZip = new Button { Text = "选择 ZIP", AutoSize = true };
        readonly TextBox alias = new TextBox { Text = "mc", MaxLength = 63 };
        readonly TextBox password = new TextBox { UseSystemPasswordChar = true, MaxLength = 256 };
        readonly TextBox port = new TextBox { MaxLength = 5 }, address = new TextBox { MaxLength = 15 };
        readonly ComboBox route = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        readonly ComboBox fps = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        readonly NumericUpDown slot = new NumericUpDown { Minimum = 1, Maximum = 6, Value = 1, Width = 56 };
        readonly FlowLayoutPanel seats = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        readonly Button clear = new Button { AutoSize = true, Text = "清除已选 ZIP" };
        readonly CheckBox originFirst = new CheckBox { AutoSize = true, Text = "优先直连游戏服务器（仅配置分发节点后有效）" };
        readonly CheckBox performance = new CheckBox { AutoSize = true, Text = "性能优先（1280×720，关闭单位插值）" };
        readonly CheckBox compact = new CheckBox { AutoSize = true, Text = "使用 800 × 600 小窗口" };
        readonly CheckBox classic = new CheckBox { AutoSize = true, Text = "画面兼容模式（停用绘制调度优化和单位插值，仍使用当前房间协议）" };
        readonly TextBox command = new TextBox { ReadOnly = true, Dock = DockStyle.Fill };
        readonly TextBox results = new TextBox { ReadOnly = true, Dock = DockStyle.Fill, Visible = false };
        readonly Label hint = Paragraph(), status = Paragraph(), seatInfo = Paragraph();
        readonly Button join = new Button { Text = "加入房间", AutoSize = true, Padding = new Padding(14, 3, 14, 3) };
        readonly Button rejoin = new Button { Text = "重返上局", AutoSize = true, Padding = new Padding(8, 3, 8, 3) };
        readonly Button check = new Button { Text = "只检查连接", AutoSize = true, Padding = new Padding(8, 3, 8, 3) };
        readonly TableLayoutPanel fields = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 3, AutoSize = true };
        DateTime launchUtc;
        readonly string hostRoom, hostAlias;
        readonly Func<string, string> read;
        internal bool Busy => !fields.Enabled;
        internal string Game => game.Text.Trim().Trim('"');
        internal string Alias => alias.Text.Trim();
        internal Button DefaultButton => join;
        internal void BlockGuest(bool block) => join.Parent.Enabled = !block;
        internal bool HostAllowed => NativeRecall.Enabled && string.IsNullOrEmpty(hostAlias);
        internal Action<bool> BusyChanged;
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

        internal Window(Form owner, string gameDirectory, Func<string, string> read)
        {
            this.read = read;
            hostRoom = read("TABMP_CLOUD_ROOM_ID");
            hostAlias = read("TABMP_CLOUD_HOST_ALIAS");
            game.Text = gameDirectory;
            player.Text = read("TABMP_CLOUD_PLAYER") ?? "";
            string role = read("TABMP_CLOUD_ROLE");
            string secret = read("TABMP_CLOUD_PASSWORD") ?? "";
            guestPassword.Text = role == "join" ? secret : "";
            password.Text = role == "host" && string.IsNullOrEmpty(hostAlias) ? "" : secret;
            Dock = DockStyle.Fill;
            AutoScaleMode = AutoScaleMode.None;
            AutoScroll = true;
            Padding = new Padding(12, 3, 12, 6);
            join.Name = "primary";
            status.Name = seatInfo.Name = "status";
            hint.Name = "hint";
            Controls.Add(fields);
            if (NativeRecall.Enabled)
            {
                // Keep this independent of the form fields, which must stay
                // disabled for the lifetime of the game and its tunnel.
                var menu = new MenuStrip { Font = Font, Dock = DockStyle.Top, AutoSize = true };
                var copy = new ToolStripMenuItem("复制性能摘要…") { AutoSize = true, Alignment = ToolStripItemAlignment.Right };
                copy.Click += CopyPerformance;
                menu.Items.Add(copy);
                var export = new ToolStripMenuItem("导出五席记录…") { AutoSize = true, Alignment = ToolStripItemAlignment.Right };
                export.Click += ExportFiveSeats;
                menu.Items.Add(export);
                Controls.Add(menu);
            }
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var protocol = Paragraph();
            protocol.Text = NativeRecall.Enabled
                ? "v4.4.11 · 中途加入版 · 请全员使用同一修复包，原版房间仍用原安装包加入。"
                : "诊断模式 · 云端同步已停用。仅限配套诊断房间，请从主启动器进入 v4.4.11。";
            protocol.Name = "hint";
            Wide(protocol);
            Wide(new Label { Text = "以下游戏目录、玩家名和画面设置也适用于房主。", AutoSize = true });
            Row("游戏目录", game, new Button { Text = "选择目录", AutoSize = true }, PickGame);
            Row("玩家名（可留空）", player);
            route.Items.AddRange(new object[] { "自动 SSH 转发", "手动 SSH 隧道", "NetBird 直连", "公网直连（TLS 加密）" });
            bool invitations = NativeRecall.Enabled && string.IsNullOrEmpty(hostAlias) && RoomInvite.Configured;
            if (invitations) route.Items.Add("房间号加入（TLS 加密）");
            Row("连接方式", route);
            Wide(originFirst);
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
            var keys = Paragraph();
            keys.Text = "Ctrl+Shift+I 显示帧率和延迟 · Ctrl+Shift+J 切换单位和镜头平滑（画面兼容模式下不可用）" +
                (NativeRecall.Enabled ? "\r\n空格暂停或继续 · 按住 ~ 查看玩家 · Shift+中键标记 · Ctrl+Shift+P 跳到标记" +
                    "\r\nCtrl+Shift+L 连按两次离开 · 保存和关房请到“房主管理”。" : "");
            keys.Name = "hint";
            Wide(keys);
            Wide(performance);
            Wide(compact);
            Wide(classic);
            performance.CheckedChanged += delegate { compact.Enabled = classic.Enabled = !performance.Checked; };
            compact.CheckedChanged += delegate { performance.Enabled = !compact.Checked && !classic.Checked; };
            classic.CheckedChanged += delegate { performance.Enabled = !compact.Checked && !classic.Checked; };
            var saved = new Request();
            if (DisplayChoices.Load(saved))
            {
                fps.SelectedIndex = Array.IndexOf(FpsOptions, saved.Fps.Value);
                compact.Checked = saved.Compact;
                classic.Checked = saved.Classic;
                performance.Checked = saved.Performance;
            }
            Wide(seatInfo);
            Wide(status);
            Wide(results);
            var actions = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Dock = DockStyle.Fill };
            actions.Controls.Add(join);
            actions.Controls.Add(check);
            actions.Controls.Add(rejoin);
            if (!string.IsNullOrEmpty(hostAlias))
            {
                alias.Text = hostAlias;
                alias.ReadOnly = true;
                slot.Maximum = 1;
            }
            Wide(actions);
            seatInfo.ForeColor = Color.FromArgb(32, 90, 126);
            clear.Click += delegate { zip.Clear(); preview = null; RefreshControls(); };
            foreach (var box in new[] { game, port, alias, address, room, guestPassword, password })
                box.TextChanged += delegate { RefreshControls(); };
            route.SelectedIndexChanged += delegate { RefreshControls(); };
            slot.ValueChanged += delegate { RefreshControls(); };
            join.Click += Join;
            check.Click += Join;
            rejoin.Click += Join;
            owner.FormClosing += delegate(object sender, FormClosingEventArgs e) {
                if (!e.Cancel && Busy && e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    MessageBox.Show(owner, "请等待连接检查结束或先退出游戏。退出游戏后仍可在房主管理页保存、关房。");
                }
            };
            route.SelectedIndex = !string.IsNullOrEmpty(hostAlias) ? 3 : invitations ? 4 : gameDirectory.Length == 0 ? 0 : 3;
            owner.Activated += delegate { if (fields.Enabled) RefreshReturn(); };
            RefreshReturn();
            if (ByRoom && gameDirectory.Length > 0) ActiveControl = room;
            VisibleChanged += delegate { if (Visible && !Busy) RefreshReturn(); };
            if (read("TABMP_CLOUD_REJOIN") == "1")
            {
                if (!string.IsNullOrEmpty(hostRoom)) originFirst.Checked = DisplayChoices.HostOriginFirst();
                owner.Shown += delegate {
                    if (game.TextLength == 0) status.Text = "请先选择游戏目录，再点击“重返上局”。";
                    else if (!CanRecover(hostRoom)) status.Text = "本机没有与此房间和版本匹配的回席资料。请从原电脑使用开局时的安装包重返。";
                    else Join(rejoin, EventArgs.Empty);
                };
            }
        }

        async void ExportFiveSeats(object sender, EventArgs e)
        {
            var item = (ToolStripMenuItem)sender;
            if (!item.Enabled) return;
            const string title = "导出五席记录";
            if (launchUtc != DateTime.MinValue)
            {
                MessageBox.Show(this, "请等房主保存并关房，游戏正常退出后再导出。", title);
                return;
            }
            item.Enabled = false;
            try
            {
                var record = await Task.Run(() => FiveSeatExport.Read(1));
                if (IsDisposed) return;
                using (var folder = new FolderBrowserDialog {
                    Description = "选择本机文件夹保存 " + record.Name + "。只含最近一局的校验摘要、计数和耗时，不自动上传。"
                })
                {
                    if (folder.ShowDialog(this) != DialogResult.OK) return;
                    string saved = record.Save(folder.SelectedPath);
                    MessageBox.Show(this, "已保存到\r\n" + saved + "\r\n\r\n请只把这份文件私发给房主。无需发送完整日志或席位包。",
                        title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (FiveSeatExport.Unavailable error)
            {
                if (!IsDisposed) MessageBox.Show(this, error.Message, title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception)
            {
                if (!IsDisposed) MessageBox.Show(this, "导出失败。请确认游戏已退出，并选择一个可写的新文件夹。",
                    title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally { if (!IsDisposed) item.Enabled = true; }
        }

        async void CopyPerformance(object sender, EventArgs e)
        {
            var copy = (ToolStripMenuItem)sender;
            if (!copy.Enabled) return;
            copy.Enabled = false;
            DateTime since = launchUtc;
            const string title = "复制性能摘要";
            try
            {
                string text;
                try { text = await Task.Run(() => PerformanceSummary.Latest(since)); }
                catch (PerformanceSummary.NoData missing)
                {
                    if (!IsDisposed) MessageBox.Show(this, missing.Message, title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                catch (Exception)
                {
                    if (!IsDisposed) MessageBox.Show(this, "暂时无法读取本机游戏日志，请检查文件是否被占用，稍后再试。",
                        title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                if (IsDisposed || MessageBox.Show(this, text + "\r\n\r\n只会复制以上性能数据。确定写入剪贴板吗？",
                        title, MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
                try { Clipboard.SetText(text, TextDataFormat.UnicodeText); }
                catch (Exception)
                {
                    MessageBox.Show(this, "剪贴板暂时不可用。请关闭可能占用剪贴板的程序后重试。",
                        title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                copy.Text = "性能摘要已复制";
                await Task.Delay(1600);
            }
            finally
            {
                if (!IsDisposed) { copy.Text = "复制性能摘要…"; copy.Enabled = true; }
            }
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

        void RememberDisplay()
        {
            if (!DisplayChoices.Save(new Request {
                Fps = FpsOptions[fps.SelectedIndex], Compact = compact.Checked,
                Classic = classic.Checked, Performance = performance.Checked }))
                status.Text = "无法记住画面设置，下次可在此窗口重新选择。";
        }

        Request Selection()
        {
            return new Request {
                Game = game.Text.Trim().Trim('"'), Zip = ByRoom ? null : zip.Text, Preview = ByRoom ? null : preview,
                Room = ByRoom ? room.Text.Trim() : null, Client = client,
                Password = ByRoom ? guestPassword.Text : password.Text,
                Ssh = !ByRoom && (Automatic || (!Manual && zip.Text.Length == 0)) ? RoomTunnel.Alias(alias.Text.Trim()) : null,
                Public = this.Public,
                OriginFirst = Public && originFirst.Checked,
                Address = Automatic || Manual || Public ? IPAddress.Loopback : NetBird(address.Text.Trim()),
                Port = Automatic || Public ? "" : port.Text.Trim(), Slot = (int)slot.Value,
                Fps = FpsOptions[fps.SelectedIndex],
                Compact = compact.Checked, Classic = classic.Checked, Performance = performance.Checked
            };
        }

        void RefreshReturn()
        {
            rejoin.Visible = CanRecover(hostRoom);
            rejoin.Enabled = !string.IsNullOrWhiteSpace(game.Text);
        }

        void RefreshControls()
        {
            // Do not decrypt the local profile on every password keystroke.
            rejoin.Enabled = !string.IsNullOrWhiteSpace(game.Text);
            bool useFile = !ByRoom && zip.Text.Length != 0;
            originFirst.Visible = NativeRecall.Enabled && Public && (!useFile || alias.ReadOnly);
            roomLabel.Visible = room.Visible = pasteInvite.Visible = ByRoom;
            guestPasswordLabel.Visible = guestPassword.Visible = ByRoom;
            passwordLabel.Visible = password.Visible = !ByRoom;
            zipLabel.Visible = zip.Visible = chooseZip.Visible = !ByRoom;
            aliasLabel.Visible = alias.Visible = !ByRoom && (Automatic || Manual || !useFile);
            addressLabel.Visible = address.Visible = !Automatic && !Manual && !Public;
            portLabel.Visible = port.Visible = !Automatic && !Public;
            portLabel.Text = Manual ? "本机端口" : "服务端端口";
            seats.Visible = !Manual && !ByRoom;
            slot.Enabled = !useFile && !alias.ReadOnly;
            clear.Enabled = useFile;
            command.Visible = Manual && preview != null;
            command.Clear();
            hint.Text = alias.ReadOnly && Public
                ? "房主固定使用本局 1 号席位。席位包留空即可通过 SSH 自动获取并核对，游戏走公网加密连接。"
                : ByRoom
                ? "开局后有空位也能加入。断线请先用“重返上局”，避免占用新席位。"
                : Automatic
                ? "请使用已有登录密钥和转发权限的 SSH 别名，并事先核对主机指纹。留空 ZIP 会按号码获取当前房间的席位。"
                : Manual
                ? "端口留空时使用席位包中的端口。若尚未建隧道，请在 PowerShell 执行下方命令并保持终端打开。"
                : Public
                ? "只使用房主私发的本局席位 ZIP。地址、端口和证书指纹从包中读取。留空 ZIP 时仅用 SSH 取票，游戏经公网直连。"
                : "输入游戏服务器的 NetBird IPv4，端口可留空。选择席位 ZIP 即可直连。留空 ZIP 时仅用 SSH 获取席位，游戏走 NetBird。";
            seatInfo.Text = ByRoom || preview == null ? "" :
                "已选席位 " + preview.Slot + " / " + preview.Players + "，" + Duration(preview.Ticks) + "。";
            seatInfo.Visible = seatInfo.Text.Length > 0;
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

        internal void RefreshProfile(Dictionary<string, string> previous)
        {
            foreach (var item in new[] { (Key: "TABMP_CLOUD_GAME", Box: game), (Key: "TABMP_CLOUD_PLAYER", Box: player) })
                if (previous.TryGetValue(item.Key, out var value) && item.Box.Text == value)
                    item.Box.Text = read(item.Key) ?? "";
            if (previous["TABMP_CLOUD_ROLE"] != read("TABMP_CLOUD_ROLE") ||
                (previous.TryGetValue("TABMP_CLOUD_PASSWORD", out var old) ? old : "") != (read("TABMP_CLOUD_PASSWORD") ?? ""))
                guestPassword.Text = password.Text = read("TABMP_CLOUD_ROLE") == "join" ? read("TABMP_CLOUD_PASSWORD") ?? "" : "";
        }

        async void Join(object sender, EventArgs e)
        {
            await Connect(sender, null, null);
        }

        internal Task EnterHost(string host, string id, string secret, bool returning, Action<string> report)
        {
            if (Busy) throw new InvalidOperationException("已有连接正在使用。");
            if (Game.Length == 0) throw new ArgumentException("请先在“加入房间”页选择游戏目录。");
            // Never reuse a guest password, public claim, or ZIP to enter seat 1.
            var request = new Request {
                Game = Game, Slot = 1, Public = !returning, Rejoin = returning, HostRoom = id,
                HostAlias = host, Ssh = returning ? null : host, Password = returning ? null : secret,
                OriginFirst = returning ? DisplayChoices.HostOriginFirst() : originFirst.Checked,
                Fps = FpsOptions[fps.SelectedIndex], Compact = compact.Checked, Classic = classic.Checked,
                Performance = performance.Checked
            };
            return Connect(returning ? rejoin : join, request, report);
        }

        async Task Connect(object sender, Request hostRequest, Action<string> report)
        {
            if (Busy) return;
            string root = null;
            fields.Enabled = false;
            BusyChanged?.Invoke(true);
            results.Visible = false;
            bool checkOnly = sender == check;
            bool returning = sender == rejoin;
            if (!checkOnly) launchUtc = DateTime.UtcNow;
            if (hostRequest == null && !checkOnly && !returning) join.Text = "重试";
            try
            {
                var request = hostRequest ?? (returning ? new Request {
                    Rejoin = true, Game = game.Text.Trim().Trim('"'), Password = null,
                    OriginFirst = originFirst.Checked,
                    Fps = FpsOptions[fps.SelectedIndex], Compact = compact.Checked, Classic = classic.Checked,
                    Performance = performance.Checked
                } : Selection());
                request.Read = read;
                if (hostRequest == null)
                {
                    request.HostAlias = hostAlias;
                    request.HostRoom = hostRoom;
                }
                request.Player = player.Text;
                if (!checkOnly) RememberDisplay();
                request.CheckOnly = checkOnly;
                if (checkOnly) request.Performance = false;
                Action<string> progress = text => Invoke((Action)(() => { status.Text = text; report?.Invoke(text); }));
                int result = await Task.Run(() => Run(request, progress, path => root = path));
                if (result == 0 || returning) join.Text = "加入房间";
                if (result != 0 && !checkOnly && CanRecover(request.HostRoom, returning ? null : root))
                    status.Text += " 如果房间仍在等待入场或对局仍在运行，" + RoomProbe.ReturnHint;
            }
            catch (Exception error) { status.Text = (checkOnly ? "检查失败。 " : returning ? "未能回席。 " : "未能加入。 ") + error.Message; report?.Invoke(status.Text); }
            finally
            {
                launchUtc = DateTime.MinValue;
                fields.Enabled = true;
                BusyChanged?.Invoke(false);
                RefreshReturn();
                results.Text = root;
                results.Visible = root != null;
            }
        }
    }
}
