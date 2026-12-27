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

    static void InviteChecks(X509Certificate2 certificate, string pin, PublicRoom gateway)
    {
        string spec = $"TABMP-SERVER-1\n{gateway.Address}\n{gateway.Port}\n{pin}\n";
        PublicRoom Parse(string data) => PublicRoom.ParseServer(Encoding.ASCII.GetBytes(data));
        var endpoint = Parse(spec);
        Require(endpoint.SameEndpoint(gateway));
        Require(!endpoint.SameEndpoint(Parse(spec.Replace("8212", "8213"))));
        Require(!endpoint.SameEndpoint(Parse(spec.Replace(pin, new string('0', 64)))));
        Require(!endpoint.SameEndpoint(Parse(spec.Replace("8.8.8.8", "1.1.1.1"))));
        Reject(() => PublicRoom.Parse(Encoding.ASCII.GetBytes(spec)));
        foreach (string bad in new[] { spec.TrimEnd(), spec + "token\n", spec.Replace("SERVER", "PUBLIC"),
                 spec.Replace("8.8.8.8", "127.0.0.1"), spec.Replace(pin, new string('x', 64)) })
            Reject(() => Parse(bad));

        const string room = "12345678", password = "测试 朋友";
        Guid client = Guid.NewGuid();
        foreach (string bad in new[] { null, "", "1234567", "123456789", "01234567", "1234567\n", "1234567８" })
            Reject(() => RoomInvite.Validate(bad, password));
        Reject(() => RoomInvite.Validate(room, ""));
        Reject(() => RoomInvite.Validate(room, new string('好', 86)));
        string invitation = "房间号 " + room + "\n密码  " + password + " ";
        foreach (string text in new[] { invitation, invitation.Replace("\n", "\r\n") })
        {
            RoomInvite.ParseInvitation(text, out string parsedRoom, out string parsedPassword);
            Require(parsedRoom == room && parsedPassword == " " + password + " ");
        }
        foreach (string bad in new[] { "", " " + invitation, invitation + "\n", invitation + "\t",
                 invitation.Replace(room, "01234567"), invitation.Replace("密码 ", "密码："),
                 invitation.Replace("\n", "\n\n"), invitation + new string('好', 86) })
            Reject(() => RoomInvite.ParseInvitation(bad, out _, out _));

        // Only the TCP destination is local. Authenticate the peer, verify
        // the pinned certificate and send the real invitation header.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Stream Connect(TcpClient socket, PublicRoom target, int timeout, Action<string> stage)
        {
            Require(target.Edge == null && target.SameEndpoint(gateway));
            socket.Connect((IPEndPoint)listener.LocalEndpoint);
            return target.Protect(socket.GetStream(), timeout, stage);
        }
        RoomInvite Invite() => new RoomInvite(room, password, client, endpoint, Connect);
        byte[] content = new byte[65539];
        content[65538] = 17;
        var server = Task.Run(() =>
        {
            void Reply(byte op, byte status = 0, byte slot = 0)
            {
                using var socket = listener.AcceptTcpClient();
                Configure(socket);
                using var stream = new SslStream(socket.GetStream());
                stream.AuthenticateAsServer(certificate, false, SslProtocols.Tls12, false);
                using var reader = new BinaryReader(stream, Encoding.UTF8, true);
                Require(Encoding.ASCII.GetString(reader.ReadBytes(32)) == "TABMP-INVITE-1".PadRight(32, '\0'));
                Require(reader.ReadByte() == op && Encoding.ASCII.GetString(reader.ReadBytes(8)) == room);
                Require(new Guid(reader.ReadBytes(16)) == client);
                Require(Encoding.UTF8.GetString(reader.ReadBytes(reader.ReadUInt16())) == password);
                using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
                writer.Write(status);
                writer.Write(slot);
                writer.Write(slot == 0 ? 0 : content.Length);
                if (slot > 1) writer.Write(content);
            }
            Reply(1);
            for (byte denied = 1; denied <= 5; denied++) Reply(2, denied);
            Reply(2, 0, 1); // Host seat is forbidden.
            Reply(3);
            Reply(2, 0, 2); // Failed local preflight must release this seat.
            Reply(3);
            Reply(2, 0, 2);
        });
        using (var check = Invite()) check.Check();
        for (int i = 0; i < 6; i++)
        {
            using var denied = Invite();
            Reject(() => denied.Claim(_ => { }).Dispose());
        }
        string path;
        using (var failed = Invite())
        using (var file = failed.Claim(_ => { }))
        {
            path = file.Name;
            Require(file.Position == 0 && file.Length == content.Length);
            file.Position = 65538;
            Require(file.ReadByte() == 17);
            Reject(() => failed.Verify(3, gateway));
            Reject(() => failed.Verify(2, Parse(spec.Replace(pin, new string('0', 64)))));
        }
        Require(!File.Exists(path));
        using (var success = Invite())
        using (success.Claim(_ => { }))
        {
            success.Verify(2, gateway);
            success.Complete();
        }
        Require(server.Wait(5000) && !listener.Pending());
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
        InviteChecks(certificate, pin, gateway);
        var distributed = EdgeChecks(certificate, pin, text, pass);
        InviteChecks(certificate, pin, distributed);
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
