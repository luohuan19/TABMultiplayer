using System;
using System.Collections.Generic;
using System.Diagnostics;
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
using TABMP.MP;
using static TABMP.MP.AuthorityWire;

static partial class Program
{
    static PublicRoom EdgeChecks(X509Certificate2 primary, string primaryPin, string original, byte[] primaryPass)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=tabmp-room", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("tabmp-room");
        request.CertificateExtensions.Add(names.Build());
        using var edge = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        string pin = Convert.ToHexString(SHA256.HashData(edge.RawData));
        byte[] pass = RoomProbe.Nonce();
        string encoded = Convert.ToBase64String(pass);
        const string ip = "1.1.1.1", overlay = "100.96.0.4";
        string text = original.Replace("PUBLIC-1", "PUBLIC-2") + $"{ip}\n{overlay}\n25565\n{pin}\n{encoded}\n";
        PublicRoom Parse(string value) => PublicRoom.Parse(Encoding.ASCII.GetBytes(value));
        var gateway = Parse(text);
        Require(gateway.SameEndpoint(Parse(original)) && Encoding.ASCII.GetString(gateway.DirectTicket()) == original);
        Require(gateway.Edge.Address.ToString() == ip && gateway.Edge.Port == 25565 &&
                gateway.Edge.Overlay.ToString() == overlay && gateway.Overlay == null && gateway.Edge.Edge == null);
        foreach (string valid in new[] { "100.64.0.0", "100.127.255.255" })
            Require(Parse(text.Replace(overlay, valid)).Edge.Overlay.ToString() == valid);
        foreach (string bad in new[] { "0.0.0.0", "10.0.0.1", "100.64.0.1", "127.0.0.1", "192.168.1.1",
                 "224.0.0.1", "::1", "edge.example", "01.1.1.1", "1.1.1.1:1", "" })
            Reject(() => Parse(text.Replace(ip, bad)));
        foreach (string bad in new[] { ip, "127.0.0.1", "100.63.255.255", "100.128.0.0", "192.168.1.1",
                 "::ffff:100.96.0.4", "netbird.example", "100.096.0.4", "" })
            Reject(() => Parse(text.Replace(overlay, bad)));
        foreach (string bad in new[] { "0", "-1", "+123", "08212", "65536", "" })
            Reject(() => Parse(text.Replace("25565", bad)));
        foreach (string bad in new[] { text.TrimEnd(), text + "\n", text.Replace("\n", "\r\n"),
                 text.Replace("PUBLIC-2", "PUBLIC-1"), text.Replace(pin, primaryPin),
                 text.Replace(pin, new string('a', 64)), text.Replace(pin, pin.Substring(1)),
                 text.Replace(encoded, Convert.ToBase64String(primaryPass)), text.Replace(encoded, new string('!', 44)),
                 text.Replace(encoded, new string('A', 42) + "B="), text.Replace(encoded, new string('A', 44)),
                 text.Replace(encoded, ""), text + new string('a', 352) })
            Reject(() => Parse(bad));
        Reject(() => PublicRoom.ParseServer(Encoding.ASCII.GetBytes(text)));

        // Only the test dialer knows the loopback listener's port. Exercise
        // the real TLS pin, preamble, ACK and the lifetime of every socket.
        var front = gateway.Edge.Address;
        var mesh = gateway.Edge.Overlay;
        var origin = gateway.Address;
        bool originFirst = false;
        void Exercise(IPAddress previous, int timeout, string expectedRoute,
                      params (IPAddress Address, string Result)[] steps)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var attempts = new List<TcpClient>();
            var responses = new List<Task>();
            var socket = new TcpClient(AddressFamily.InterNetwork);
            var clock = Stopwatch.StartNew();
            int waits = 0;
            void Stage(string stage)
            {
                if (stage != "等候分发节点恢复") return;
                ++waits;
                // A null expected route means the game exits during this wait.
                if (expectedRoute == null) Interlocked.Exchange(ref socket, null)?.Close();
            }
            Task Dial(TcpClient current, IPAddress address, int port)
            {
                Require(ReferenceEquals(socket, current));
                int index = attempts.Count;
                attempts.Add(current);
                Require(address.Equals(steps[index].Address));
                bool direct = address.Equals(origin);
                Require(port == (direct ? gateway.Port : gateway.Edge.Port));
                if (index == 1 && address.Equals(previous) && !originFirst) Require(clock.ElapsedMilliseconds >= 500);
                if (direct && index == 3) Require(clock.ElapsedMilliseconds < timeout * 3 / 5);
                string step = steps[index].Result;
                if (step == "timeout") return new TaskCompletionSource<bool>().Task;
                if (step == "refused") throw new SocketException((int)SocketError.ConnectionRefused);
                if (step == "dial eof") throw new EndOfStreamException();
                responses.Add(Task.Run(() =>
                {
                    using var server = listener.AcceptTcpClient();
                    Configure(server);
                    using var stream = new SslStream(server.GetStream());
                    if (step == "wrong pin")
                    {
                        try
                        {
                            stream.AuthenticateAsServer(direct ? edge : primary, false, SslProtocols.Tls12, false);
                            Require(stream.ReadByte() == -1);
                        }
                        catch (AuthenticationException) { }
                        catch (IOException) { }
                        return;
                    }
                    stream.AuthenticateAsServer(direct ? primary : edge, false, SslProtocols.Tls12, false);
                    var token = new byte[32];
                    stream.ReadExactly(token);
                    if (step == "legacy")
                    {
                        Require(!direct && Encoding.ASCII.GetString(token).TrimEnd('\0') == "TABMP-REPAIR-MAIN-1");
                        stream.ShutdownAsync().GetAwaiter().GetResult();
                        return;
                    }
                    Require(token.AsSpan().SequenceEqual(direct ? primaryPass : pass));
                    if (step == "closed")
                    {
                        stream.ShutdownAsync().GetAwaiter().GetResult();
                        return;
                    }
                    if (step == "silent")
                    {
                        // The edge accepted TLS but never established its
                        // backhaul. There must still be time for a direct dial.
                        try { Require(stream.ReadByte() == -1); }
                        catch (IOException) { }
                        return;
                    }
                    if (step == "not ready")
                    {
                        stream.WriteByte(0);
                        Require(stream.ReadByte() == -1);
                        return;
                    }
                    Require(step == "ready");
                    if (!direct) stream.WriteByte(0xA5);
                    Require(stream.ReadByte() == 27);
                    stream.WriteByte(73);
                }));
                return current.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
            }
            try
            {
                bool legacy = steps[0].Result == "legacy";
                using var transport = RoomProbe.ConnectSeat(ref socket, gateway.Address, gateway.Port, timeout,
                    gateway, out string selected, out var selectedEdge, previous, Stage, Dial, originFirst,
                    legacy ? _ => throw new Exception("Unexpected repair grant") : null);
                Require(selected == expectedRoute && attempts.Count == steps.Length);
                Require(waits == (!legacy && steps.Length > 1 && steps[1].Address.Equals(steps[0].Address) ? 1 : 0));
                var last = steps[steps.Length - 1].Address;
                Require(last.Equals(origin) ? selectedEdge == null : last.Equals(selectedEdge));
                Require(ReferenceEquals(socket, attempts[steps.Length - 1]) && socket.Connected);
                for (int i = 0; i < attempts.Count - 1; ++i)
                    Require(attempts[i].Client == null || attempts[i].Client.SafeHandle.IsClosed);
                transport.WriteByte(27);
                Require(transport.ReadByte() == 73 && Task.WaitAll(responses.ToArray(), 5000));
            }
            catch (ObjectDisposedException) when (expectedRoute == null)
            {
                Require(socket == null && attempts.Count == 1 && waits == 1 && Task.WaitAll(responses.ToArray(), 5000));
            }
            finally { socket?.Close(); }
        }
        Exercise(null, 3000, "公网分发", (front, "ready"));
        Exercise(null, 3000, "NetBird 分发", (front, "timeout"), (mesh, "ready"));
        Exercise(null, 3000, "NetBird 分发", (front, "wrong pin"), (mesh, "ready"));
        Exercise(null, 3000, "NetBird 分发", (front, "closed"), (mesh, "ready"));
        Exercise(null, 3000, "公网直连（已回退）", (front, "not ready"), (mesh, "closed"), (origin, "ready"));
        Exercise(null, 3000, "公网直连（已回退）", (front, "silent"), (mesh, "refused"), (origin, "ready"));
        Exercise(null, 3000, "公网直连（已回退）", (front, "refused"), (mesh, "refused"), (origin, "ready"));

        // A live seat can survive the pairing interval without moving every
        // player onto the original host's upload. Never wait for an unknown
        // address, retry a TLS failure or spend the reserved direct budget.
        Exercise(null, 3000, "公网分发", (front, "legacy"), (front, "ready"));
        Exercise(front, 3000, "公网分发", (front, "refused"), (front, "ready"));
        Exercise(mesh, 3000, "NetBird 分发", (mesh, "refused"), (mesh, "ready"));
        Exercise(front, 3000, "公网分发", (front, "closed"), (front, "ready"));
        Exercise(mesh, 3000, "NetBird 分发", (mesh, "closed"), (mesh, "ready"));
        Exercise(front, 3000, "NetBird 分发", (front, "closed"), (front, "closed"), (mesh, "ready"));
        Exercise(front, 3000, "公网直连（已回退）", (front, "closed"), (front, "refused"),
            (mesh, "closed"), (origin, "ready"));
        Exercise(mesh, 3000, "公网分发", (mesh, "refused"), (mesh, "refused"), (front, "ready"));
        Exercise(front, 3000, "公网直连（已回退）", (front, "refused"), (front, "timeout"),
            (mesh, "refused"), (origin, "ready"));
        Exercise(front, 1400, "公网直连（已回退）", (front, "refused"), (mesh, "refused"), (origin, "ready"));
        Exercise(front, 1400, "NetBird 分发", (front, "closed"), (mesh, "ready"));
        Exercise(IPAddress.Loopback, 3000, "NetBird 分发", (front, "refused"), (mesh, "ready"));
        Exercise(front, 3000, "NetBird 分发", (front, "wrong pin"), (mesh, "ready"));
        Exercise(front, 3000, "NetBird 分发", (front, "dial eof"), (mesh, "ready"));
        Exercise(mesh, 3000, "公网分发", (mesh, "not ready"), (front, "ready"));

        // A route preference can only reorder the already pinned choices.
        // The launcher and live reconnect both retain the same authority
        // endpoint, two separate certificates and two separate passes.
        originFirst = true;
        Exercise(null, 3000, "公网直连", (origin, "ready"));
        Exercise(mesh, 3000, "公网直连", (origin, "ready"));
        Exercise(null, 3000, "公网分发（已回退）", (origin, "wrong pin"), (front, "ready"));
        Exercise(null, 3000, "公网分发（已回退）", (origin, "timeout"), (front, "ready"));
        Exercise(null, 3000, "NetBird 分发（已回退）", (origin, "refused"), (front, "wrong pin"), (mesh, "ready"));
        Exercise(mesh, 3000, "NetBird 分发（已回退）", (origin, "refused"), (mesh, "ready"));
        originFirst = false;

        // A game closing while a relay attempt is in flight must not
        // recreate its socket or start another route.
        var cancelled = new TcpClient(AddressFamily.InterNetwork);
        Task Cancel(TcpClient current, IPAddress address, int port)
        {
            Require(ReferenceEquals(current, cancelled) && address.Equals(originFirst ? origin : gateway.Edge.Address));
            Interlocked.Exchange(ref cancelled, null).Close();
            throw new IOException();
        }
        try
        {
            RoomProbe.ConnectSeat(ref cancelled, gateway.Address, gateway.Port, 3000, gateway, out _, connect: Cancel);
            throw new Exception("Cancelled game opened another connection");
        }
        catch (ObjectDisposedException) { Require(cancelled == null); }
        cancelled = new TcpClient(AddressFamily.InterNetwork);
        originFirst = true;
        try
        {
            RoomProbe.ConnectSeat(ref cancelled, gateway.Address, gateway.Port, 3000, gateway, out _,
                connect: Cancel, originFirst: true);
            throw new Exception("Cancelled origin dial opened a distribution socket");
        }
        catch (ObjectDisposedException) { Require(cancelled == null); }
        originFirst = false;

        // Cancellation after refusal or ACK EOF, while waiting for re-pairing, owns
        // the newly allocated socket and must prevent even a second dial.
        Exercise(mesh, 3000, null, (mesh, "refused"));
        Exercise(front, 3000, null, (front, "closed"));
        return gateway;
    }
}
