using System;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.RegularExpressions;
using TABMP.MP;

// The public launcher only obtains seats for guests. Seat 1 and the SSH
// controls stay with the host. Dispose releases a failed join if possible.
internal sealed class RoomInvite : IDisposable
{
    enum Operation : byte { Check = 1, Claim = 2, Release = 3 }
    const int MiB = 1024 * 1024;
    static readonly PublicRoom DefaultServer = LoadServer();
    internal static bool Configured => DefaultServer != null;
    internal delegate Stream OpenConnection(TcpClient socket, PublicRoom endpoint, int timeout, Action<string> stage);
    readonly OpenConnection connect;
    readonly PublicRoom server;
    readonly string room, password;
    readonly Guid client;
    bool reserved;
    int slot;

    static PublicRoom LoadServer()
    {
        try
        {
            using var file = File.OpenRead(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "RoomServer.txt"));
            if (file.Length > PublicRoom.MaxBytes) return null;
            using var reader = new BinaryReader(file);
            return PublicRoom.ParseServer(reader.ReadBytes((int)file.Length));
        }
        catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
                                      error is InvalidDataException) { return null; }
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
        : this(room, password, client, DefaultServer, (socket, endpoint, timeout, stage) =>
            RoomProbe.Connect(socket, endpoint.Address, endpoint.Port, timeout, endpoint, stage)) { }

    internal RoomInvite(string room, string password, Guid client, PublicRoom server, OpenConnection connect)
    {
        Validate(room, password);
        if (client == Guid.Empty) throw new InvalidDataException("无效的客户端编号。");
        this.server = server ?? throw new InvalidDataException("找不到有效的 RoomServer.txt，请使用包含服务器配置的安装包。");
        this.connect = connect;
        this.room = room;
        this.password = password;
        this.client = client;
    }

    internal void Check() => Exchange(Operation.Check, null, null);

    internal FileStream Claim(Action<string> progress)
    {
        progress("正在通过加密连接领取队友席位…");
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose);
        try
        {
            Exchange(Operation.Claim, file, progress);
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

    void Exchange(Operation operation, Stream output, Action<string> progress)
    {
        var watch = Stopwatch.StartNew();
        string stage = "TCP 连接";
        int timeout = operation == Operation.Release ? 3000 : 15000;
        try
        {
            using var socket = new TcpClient(AddressFamily.InterNetwork);
            using var stream = connect(socket, server, timeout, s => stage = s);
            stage = "发送房间请求";
            byte[] secret = RoomPassword.Encode(password);
            try
            {
                // Little-endian <B8s16sH> followed by the raw UTF-8 password.
                stream.WriteTimeout = RoomProbe.Remaining(watch, timeout);
                using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
                writer.Write((byte)operation);
                writer.Write(Encoding.ASCII.GetBytes(room));
                writer.Write(client.ToByteArray());
                writer.Write((ushort)secret.Length);
                writer.Write(secret);
            }
            finally { Array.Clear(secret, 0, secret.Length); }

            stage = "等待房间确认";
            reserved = operation == Operation.Claim;
            byte[] reply = RoomProbe.Read(stream, 6, watch, timeout);
            if (reply[0] != 0)
            {
                reserved = false;
                switch (reply[0])
                {
                    case 1: throw new InvalidDataException("房间号或密码错误，请向房主确认。");
                    case 2: throw new InvalidDataException("房间已满，暂无可用席位。");
                    case 3: throw new InvalidDataException("房间已停止入场，请联系房主。");
                    case 4: throw new InvalidDataException("请求过于频繁，请稍后重试。");
                    case 5: throw new InvalidDataException("房间暂时无法处理请求，请稍后重试。");
                    default: throw new InvalidDataException("无法识别房间响应，请检查客户端版本。");
                }
            }
            int length = BitConverter.ToInt32(reply, 2);
            if (operation != Operation.Claim)
            {
                if (reply[1] != 0 || length != 0) throw new InvalidDataException("房间确认信息无效。");
                return;
            }
            slot = reply[1];
            if (slot < 2 || slot > 6 || length <= 0 || length > 257 * MiB)
                throw new InvalidDataException("服务器返回的席位号或文件大小无效。");

            stage = "下载本局数据";
            byte[] buffer = new byte[65536];
            int received = 0, percent = -1;
            while (received < length)
            {
                stream.ReadTimeout = Math.Min(15000, RoomProbe.Remaining(watch, 180000));
                int count = stream.Read(buffer, 0, Math.Min(buffer.Length, length - received));
                if (count == 0) throw new EndOfStreamException();
                output.Write(buffer, 0, count);
                received += count;
                int current = (int)(100L * received / length);
                if (current != percent) progress($"已分配席位 {slot}，正在下载本局数据 {current}%…");
                percent = current;
            }
        }
        catch (Exception error) when (error is SocketException || error is AuthenticationException ||
                                      error is TimeoutException || error is IOException)
        {
            throw RoomProbe.ConnectionError("房间号加入", stage, watch.ElapsedMilliseconds, error);
        }
    }

    internal void Complete() => reserved = false;

    public void Dispose()
    {
        if (!reserved) return;
        reserved = false;
        // Keep the original launch/preflight error. If the server is offline,
        // its lease expiry and the same window's client ID cover retries.
        try { Exchange(Operation.Release, null, null); }
        catch (Exception error) when (error is IOException || error is TimeoutException || error is InvalidDataException) { }
    }
}
