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

// Shared by the standalone Windows launcher and the diagnostic Mod (net48).
// No game assemblies or launcher state are needed for a preflight.
namespace TABMP.MP
{
    // A public endpoint and its trust anchor always come from the same
    // explicitly selected, privately distributed seat archive.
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

        internal static PublicRoom Parse(byte[] data)
        {
            const string invalid = "公网房间信息无效，请向房主重新获取席位包。";
            if (data == null || data.Length > MaxBytes) throw new InvalidDataException(invalid);
            foreach (byte b in data)
                if (b != 10 && (b < 33 || b > 126)) throw new InvalidDataException(invalid);
            string[] lines = Encoding.ASCII.GetString(data).Split('\n');
            if (lines.Length != 6 || lines[0] != "TABMP-PUBLIC-1" || lines[5] != "" ||
                !IPAddress.TryParse(lines[1], out var address) || address.ToString() != lines[1] || !PublicIPv4(address) ||
                !int.TryParse(lines[2], NumberStyles.None, CultureInfo.InvariantCulture, out int port) ||
                port < 1 || port > 65535 || port.ToString(CultureInfo.InvariantCulture) != lines[2] ||
                lines[3].Length != 64 || lines[4].Length != 44)
                throw new InvalidDataException(invalid);
            foreach (char ch in lines[3])
                if (!(ch >= '0' && ch <= '9') && !(ch >= 'A' && ch <= 'F')) throw new InvalidDataException(invalid);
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

        internal SslStream Protect(NetworkStream stream, int timeoutMs)
        {
            var watch = Stopwatch.StartNew();
            var tls = new SslStream(stream, false, Pinned);
            try
            {
                var handshake = tls.BeginAuthenticateAsClient("tabmp-room", null, SslProtocols.Tls12, false, null, null);
                using (var wait = handshake.AsyncWaitHandle)
                    if (!wait.WaitOne(RoomProbe.Remaining(watch, timeoutMs)))
                        throw new TimeoutException("公网房间 TLS 握手超时。");
                tls.EndAuthenticateAsClient(handshake);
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
        internal enum Step : byte { Challenge = 1, Client = 2, Result = 3 }
        internal enum Status { Ready, Occupied, Expired, TooLate, Version, Parameters }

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

        internal static Stream Connect(TcpClient socket, IPAddress address, int port, int timeoutMs, PublicRoom gateway)
        {
            if (timeoutMs <= 0 || port < 1 || port > 65535 ||
                (gateway == null ? !Allowed(address) : !gateway.Address.Equals(address) || gateway.Port != port))
                throw new InvalidDataException("房间地址或端口无效，请检查连接方式和席位包。");
            var watch = Stopwatch.StartNew();
            var connect = socket.BeginConnect(address, port, null, null);
            using (var wait = connect.AsyncWaitHandle)
                if (!wait.WaitOne(Remaining(watch, timeoutMs)))
                    throw new TimeoutException("连接房间超时，请检查网络或隧道。");
            socket.EndConnect(connect);
            socket.NoDelay = true;
            var stream = socket.GetStream();
            if (gateway == null) return stream;
            return gateway.Protect(stream, Remaining(watch, timeoutMs));
        }

        internal static void Check(IPAddress address, int port, Guid token, int slot, int players,
                                   int ticks, Guid module, int timeoutMs, PublicRoom gateway = null)
        {
            var watch = Stopwatch.StartNew();
            using (var socket = new TcpClient(AddressFamily.InterNetwork))
            {
                try
                {
                    using (var stream = Connect(socket, address, port, timeoutMs, gateway))
                        Authenticate(stream, token, slot, players, ticks, module, 0, null, Remaining(watch, timeoutMs));
                }
                catch (AuthenticationException ex)
                {
                    throw new IOException("公网房间 TLS 验证失败，请检查系统时间并核对本局席位包。", ex);
                }
                catch (SocketException ex)
                {
                    throw new IOException("无法连接房间，请检查地址、隧道或房间是否已关闭。", ex);
                }
                catch (EndOfStreamException ex)
                {
                    throw new IOException("房间已关闭、席位无效或服务端版本过旧，请向房主确认。", ex);
                }
                catch (IOException ex)
                {
                    throw new IOException("房间验证中断或超时，请检查连接和房间版本。", ex);
                }
            }
        }

        static byte[] Read(Stream stream, int count, Stopwatch watch, int timeoutMs)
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

        internal static void Authenticate(Stream stream, Guid token, int slot, int players, long ticks,
                                          Guid module, ulong seed, byte[] world, int timeoutMs)
        {
            if (token == Guid.Empty || module == Guid.Empty || players < 1 || players > 6 ||
                slot < 1 || slot > players || ticks < 240 || ticks > 100000 || (world != null && world.Length != 32))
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
            stream.WriteTimeout = Remaining(watch, timeoutMs);
            stream.Write(hello, 0, hello.Length);
            byte[] nonce = Read(stream, NonceSize, watch, timeoutMs);
            byte[] server = Read(stream, MacSize, watch, timeoutMs);
            if (!Matches(server, Mac(token, Step.Challenge, hello, nonce, seed, world)))
                throw new InvalidDataException("房间验证失败，请核对服务地址、席位包和版本。");
            byte[] proof = Mac(token, Step.Client, hello, nonce, seed, world);
            stream.WriteTimeout = Remaining(watch, timeoutMs);
            stream.Write(proof, 0, proof.Length);
            var result = (Status)BitConverter.ToInt32(Read(stream, 4, watch, timeoutMs), 0);
            byte[] confirmation = Read(stream, MacSize, watch, timeoutMs);
            if (!Matches(confirmation, Mac(token, Step.Result, hello, nonce, seed, world, result)))
                throw new InvalidDataException("无法验证房间确认消息。");
            switch (result)
            {
                case Status.Ready: return;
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
