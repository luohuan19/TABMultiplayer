using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;
using TABMP.MP;
using TABMP.Net;
using static TABMP.MP.AuthorityWire;

static partial class Program
{
    static void ConnectionDiagnostics()
    {
        const string details = @"private-host:8212 C:\private-path\seat-1.zip private-ticket";
        Exception Diagnose(Exception failure)
        {
            var result = RoomProbe.ConnectionError("公网直连", "TLS 握手", 1234, failure);
            Require(result.Message.Contains("公网直连") && result.Message.Contains("TLS 握手") &&
                    result.Message.Contains("1234 ms") && !result.Message.Contains("private-"));
            return result;
        }

        var reset = new SocketException((int)SocketError.ConnectionReset);
        var error = Diagnose(new IOException(details, new IOException(details, reset)));
        Require(error is IOException && error.Message.Contains("ConnectionReset") &&
                error.Message.Contains(reset.ErrorCode.ToString()));
        var native = new System.ComponentModel.Win32Exception(unchecked((int)0x80090326), details);
        var tls = Diagnose(new AuthenticationException(details, native));
        Require(tls.Message.Contains("TLS 验证失败") && tls.Message.Contains("0x80090326"));
        var timeout = Diagnose(new TimeoutException(details));
        Require(timeout is TimeoutException && timeout.Message.Contains("超时"));
    }

    static void PublicRoomChecks()
    {
        ConnectionDiagnostics();
        // All TLS sockets in these checks are local pairs. The public literal
        // exercises parsing only, and is never a connection destination.
        const string host = "8.8.8.8";
        byte[] pass = RoomProbe.Nonce();
        string encoded = Convert.ToBase64String(pass);
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=tabmp-room", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("tabmp-room");
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        string pin = Convert.ToHexString(SHA256.HashData(certificate.RawData));
        string text = $"TABMP-PUBLIC-1\n{host}\n8212\n{pin}\n{encoded}\n";
        PublicRoom Parse(string value) => PublicRoom.Parse(Encoding.ASCII.GetBytes(value));
        var gateway = Parse(text);
        Require(gateway.Address.ToString() == host && gateway.Port == 8212);
        foreach (string bad in new[] {
            "0.0.0.0", "10.0.0.1", "100.64.0.1", "100.127.255.255", "127.0.0.1", "169.254.1.1",
            "172.31.255.255", "192.0.0.1", "192.0.2.1", "192.88.99.2", "192.168.1.2", "198.18.1.1",
            "198.19.255.254", "198.51.100.2", "203.0.113.1", "224.0.0.1", "240.0.0.1", "255.255.255.255",
            "::1", "::ffff:8.8.8.8", "dns.example.org", "8.8.8", "008.8.8.8", "134744072", "8.8.8.8:8212" })
            Reject(() => Parse(text.Replace(host, bad)));
        foreach (string bad in new[] { "0", "65536", "+8212", "08212", " 8212", "" })
            Reject(() => Parse(text.Replace("\n8212\n", "\n" + bad + "\n")));
        foreach (string bad in new[] { text.TrimEnd(), text + "\n", text.Replace("\n", "\r\n"),
                 text.Replace("PUBLIC-1", "PUBLIC-2"), text.Replace(pin, new string('a', 64)),
                 text.Replace(pin, new string('G', 64)), text.Replace(pin, pin.Substring(1)),
                 text.Replace(encoded, new string('A', 44)), text.Replace(encoded, new string('!', 44)),
                 text.Replace(encoded, new string('A', 42) + "B="), new string('A', 2048) })
            Reject(() => Parse(bad));
        Reject(() => RoomProbe.Check(IPAddress.Loopback, 8212, Guid.NewGuid(), 1, 1, 240, Guid.NewGuid(), 100, gateway));
        Pair((server, client) =>
        {
            var stages = new List<string>();
            try { gateway.Protect(client.GetStream(), 100, stages.Add); }
            catch (TimeoutException)
            {
                Require(stages.Count == 1 && stages[0] == "TLS 握手");
                return;
            }
            throw new Exception("TLS handshake had no deadline");
        });

        // Run the actual room challenge behind a minimal local TLS relay.
        foreach (bool join in new[] { false, true })
            Pair((front, client) => Pair((engine, back) =>
            {
                var ticket = Guid.NewGuid();
                byte[] world = RoomProbe.Nonce();
                byte[] frame = Complete(0, 42, new List<NetCommand>());
                var relay = Task.Run(() =>
                {
                    using var tls = new SslStream(front.GetStream());
                    tls.AuthenticateAsServer(certificate, false, SslProtocols.Tls12, false);
                    Require(tls.TargetHostName == "tabmp-room");
                    Require(new BinaryReader(tls).ReadBytes(32).AsSpan().SequenceEqual(pass));
                    var plain = back.GetStream();
                    var greeting = new Greeting(engine, 0);
                    void Forward(Stream from, Stream to, int length)
                    {
                        var bytes = new byte[length];
                        from.ReadExactly(bytes);
                        to.Write(bytes);
                    }
                    Forward(tls, plain, RoomProbe.HelloSize);
                    greeting.Challenge(new[] { ticket }, 42, world);
                    Forward(plain, tls, RoomProbe.NonceSize + RoomProbe.MacSize);
                    Forward(tls, plain, RoomProbe.MacSize);
                    Require(greeting.Confirm(new Peer[1], 240, RoomMs) == join);
                    Forward(plain, tls, 4 + RoomProbe.MacSize);
                    if (!join) return;
                    engine.GetStream().Write(frame);
                    Forward(plain, tls, frame.Length);
                    Forward(tls, plain, 17);
                    var ack = new BinaryReader(engine.GetStream());
                    Require(ack.ReadByte() == 2 && ack.ReadInt64() == 0 && ack.ReadUInt64() == 42);
                });
                var stages = new List<string>();
                using var stream = gateway.Protect(client.GetStream(), 5000, stages.Add);
                Require(stages.Count == 2 && stages[0] == "TLS 握手" && stages[1] == "发送公网通行凭证");
                if (join)
                {
                    JoinSeat(stream, ticket, 42, world, 240, 1, 1);
                    uint seq = 0;
                    Require(Receive(new BinaryReader(stream), 0, 1, ref seq, out ulong hash).Count == 0 && hash == 42);
                    Ack(new BinaryWriter(stream), 0, hash);
                }
                else RoomProbe.Authenticate(stream, ticket, 1, 1, 240, typeof(AuthorityWire).Module.ModuleVersionId, 0, null, 5000);
                Require(relay.Wait(5000));
            }));

        // A different pin must fail even after a successful TLS session.
        var wrongPin = Parse(text.Replace(pin, new string('A', 64)));
        Pair((server, client) =>
        {
            var receiver = Task.Run(() =>
            {
                using var tls = new SslStream(server.GetStream());
                try
                {
                    tls.AuthenticateAsServer(certificate, false, SslProtocols.Tls12, false);
                    Require(tls.ReadByte() == -1);
                }
                catch (AuthenticationException) { }
                catch (IOException) { }
            });
            try { wrongPin.Protect(client.GetStream(), 5000); }
            catch (AuthenticationException) { Require(receiver.Wait(5000)); return; }
            throw new Exception("Accepted an unpinned certificate");
        });
    }
}
