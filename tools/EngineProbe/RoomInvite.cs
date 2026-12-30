using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using TABMP.MP;

// The public launcher only obtains seats for guests. Seat 1 and the SSH
// controls stay with the host. Dispose releases a failed join if possible.
internal sealed class RoomInvite : IDisposable
{
    enum Operation : byte { Check = 1, Claim = 2, Release = 3, Resume = 4 }
    const int MiB = 1024 * 1024;
    const int ClaimMs = 7 * 60_000; // A large save can share the uplink with four other guests.
    const int MaxResumes = 7, FirstDelayMs = 350;
    static readonly byte[] EntryHeader = Encoding.ASCII.GetBytes("TABMP-ENTRY-1\n");
    static readonly PublicRoom DefaultServer;
    static readonly IPAddress DefaultEntry;
    internal static bool Configured => DefaultServer != null;
    internal bool ViaEntry { get; private set; }
    internal string EntryName => ViaEntry ? "公网分发" : entry != null ? "公网直连（已回退）" : "公网直连";
    internal delegate Stream OpenConnection(TcpClient socket, PublicRoom endpoint, int timeout, Action<string> stage);
    readonly OpenConnection connect;
    readonly Func<TcpClient, IPAddress, int, Task> dialEntry;
    readonly Action<int> delay;
    readonly IPAddress entry;
    readonly PublicRoom server;
    readonly string room, password;
    readonly Guid client;
    bool reserved;
    int slot;

    static RoomInvite()
    {
        try
        {
            string folder = Path.GetDirectoryName(typeof(RoomInvite).Assembly.Location);
            using var file = File.OpenRead(Path.Combine(folder, "RoomServer.txt"));
            if (file.Length > PublicRoom.MaxBytes) return;
            using var reader = new BinaryReader(file);
            byte[] profile = reader.ReadBytes((int)file.Length);
            DefaultServer = PublicRoom.ParseServer(profile);
            // A missing or unreadable forwarding preference leaves direct access intact.
            string path = Path.Combine(folder, "RoomEntry.txt");
            if (!File.Exists(path)) return;
            using var hint = new BinaryReader(File.OpenRead(path));
            DefaultEntry = ParseEntry(profile, hint.ReadBytes(17));
        }
        catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
                                      error is InvalidDataException) { }
    }

    internal static IPAddress ParseEntry(byte[] profile, byte[] hint)
    {
        if (hint == null || hint.Length < 8 || hint.Length > 16 || hint[hint.Length - 1] != 10) return null;
        try
        {
            // Reuse the server's canonical public IPv4 checks. The hint can
            // select only a TCP destination, never the port or TLS identity.
            var primary = PublicRoom.ParseServer(profile);
            string[] lines = Encoding.ASCII.GetString(profile).Split('\n');
            lines[1] = Encoding.ASCII.GetString(hint, 0, hint.Length - 1);
            var address = PublicRoom.ParseServer(Encoding.ASCII.GetBytes(string.Join("\n", lines))).Address;
            return address.Equals(primary.Address) ? null : address;
        }
        catch (InvalidDataException) { return null; }
    }

    internal static void Validate(string room, string password)
    {
        if (room == null || !Regex.IsMatch(room, @"\A[1-9][0-9]{7}\z"))
            throw new InvalidDataException("请输入房主提供的 8 位房间号。");
        if (string.IsNullOrEmpty(password)) throw new InvalidDataException("请输入房间密码。");
        byte[] bytes = RoomPassword.Encode(password);
        Array.Clear(bytes, 0, bytes.Length);
    }

    // CloudHost.CopySecret emits these two lines. Keep password whitespace
    // exactly as entered and reject extra lines before touching either box.
    internal static void ParseInvitation(string text, out string room, out string password)
    {
        var match = Regex.Match(text ?? "", @"\A房间号 ([1-9][0-9]{7})\r?\n密码 ([^\r\n]{1,256})\z");
        if (!match.Success) throw new InvalidDataException("邀请格式无效。");
        room = match.Groups[1].Value;
        password = match.Groups[2].Value;
        Validate(room, password);
    }

    internal RoomInvite(string room, string password, Guid client)
        : this(room, password, client, DefaultServer, null, DefaultEntry) { }

    internal RoomInvite(string room, string password, Guid client, PublicRoom server, OpenConnection connect)
        : this(room, password, client, server, connect, null) { }

    internal RoomInvite(string room, string password, Guid client, PublicRoom server, OpenConnection connect,
                        IPAddress entry, Func<TcpClient, IPAddress, int, Task> dialEntry = null,
                        Action<int> delay = null)
    {
        Validate(room, password);
        if (client == Guid.Empty) throw new InvalidDataException("无效的客户端编号。");
        this.server = server ?? throw new InvalidDataException("找不到有效的 RoomServer.txt，请使用包含服务器配置的安装包。");
        this.connect = connect ?? ((socket, endpoint, timeout, stage) =>
            RoomProbe.Connect(socket, endpoint.Address, endpoint.Port, timeout, endpoint, stage));
        this.entry = server.Address.Equals(entry) ? null : entry;
        this.dialEntry = dialEntry;
        this.delay = delay ?? (ms => System.Threading.Thread.Sleep(ms));
        this.room = room;
        this.password = password;
        this.client = client;
    }

    internal void Check() => Exchange(Operation.Check);

    // One file and deadline per claim, including every connection and backoff.
    // Received only advances after a successful write on this same handle.
    sealed class Download
    {
        internal readonly Stopwatch Clock = Stopwatch.StartNew();
        internal readonly byte[] Buffer = new byte[65536];
        internal readonly FileStream File;
        internal readonly Action<string> Progress;
        internal int Length, Received, Resumes;
        internal byte[] Digest;
        internal int Percent => (int)(100L * Received / Length);

        internal Download(FileStream file, Action<string> progress)
        {
            File = file;
            Progress = progress;
        }
    }

    internal FileStream Claim(Action<string> progress)
    {
        progress("正在通过加密连接领取队友席位…");
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose);
        try
        {
            var download = new Download(file, progress);
            int previous = 0, wait = FirstDelayMs;
            while (!Exchange(download.Resumes == 0 ? Operation.Claim : Operation.Resume, download))
            {
                if (download.Received > previous) wait = FirstDelayMs;
                previous = download.Received;
                ++download.Resumes;
                progress($"席位 {slot} 已下载 {download.Percent}%，正在准备第 {download.Resumes} 次续传…");
                if (RoomProbe.Remaining(download.Clock, ClaimMs) <= wait)
                    throw new TimeoutException("下载本局数据超时，请重新加入。");
                delay(wait);
                wait = Math.Min(4000, wait * 2);
            }
            if (download.Digest != null)
            {
                progress($"席位 {slot} 已下载 100%，正在校验续传文件…");
                file.Position = 0;
                using var sha = SHA256.Create();
                if (!RoomProbe.Matches(download.Digest, sha.ComputeHash(file)))
                    throw new InvalidDataException("续传文件校验失败，请重新加入。");
            }
            RoomProbe.Remaining(download.Clock, ClaimMs);
            file.Position = 0;
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    internal void Verify(int seat, PublicRoom gateway)
    {
        if (!reserved || seat != slot || !server.SameEndpoint(gateway))
            throw new InvalidDataException("席位与房间服务器不符，已停止加入。");
    }

    // Choose a route before sending the request. A resume uses only the
    // original claim's route, with a fresh pinned TLS handshake every time.
    Stream Open(ref TcpClient socket, Stopwatch watch, int timeout, Action<string> stage, bool resume)
    {
        if (!resume) ViaEntry = false;
        if (entry != null && (!resume || ViaEntry))
        {
            socket = new TcpClient(AddressFamily.InterNetwork);
            try
            {
                int limit = Math.Min(4000, timeout / 2);
                stage("分发入口 TCP 连接");
                var dial = dialEntry == null ? socket.ConnectAsync(entry, server.Port) :
                                               dialEntry(socket, entry, server.Port);
                RoomProbe.WaitFor(dial, Math.Min(900, RoomProbe.Remaining(watch, limit)), "分发入口连接超时。");
                socket.NoDelay = true;
                var stream = socket.GetStream();
                stage("等候分发入口确认");
                stream.WriteTimeout = RoomProbe.Remaining(watch, limit);
                stream.Write(EntryHeader, 0, EntryHeader.Length);
                if (RoomProbe.Read(stream, 1, watch, limit)[0] != 0xA5)
                {
                    if (resume) throw new InvalidDataException("分发入口未就绪。");
                    throw new IOException("分发入口未就绪。");
                }
                var tls = server.Protect(stream, RoomProbe.Remaining(watch, limit), stage);
                ViaEntry = true;
                return tls;
            }
            catch (Exception error) when (!resume && (error is SocketException || error is AuthenticationException ||
                                          error is TimeoutException || error is IOException))
            {
                socket.Close();
            }
        }
        socket = new TcpClient(AddressFamily.InterNetwork);
        return connect(socket, server, RoomProbe.Remaining(watch, timeout), stage);
    }

    // Only used around transport I/O, never around local file writes or UI callbacks.
    static bool Interrupted(Exception error)
    {
        bool interrupted = error is IOException || error is TimeoutException;
        for (var cause = error; cause != null; cause = cause.InnerException)
        {
            if (cause is AuthenticationException || cause is InvalidDataException) return false;
            if (cause is SocketException socket)
            {
                // Socket setup failures (permissions, invalid arguments, local
                // resource exhaustion) do not indicate a broken transfer.
                switch (socket.SocketErrorCode)
                {
                    case SocketError.ConnectionAborted:
                    case SocketError.ConnectionReset:
                    case SocketError.ConnectionRefused:
                    case SocketError.TimedOut:
                    case SocketError.NetworkDown:
                    case SocketError.NetworkReset:
                    case SocketError.NetworkUnreachable:
                    case SocketError.HostDown:
                    case SocketError.HostUnreachable:
                    case SocketError.NotConnected:
                    case SocketError.Shutdown:
                        interrupted = true;
                        break;
                    default: return false;
                }
            }
        }
        return interrupted;
    }

    // False requests a bounded RESUME of an already confirmed claim. Never
    // replay CHECK, CLAIM or RELEASE, even when their reply is lost.
    bool Exchange(Operation operation, Download download = null)
    {
        var watch = Stopwatch.StartNew();
        string stage = "TCP 连接";
        int timeout = operation == Operation.Release ? 3000 : 15000;
        if (download != null) timeout = Math.Min(timeout, RoomProbe.Remaining(download.Clock, ClaimMs));
        bool resume = operation == Operation.Resume;
        bool canRetry = download != null && download.Resumes < MaxResumes;
        // Only RESUME is idempotent before a complete reply and digest.
        bool resumeRequest = resume;
        TcpClient socket = null;
        try
        {
            using var stream = Open(ref socket, watch, timeout, s => stage = s, resume);
            stage = "发送房间请求";
            byte[] secret = RoomPassword.Encode(password), request = null;
            try
            {
                // <B8s16sH>, UTF-8 password and optional <Bii>. Write one
                // TLS record instead of flushing each short field separately.
                request = new byte[27 + secret.Length + (resume ? 9 : 0)];
                using var bytes = new MemoryStream(request, true);
                using var writer = new BinaryWriter(bytes, Encoding.UTF8, true);
                writer.Write((byte)operation);
                writer.Write(Encoding.ASCII.GetBytes(room));
                writer.Write(client.ToByteArray());
                writer.Write((ushort)secret.Length);
                writer.Write(secret);
                if (resume)
                {
                    writer.Write((byte)slot);
                    writer.Write(download.Length);
                    writer.Write(download.Received);
                }
                writer.Flush();
                stream.WriteTimeout = RoomProbe.Remaining(watch, timeout);
                stream.Write(request, 0, request.Length);
            }
            finally
            {
                Array.Clear(secret, 0, secret.Length);
                if (request != null) Array.Clear(request, 0, request.Length);
            }

            stage = "等待房间确认";
            if (!resume) reserved = operation == Operation.Claim;
            byte[] reply = RoomProbe.Read(stream, 6, watch, timeout);
            int length = BitConverter.ToInt32(reply, 2);
            if (reply[0] != 0)
            {
                if (!resume) reserved = false;
                else if (reply[0] == 5 && reply[1] == 0 && length == 0 && canRetry)
                    return false; // The previous sender is still retiring.
                switch (reply[0])
                {
                    case 1: throw new InvalidDataException("房间号或密码错误，请向房主确认。");
                    case 2: throw new InvalidDataException("暂无空位。断线会保留席位，原玩家请用“重返上局”。");
                    case 3: throw new InvalidDataException("此席位已使用或房间已停止入场。断线后请用“重返上局”。");
                    case 4: throw new InvalidDataException("请求过于频繁，请稍后重试。");
                    case 5: throw new InvalidDataException("房间暂时无法处理请求，请稍后重试。");
                    default: throw new InvalidDataException("无法识别房间响应，请检查客户端版本。");
                }
            }
            if (download == null)
            {
                if (reply[1] != 0 || length != 0) throw new InvalidDataException("房间确认信息无效。");
                return true;
            }
            if (resume)
            {
                if (slot != reply[1] || length != download.Length)
                    throw new InvalidDataException("续传席位或文件大小已变化，请重新加入。");
                stage = "接收续传文件校验值";
                byte[] digest = RoomProbe.Read(stream, 32, watch, timeout);
                if (download.Digest != null && !RoomProbe.Matches(download.Digest, digest))
                    throw new InvalidDataException("续传文件校验值已变化，请重新加入。");
                download.Digest = digest;
                resumeRequest = false;
            }
            else
            {
                slot = reply[1];
                if (slot < 2 || slot > 6 || length <= 0 || length > 257 * MiB)
                    throw new InvalidDataException("服务器返回的席位号或文件大小无效。");
                download.Length = length;
            }

            stage = resume ? "续传本局数据" : "下载本局数据";
            byte[] buffer = download.Buffer;
            int percent = -1;
            while (download.Received < length)
            {
                stream.ReadTimeout = Math.Min(15000, RoomProbe.Remaining(download.Clock, ClaimMs));
                int count;
                try
                {
                    count = stream.Read(buffer, 0, Math.Min(buffer.Length, length - download.Received));
                    if (count == 0) throw new EndOfStreamException();
                }
                catch (Exception error) when (canRetry && Interrupted(error)) { return false; }
                download.File.Write(buffer, 0, count);
                download.Received += count;
                if (percent == download.Percent) continue;
                percent = download.Percent;
                download.Progress(resume
                    ? $"席位 {slot} 第 {download.Resumes} 次续传，已通过{EntryName}下载 {percent}%…"
                    : $"已分配席位 {slot}，正在通过{EntryName}下载本局数据 {percent}%…");
            }
            return true;
        }
        catch (Exception error) when (resumeRequest && canRetry && Interrupted(error)) { return false; }
        catch (Exception error) when (error is SocketException || error is AuthenticationException ||
                                      error is TimeoutException || error is IOException)
        {
            throw RoomProbe.ConnectionError("房间号加入", stage, watch.ElapsedMilliseconds, error);
        }
        finally { socket?.Close(); }
    }

    internal void Complete() => reserved = false;

    public void Dispose()
    {
        if (!reserved) return;
        reserved = false;
        // Keep the original launch/preflight error. If the server is offline,
        // its lease expiry and the same window's client ID cover retries.
        try { Exchange(Operation.Release); }
        catch (Exception error) when (error is IOException || error is TimeoutException || error is InvalidDataException) { }
    }
}
