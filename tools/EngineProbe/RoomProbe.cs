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
using System.Threading.Tasks;

// Shared by the standalone Windows launcher and the diagnostic Mod (net48).
// No game assemblies or launcher state are needed for a preflight.
namespace TABMP.MP
{
    // The launcher can use either a private seat or a pinned room server.
    // The game itself accepts only a seat, never the public server config.
    internal sealed class PublicRoom
    {
        internal const int MaxBytes = 160;
        internal readonly IPAddress Address;
        internal readonly int Port;
        readonly string fingerprint;
        readonly byte[] pass;

        PublicRoom(IPAddress address, int port, string fingerprint, byte[] pass)
        {
            Address = address;
            Port = port;
            this.fingerprint = fingerprint;
            this.pass = pass;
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

        static PublicRoom Parse(byte[] data, bool server)
        {
            string invalid = server ? "云端服务器配置无效，请重新获取完整安装包。" : "公网房间信息无效，请向房主重新获取席位包。";
            if (data == null || data.Length > MaxBytes) throw new InvalidDataException(invalid);
            foreach (byte b in data)
                if (b != 10 && (b < 33 || b > 126)) throw new InvalidDataException(invalid);
            string[] lines = Encoding.ASCII.GetString(data).Split('\n');
            if (lines.Length != (server ? 5 : 6) || lines[0] != (server ? "TABMP-SERVER-1" : "TABMP-PUBLIC-1") ||
                lines[lines.Length - 1] != "" ||
                !IPAddress.TryParse(lines[1], out var address) || address.ToString() != lines[1] || !PublicIPv4(address) ||
                !int.TryParse(lines[2], NumberStyles.None, CultureInfo.InvariantCulture, out int port) ||
                port < 1 || port > 65535 || port.ToString(CultureInfo.InvariantCulture) != lines[2] ||
                lines[3].Length != 64 || (!server && lines[4].Length != 44))
                throw new InvalidDataException(invalid);
            foreach (char ch in lines[3])
                if (!(ch >= '0' && ch <= '9') && !(ch >= 'A' && ch <= 'F')) throw new InvalidDataException(invalid);
            if (server)
            {
                // Select the invitation protocol in the public gateway's fixed-size preamble.
                var marker = Encoding.ASCII.GetBytes("TABMP-INVITE-1".PadRight(32, '\0'));
                return new PublicRoom(address, port, lines[3], marker);
            }
            byte[] pass;
            try { pass = Convert.FromBase64String(lines[4]); }
            catch (FormatException) { throw new InvalidDataException(invalid); }
            if (pass.Length != 32 || Convert.ToBase64String(pass) != lines[4]) throw new InvalidDataException(invalid);
            return new PublicRoom(address, port, lines[3], pass);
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

        internal SslStream Protect(NetworkStream stream, int timeoutMs, Action<string> stage = null)
        {
            var watch = Stopwatch.StartNew();
            var tls = new SslStream(stream, false, Pinned);
            try
            {
                stage?.Invoke("TLS 握手");
                var handshake = tls.AuthenticateAsClientAsync("tabmp-room", null, SslProtocols.Tls12, false);
                RoomProbe.WaitFor(handshake, RoomProbe.Remaining(watch, timeoutMs), "公网房间 TLS 握手超时。");
                stage?.Invoke("发送公网通行凭证");
                tls.WriteTimeout = RoomProbe.Remaining(watch, timeoutMs);
                tls.Write(pass, 0, pass.Length);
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
        internal const int HelloSize = 68, NonceSize = 32, MacSize = 32;
        internal const int MinLoadMs = 30000;
        internal enum Step : byte { Challenge = 1, Client = 2, Result = 3, Recovery = 4 }
        internal enum Status { Ready, Occupied, Expired, TooLate, Version, Parameters }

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

        internal static Stream Connect(TcpClient socket, IPAddress address, int port, int timeoutMs, PublicRoom gateway,
                                       Action<string> stage = null)
        {
            if (timeoutMs <= 0 || port < 1 || port > 65535 ||
                (gateway == null ? !Allowed(address) : !gateway.Address.Equals(address) || gateway.Port != port))
                throw new InvalidDataException("房间地址或端口无效，请检查连接方式和席位包。");
            var watch = Stopwatch.StartNew();
            var connect = socket.ConnectAsync(address, port);
            WaitFor(connect, Remaining(watch, timeoutMs), "连接房间超时，请检查网络或隧道。");
            socket.NoDelay = true;
            var stream = socket.GetStream();
            if (gateway == null) return stream;
            return gateway.Protect(stream, Remaining(watch, timeoutMs), stage);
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

        internal static void Check(IPAddress address, int port, Guid token, int slot, int players,
                                   int ticks, Guid module, int timeoutMs, PublicRoom gateway = null)
        {
            var watch = Stopwatch.StartNew();
            string route = gateway != null ? "公网直连" : IPAddress.Loopback.Equals(address) ? "本机隧道" : "NetBird";
            string stage = "TCP 连接";
            Action<string> at = label => stage = label;
            using (var socket = new TcpClient(AddressFamily.InterNetwork))
            {
                try
                {
                    using (var stream = Connect(socket, address, port, timeoutMs, gateway, at))
                    {
                        Authenticate(stream, token, slot, players, ticks, module, 0, null, Remaining(watch, timeoutMs), at);
                        stage = "预检结束";
                    }
                }
                catch (Exception ex) when (ex is AuthenticationException || ex is SocketException ||
                                            ex is IOException || ex is TimeoutException)
                {
                    throw ConnectionError(route, stage, watch.ElapsedMilliseconds, ex);
                }
            }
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
                                          Action<string> stage = null)
        {
            if (token == Guid.Empty || module == Guid.Empty || players < 1 || players > 6 ||
                slot < 1 || slot > players || !ValidLimit(ticks) || (world != null && world.Length != 32))
                throw new InvalidDataException("席位参数无效，请重新获取席位包。");
            var watch = Stopwatch.StartNew();
            byte[] hello;
            using (var bytes = new MemoryStream())
            using (var writer = new BinaryWriter(bytes))
            {
                writer.Write(world == null ? CheckMagic : JoinMagic);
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
            if (!Matches(server, Mac(token, Step.Challenge, hello, nonce, seed, world)))
                throw new InvalidDataException("房间验证失败，请核对房间密码、服务地址、席位包和版本。");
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
                case Status.Ready: return world == null ? Guid.Empty : RecoveryKey(token, hello, nonce, seed, world);
                case Status.Occupied: throw new InvalidDataException("该席位已被使用，请向房主索取其他席位。");
                case Status.Expired: throw new InvalidDataException("房间入场时间已过，请房主重新开房。");
                case Status.TooLate: throw new InvalidDataException("入场剩余时间不足 30 秒，可能来不及载入，请房主重新开房。");
                case Status.Version: throw new InvalidDataException("客户端与房间的 Mod 版本不同，请使用同一份实验包。");
                case Status.Parameters: throw new InvalidDataException("席位包的人数或模拟帧数与房间不符。");
                default: throw new InvalidDataException("未知的房间验证结果。");
            }
        }
    }
}
