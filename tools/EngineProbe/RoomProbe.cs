using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

// Shared by the standalone Windows launcher and the diagnostic Mod (net48).
// No game assemblies or launcher state are needed for a preflight.
namespace TABMP.MP
{
    // The launcher can use either a private seat or a pinned room server.
    // The game itself accepts only a seat, never the public server config.
    internal sealed class PublicRoom
    {
        internal const int MaxBytes = 352;
        internal readonly IPAddress Address;
        internal readonly int Port;
        internal readonly PublicRoom Edge;
        internal readonly IPAddress Overlay;
        readonly string fingerprint;
        readonly byte[] pass;

        PublicRoom(IPAddress address, int port, string fingerprint, byte[] pass, PublicRoom edge = null,
                   IPAddress overlay = null)
        {
            Address = address;
            Port = port;
            this.fingerprint = fingerprint;
            this.pass = pass;
            Edge = edge;
            Overlay = overlay;
        }

        static bool PublicIPv4(IPAddress address)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork) return false;
            byte[] ip = address.GetAddressBytes();
            int a = ip[0], b = ip[1], c = ip[2];
            return a != 0 && a != 10 && a != 127 && a < 224 &&
                !(a == 100 && b >= 64 && b <= 127) &&
                !(a == 169 && b == 254) &&
                !(a == 172 && b >= 16 && b <= 31) &&
                !(a == 192 && (b == 168 || (b == 0 && (c == 0 || c == 2)) || (b == 88 && c == 99))) &&
                !(a == 198 && (b == 18 || b == 19 || (b == 51 && c == 100))) &&
                !(a == 203 && b == 0 && c == 113);
        }

        internal static PublicRoom Parse(byte[] data) => Parse(data, false);
        internal static PublicRoom ParseServer(byte[] data) => Parse(data, true);

        internal bool SameEndpoint(PublicRoom other) => other != null && Address.Equals(other.Address) &&
            Port == other.Port && fingerprint == other.fingerprint;

        // A manual ZIP can carry the same primary endpoint as before, but
        // only a seat fetched from the host or pinned room server may add
        // routes to the player's private overlay network.
        internal byte[] DirectTicket() => Encoding.ASCII.GetBytes(
            "TABMP-PUBLIC-1\n" + Address + "\n" + Port.ToString(CultureInfo.InvariantCulture) +
            "\n" + fingerprint + "\n" + Convert.ToBase64String(pass) + "\n");

        static PublicRoom Parse(byte[] data, bool server)
        {
            string invalid = server ? "云端服务器配置无效，请重新获取完整安装包。" : "公网房间信息无效，请向房主重新获取席位包。";
            if (data == null || data.Length > MaxBytes) throw new InvalidDataException(invalid);
            foreach (byte b in data)
                if (b != 10 && (b < 33 || b > 126)) throw new InvalidDataException(invalid);
            string[] lines = Encoding.ASCII.GetString(data).Split('\n');
            bool distributed = !server && lines[0] == "TABMP-PUBLIC-2";
            if (lines.Length != (distributed ? 11 : server ? 5 : 6) || lines[lines.Length - 1] != "" ||
                (!distributed && lines[0] != (server ? "TABMP-SERVER-1" : "TABMP-PUBLIC-1")))
                throw new InvalidDataException(invalid);

            IPAddress AddressOf(string value, bool overlay = false)
            {
                if (!IPAddress.TryParse(value, out var ip) || ip.ToString() != value ||
                    (overlay ? !RoomProbe.Allowed(ip) || ip.Equals(IPAddress.Loopback) : !PublicIPv4(ip)))
                    throw new InvalidDataException(invalid);
                return ip;
            }
            int PortOf(string value)
            {
                if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int number) ||
                    number < 1 || number > 65535 || number.ToString(CultureInfo.InvariantCulture) != value)
                    throw new InvalidDataException(invalid);
                return number;
            }
            string Pin(string value)
            {
                if (value.Length != 64) throw new InvalidDataException(invalid);
                foreach (char ch in value)
                    if (!(ch >= '0' && ch <= '9') && !(ch >= 'A' && ch <= 'F')) throw new InvalidDataException(invalid);
                return value;
            }
            byte[] Token(string value)
            {
                byte[] bytes;
                try { bytes = Convert.FromBase64String(value); }
                catch (FormatException) { throw new InvalidDataException(invalid); }
                if (bytes.Length != 32 || Convert.ToBase64String(bytes) != value) throw new InvalidDataException(invalid);
                return bytes;
            }

            var address = AddressOf(lines[1]);
            int port = PortOf(lines[2]);
            string pin = Pin(lines[3]);
            if (server)
            {
                // Select the invitation protocol in the public gateway's fixed-size preamble.
                var marker = Encoding.ASCII.GetBytes("TABMP-INVITE-1".PadRight(32, '\0'));
                return new PublicRoom(address, port, pin, marker);
            }
            byte[] pass = Token(lines[4]);
            if (!distributed) return new PublicRoom(address, port, pin, pass);
            var edge = new PublicRoom(AddressOf(lines[5]), PortOf(lines[7]), Pin(lines[8]), Token(lines[9]),
                                      overlay: AddressOf(lines[6], true));
            if (edge.fingerprint == pin || RoomProbe.Matches(edge.pass, pass))
                throw new InvalidDataException(invalid);
            return new PublicRoom(address, port, pin, pass, edge);
        }

        bool Pinned(object sender, X509Certificate certificate, X509Chain chain, SslPolicyErrors errors)
        {
            // Trust this room's leaf certificate in place of the platform CA
            // chain only. Keep the name and validity checks on every handshake.
            if (certificate == null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0) return false;
            using (var leaf = new X509Certificate2(certificate))
            using (var sha = SHA256.Create())
            {
                DateTime now = DateTime.UtcNow;
                if (now < leaf.NotBefore.ToUniversalTime() || now > leaf.NotAfter.ToUniversalTime()) return false;
                return BitConverter.ToString(sha.ComputeHash(leaf.RawData)).Replace("-", "") == fingerprint;
            }
        }

        // Only EOF at the distribution ACK can indicate a stale gateway.
        // An EOF during TLS or an inner room exchange is not this signal.
        internal sealed class EdgeAckEofException : EndOfStreamException { }

        internal SslStream Protect(NetworkStream stream, int timeoutMs, Action<string> stage = null,
                                   Action<byte[]> grant = null, byte[] attach = null)
        {
            bool repair = grant != null || attach != null;
            if (repair && (Overlay == null || attach != null && (attach.Length != 32 || grant != null)))
                throw new InvalidOperationException("Invalid distribution mode");
            var watch = Stopwatch.StartNew();
            var tls = new SslStream(stream, false, Pinned);
            try
            {
                stage?.Invoke("TLS 握手");
                var handshake = tls.AuthenticateAsClientAsync("tabmp-room", null, SslProtocols.Tls12, false);
                RoomProbe.WaitFor(handshake, RoomProbe.Remaining(watch, timeoutMs), "公网房间 TLS 握手超时。");
                stage?.Invoke("发送公网通行凭证");
                tls.WriteTimeout = RoomProbe.Remaining(watch, timeoutMs);
                if (repair)
                {
                    var hello = new byte[attach == null ? 64 : 96];
                    Encoding.ASCII.GetBytes(attach == null ? "TABMP-REPAIR-MAIN-1" : "TABMP-REPAIR-COPY-1").CopyTo(hello, 0);
                    pass.CopyTo(hello, 32);
                    attach?.CopyTo(hello, 64);
                    tls.Write(hello, 0, hello.Length);
                }
                else tls.Write(pass, 0, pass.Length);
                if (Overlay != null)
                {
                    stage?.Invoke("等候分发节点确认");
                    tls.ReadTimeout = RoomProbe.Remaining(watch, timeoutMs);
                    int ack = tls.ReadByte();
                    if (ack < 0) throw new EdgeAckEofException();
                    if (ack != 0xA5) throw new IOException("分发节点未就绪。");
                    if (grant != null) grant(RoomProbe.Read(tls, 32, watch, timeoutMs));
                }
                return tls;
            }
            catch
            {
                tls.Dispose();
                throw;
            }
        }
    }

    internal static class RoomProbe
    {
        internal const int CheckMagic = 0x03424154, JoinMagic = 0x04424154;
        internal const int ReturnCheckMagic = 0x05424154, ReturnJoinMagic = 0x06424154;
        internal const int HelloSize = 68, NonceSize = 32, MacSize = 32;
        internal const int MinLoadMs = 30000;
        internal enum Step : byte { Challenge = 1, Client = 2, Result = 3, Recovery = 4 }
        internal enum Status
        {
            Ready, Occupied, Expired, TooLate, Version, Parameters, LobbyReturn, Releasing,
            LateJoin, Guest, GuestLobbyReturn
        }
        internal const int RecoveryGraceMs = 12000;
        internal const string NativeResumeDeclined = "自动重连未通过验证。";
        internal const string ReturnHint = "房主可在管理窗口点击“重返房间”，队友可在加入窗口点击“重返上局”。";
        const string ResumeError = NativeResumeDeclined + "如果房间仍在运行且本机保留了回席资料，" + ReturnHint;
        sealed class SeatReleasing : Exception { }

        internal static bool ValidLimit(long ticks) => ticks == 0 || (ticks >= 240 && ticks <= 100000);

        internal static bool Allowed(IPAddress address)
        {
            if (address == null || address.AddressFamily != AddressFamily.InterNetwork) return false;
            byte[] bytes = address.GetAddressBytes();
            return address.Equals(IPAddress.Loopback) ||
                   (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127);
        }

        internal static byte[] Nonce()
        {
            var bytes = new byte[NonceSize];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
            return bytes;
        }

        // Both nonces, the operation, seat, room settings and client MVID
        // are bound to all three messages. Only a game join has a world.
        internal static byte[] Mac(Guid ticket, Step step, byte[] hello, byte[] challenge,
                                   ulong seed, byte[] world, Status result = Status.Ready)
        {
            using (var key = new HMACSHA256(ticket.ToByteArray()))
            using (var data = new MemoryStream())
            using (var writer = new BinaryWriter(data))
            {
                writer.Write((byte)step);
                writer.Write(hello);
                writer.Write(challenge);
                writer.Write(seed);
                if (world != null) writer.Write(world);
                writer.Write((int)result);
                return key.ComputeHash(data.ToArray());
            }
        }

        // Keep a separate, per-admission key in memory only. A second game
        // presenting the original seat ZIP cannot replace a running player.
        internal static Guid RecoveryKey(Guid token, byte[] hello, byte[] nonce, ulong seed, byte[] world)
        {
            byte[] material = Mac(token, Step.Recovery, hello, nonce, seed, world);
            byte[] key = new byte[16];
            Buffer.BlockCopy(material, 0, key, 0, key.Length);
            Array.Clear(material, 0, material.Length);
            return new Guid(key);
        }

        // CryptographicOperations.FixedTimeEquals is unavailable on net48.
        internal static bool Matches(byte[] a, byte[] b)
        {
            if (a.Length != MacSize || b.Length != MacSize) return false;
            int different = 0;
            for (int i = 0; i < MacSize; i++) different |= a[i] ^ b[i];
            return different == 0;
        }

        internal static int Remaining(Stopwatch watch, int timeoutMs)
        {
            long left = timeoutMs - watch.ElapsedMilliseconds;
            if (left <= 0) throw new TimeoutException("房间验证超时，请检查连接后重试。");
            return (int)left;
        }

        // A synchronously completed operation can share its task (and its
        // wait handle) with later connections. Let the runtime own the
        // handle and rethrow the original socket or TLS error for the UI.
        internal static void WaitFor(Task operation, int timeoutMs, string message)
        {
            if (!operation.IsCompleted && Task.WaitAny(new[] { operation }, timeoutMs) < 0)
                throw new TimeoutException(message);
            operation.GetAwaiter().GetResult();
        }

        static void Validate(IPAddress address, int port, int timeoutMs, PublicRoom gateway)
        {
            if (timeoutMs <= 0 || port < 1 || port > 65535 ||
                (gateway == null ? !Allowed(address) : !gateway.Address.Equals(address) || gateway.Port != port))
                throw new InvalidDataException("房间地址或端口无效，请检查连接方式和席位包。");
        }

        static Stream Dial(TcpClient socket, IPAddress address, int port, int timeoutMs, PublicRoom gateway,
                           Action<string> stage, Func<TcpClient, IPAddress, int, Task> connect, Action<byte[]> grant = null)
        {
            if (socket == null) throw new ObjectDisposedException(nameof(TcpClient));
            var watch = Stopwatch.StartNew();
            stage?.Invoke("TCP 连接");
            var task = connect == null ? socket.ConnectAsync(address, port) : connect(socket, address, port);
            int available = Remaining(watch, timeoutMs);
            WaitFor(task, gateway?.Overlay == null ? available : Math.Min(700, available),
                    "连接房间超时，请检查网络或隧道。");
            socket.NoDelay = true;
            var stream = socket.GetStream();
            if (gateway == null) return stream;
            return gateway.Protect(stream, Remaining(watch, timeoutMs), stage, grant);
        }

        // Invitation checks, claims and releases always use the original
        // installation's certificate, including when the seat has a relay.
        internal static Stream Connect(TcpClient socket, IPAddress address, int port, int timeoutMs, PublicRoom gateway,
                                       Action<string> stage = null)
        {
            Validate(address, port, timeoutMs, gateway);
            return Dial(socket, address, port, timeoutMs, gateway, stage, null);
        }

        // Only try alternative routes before sending the inner room hello.
        // An authenticated room rejection (or a partially consumed seat)
        // must never be retried as a transport failure on a different route.
        internal static Stream ConnectSeat(ref TcpClient socket, IPAddress address, int port, int timeoutMs,
            PublicRoom gateway, out string route, Action<string> stage = null,
            Func<TcpClient, IPAddress, int, Task> connect = null, bool originFirst = false) =>
            ConnectSeat(ref socket, address, port, timeoutMs, gateway, out route, out _, null, stage, connect, originFirst);

        // Only an automatic reconnect in a live native process passes its
        // previously working edge. Always dial addresses from this ticket.
        internal static Stream ConnectSeat(ref TcpClient socket, IPAddress address, int port, int timeoutMs,
            PublicRoom gateway, out string route, out IPAddress selectedEdge, IPAddress previousEdge = null,
            Action<string> stage = null, Func<TcpClient, IPAddress, int, Task> connect = null, bool originFirst = false,
            Action<byte[]> grant = null)
        {
            Validate(address, port, timeoutMs, gateway);
            selectedEdge = null;
            route = gateway != null ? "公网直连" : IPAddress.Loopback.Equals(address) ? "本机隧道" : "NetBird";
            var edge = gateway?.Edge;
            if (edge == null || (originFirst && timeoutMs < 600))
                return Dial(socket, address, port, timeoutMs, gateway, stage, connect);

            var watch = Stopwatch.StartNew();
            // The opt-in direct attempt receives at most a third of the
            // deadline. Both distribution paths retain their normal budget,
            // even during a three-second automatic reconnect.
            int originMs = originFirst ? Math.Min(timeoutMs, 6000) / 3 : 0;
            int edgeMs = Math.Min(timeoutMs, 7500) * 3 / 5 + originMs;
            var first = edge.Overlay.Equals(previousEdge) ? edge.Overlay : edge.Address;
            var second = first.Equals(edge.Address) ? edge.Overlay : edge.Address;
            const int retryAtMs = 550;
            bool canRetry = first.Equals(previousEdge) && edgeMs >= retryAtMs + 400;
            int index = originFirst ? -1 : 0;
            while (index < 2)
            {
                int left = edgeMs - (int)watch.ElapsedMilliseconds;
                if (left < 200) break;
                var target = index == 0 ? first : second;
                var attempt = Volatile.Read(ref socket);
                try
                {
                    if (index < 0)
                        return Dial(attempt, address, port, originMs, gateway, stage, connect);
                    var stream = Dial(attempt, target, edge.Port, index == 0 ? left / 2 : left, edge, stage, connect, grant);
                    selectedEdge = target;
                    route = target.Equals(edge.Overlay) ? "NetBird 分发" : "公网分发";
                    if (originFirst) route += "（已回退）";
                    return stream;
                }
                catch (Exception ex) when (ex is AuthenticationException || ex is SocketException ||
                                           ex is IOException || ex is TimeoutException)
                {
                    // Legacy gateways can close on the new outer preamble.
                    // Retry the original pinned endpoint once, before the
                    // inner seat hello. Never retry a certificate mismatch here.
                    bool legacy = index >= 0 && grant != null && ex is IOException &&
                                  watch.ElapsedMilliseconds + 250 < edgeMs;
                    if (!legacy && originFirst && index == 1) throw;
                    // The owner may cancel a pending dial by clearing this
                    // field. Never reopen it after cancellation.
                    var next = new TcpClient(AddressFamily.InterNetwork);
                    if (Interlocked.CompareExchange(ref socket, next, attempt) != attempt)
                    {
                        next.Close();
                        throw new ObjectDisposedException(nameof(TcpClient));
                    }
                    attempt.Close();
                    if (legacy) { grant = null; continue; }
                    // A backhaul reconnect can close a listener or retire a
                    // gateway just before it acknowledges the outer preamble.
                    // Give the known route one chance after re-pairing, with
                    // the wait and both dials charged to the same edge budget.
                    if (index == 0 && canRetry && watch.ElapsedMilliseconds < 500 &&
                        (ex is PublicRoom.EdgeAckEofException ||
                         ex is SocketException refused && refused.SocketErrorCode == SocketError.ConnectionRefused))
                    {
                        canRetry = false;
                        stage?.Invoke("等候分发节点恢复");
                        while (true)
                        {
                            if (Volatile.Read(ref socket) != next) throw new ObjectDisposedException(nameof(TcpClient));
                            int wait = retryAtMs - (int)watch.ElapsedMilliseconds;
                            if (wait <= 0) break;
                            Thread.Sleep(Math.Min(25, wait));
                        }
                    }
                    else index++;
                }
            }
            if (originFirst) throw new TimeoutException("直连及分发入口连接超时。");
            route = "公网直连（已回退）";
            return Dial(socket, address, port, Remaining(watch, timeoutMs), gateway, stage, connect);
        }

        // Only emit fixed stage labels and numeric codes. Socket and TLS
        // messages may contain the endpoint, machine name or local paths.
        internal static Exception ConnectionError(string route, string stage, long ms, Exception error)
        {
            string code = error.GetType().Name;
            for (var inner = error; inner != null; inner = inner.InnerException)
            {
                if (inner is SocketException socket)
                {
                    code = socket.SocketErrorCode + " " + socket.ErrorCode;
                    break;
                }
                if (inner is System.ComponentModel.Win32Exception native)
                    code = "Windows 0x" + native.NativeErrorCode.ToString("X8", CultureInfo.InvariantCulture);
            }
            string reason = error is AuthenticationException ? "TLS 验证失败，请核对系统时间及本局席位包" :
                            error is TimeoutException ? "房间验证超时" :
                            error is EndOfStreamException ? "连接提前关闭" : "房间验证中断";
            string message = $"{reason}（{route}，{stage}，{ms} ms，{code}）。";
            if (error is TimeoutException) return new TimeoutException(message, error);
            return new IOException(message, error);
        }

        internal static string Check(IPAddress address, int port, Guid token, int slot, int players,
                                     int ticks, Guid module, int timeoutMs, PublicRoom gateway = null,
                                     bool returning = false, Action onReleasing = null, bool originFirst = false)
        {
            // A process can restart faster than the previous transport's recovery window.
            // Only a signed response for this exact return check can trigger another try.
            // Each attempt releases its socket first, including the public TLS bridge.
            Stopwatch waiting = null;
            const int retryMs = 1500;
            for (;;)
            {
                try
                {
                    int budget = waiting == null ? timeoutMs :
                        Math.Min(timeoutMs, Remaining(waiting, RecoveryGraceMs + retryMs + timeoutMs));
                    return CheckOnce(address, port, token, slot, players, ticks, module, budget, gateway, returning, originFirst);
                }
                catch (SeatReleasing)
                {
                    if (onReleasing == null || (waiting != null && waiting.ElapsedMilliseconds >= RecoveryGraceMs))
                        throw new InvalidDataException("上一次连接仍在恢复。请稍后重试。");
                    if (waiting == null)
                    {
                        waiting = Stopwatch.StartNew();
                        onReleasing();
                    }
                    System.Threading.Thread.Sleep(retryMs);
                }
            }
        }

        static string CheckOnce(IPAddress address, int port, Guid token, int slot, int players,
                                int ticks, Guid module, int timeoutMs, PublicRoom gateway, bool returning, bool originFirst)
        {
            var watch = Stopwatch.StartNew();
            string route = gateway != null ? "公网直连" : IPAddress.Loopback.Equals(address) ? "本机隧道" : "NetBird";
            string stage = "TCP 连接";
            Action<string> at = label => stage = label;
            var socket = new TcpClient(AddressFamily.InterNetwork);
            try
            {
                using (var stream = ConnectSeat(ref socket, address, port, timeoutMs, gateway, out route, at,
                                               originFirst: originFirst))
                {
                    Authenticate(stream, token, slot, players, ticks, module, 0, null, Remaining(watch, timeoutMs), at,
                        returning: returning);
                    stage = "预检结束";
                    return route;
                }
            }
            catch (Exception ex) when (ex is AuthenticationException || ex is SocketException ||
                                        ex is IOException || ex is TimeoutException)
            {
                throw ConnectionError(route, stage, watch.ElapsedMilliseconds, ex);
            }
            finally { socket.Close(); }
        }

        internal static byte[] Read(Stream stream, int count, Stopwatch watch, int timeoutMs)
        {
            var result = new byte[count];
            int offset = 0;
            while (offset < count)
            {
                stream.ReadTimeout = Remaining(watch, timeoutMs);
                int read = stream.Read(result, offset, count - offset);
                if (read == 0) throw new EndOfStreamException();
                offset += read;
            }
            return result;
        }

        internal static Guid Authenticate(Stream stream, Guid token, int slot, int players, long ticks,
                                          Guid module, ulong seed, byte[] world, int timeoutMs,
                                          Action<string> stage = null, bool returning = false, Action lobbyReturn = null,
                                          bool nativeResume = false, Action lateJoin = null, Action releasable = null)
        {
            if (token == Guid.Empty || module == Guid.Empty || players < 1 || players > 6 ||
                slot < 1 || slot > players || !ValidLimit(ticks) || (world != null && world.Length != 32))
                throw new InvalidDataException("席位参数无效，请重新获取席位包。");
            var watch = Stopwatch.StartNew();
            byte[] hello;
            using (var bytes = new MemoryStream())
            using (var writer = new BinaryWriter(bytes))
            {
                writer.Write(returning ? (world == null ? ReturnCheckMagic : ReturnJoinMagic) :
                                          (world == null ? CheckMagic : JoinMagic));
                writer.Write(slot);
                writer.Write(players);
                writer.Write(ticks);
                writer.Write(module.ToByteArray());
                writer.Write(Nonce());
                hello = bytes.ToArray();
            }
            stage?.Invoke("发送房间预检");
            stream.WriteTimeout = Remaining(watch, timeoutMs);
            stream.Write(hello, 0, hello.Length);
            stage?.Invoke("等候房间应答");
            byte[] nonce = Read(stream, NonceSize, watch, timeoutMs);
            stage?.Invoke("接收房间签名");
            byte[] server = Read(stream, MacSize, watch, timeoutMs);
            // Once the old stream expires the authority may require a full
            // return. A failed challenge alone cannot tell us why it changed.
            if (!Matches(server, Mac(token, Step.Challenge, hello, nonce, seed, world)))
                throw new InvalidDataException(nativeResume ? ResumeError :
                    "房间验证失败，请核对房间密码、服务地址、席位包和版本。");
            byte[] proof = Mac(token, Step.Client, hello, nonce, seed, world);
            stage?.Invoke("发送席位验证");
            stream.WriteTimeout = Remaining(watch, timeoutMs);
            stream.Write(proof, 0, proof.Length);
            stage?.Invoke("等候席位结果");
            var result = (Status)BitConverter.ToInt32(Read(stream, 4, watch, timeoutMs), 0);
            stage?.Invoke("接收席位确认");
            byte[] confirmation = Read(stream, MacSize, watch, timeoutMs);
            if (!Matches(confirmation, Mac(token, Step.Result, hello, nonce, seed, world, result)))
                throw new InvalidDataException("无法验证房间确认消息。");
            switch (result)
            {
                // Only the signed game result can select a checkpoint in place
                // of tick zero, or enable a guest's explicit seat release.
                case Status.LateJoin when slot > 1 && !returning && !nativeResume && world != null && lateJoin != null:
                    lateJoin();
                    releasable?.Invoke();
                    return RecoveryKey(token, hello, nonce, seed, world);
                case Status.Guest when slot > 1 && !nativeResume && world != null:
                    releasable?.Invoke();
                    return RecoveryKey(token, hello, nonce, seed, world);
                case Status.GuestLobbyReturn when slot > 1 && returning && world != null && lobbyReturn != null:
                    lobbyReturn();
                    releasable?.Invoke();
                    return RecoveryKey(token, hello, nonce, seed, world);
                case Status.Releasing when returning && world == null:
                    throw new SeatReleasing();
                case Status.LobbyReturn when returning && world != null && lobbyReturn != null:
                    lobbyReturn();
                    return RecoveryKey(token, hello, nonce, seed, world);
                case Status.Ready: return world == null ? Guid.Empty : RecoveryKey(token, hello, nonce, seed, world);
                case Status.Occupied: throw new InvalidDataException(nativeResume ? ResumeError :
                    "该席位已被使用，请向房主索取其他席位。");
                case Status.Expired: throw new InvalidDataException("房间入场时间已过，请房主重新开房。");
                case Status.TooLate: throw new InvalidDataException("入场剩余时间不足 30 秒，可能来不及载入，请房主重新开房。");
                case Status.Version: throw new InvalidDataException("客户端与房间的 Mod 版本不同，请让所有人使用与服务器配套的同一份整合包。");
                case Status.Parameters: throw new InvalidDataException("席位包的人数或模拟帧数与房间不符。");
                default: throw new InvalidDataException("未知的房间验证结果。");
            }
        }
    }
}
