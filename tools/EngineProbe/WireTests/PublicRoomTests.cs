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

    static void ReadEntryHeader(TcpClient client)
    {
        byte[] header = Encoding.ASCII.GetBytes("TABMP-ENTRY-1\n");
        byte[] actual = new byte[header.Length];
        client.GetStream().ReadExactly(actual);
        Require(actual.AsSpan().SequenceEqual(header));
    }

    static void EntryFallback(X509Certificate2 certificate, X509Certificate2 other, string pin)
    {
        byte[] profile = Encoding.ASCII.GetBytes($"TABMP-SERVER-1\n8.8.8.8\n25565\n{pin}\n");
        var endpoint = PublicRoom.ParseServer(profile);
        IPAddress Parse(string line) => RoomInvite.ParseEntry(profile, Encoding.UTF8.GetBytes(line));
        Require(RoomInvite.ParseEntry(profile, null) == null && RoomInvite.ParseEntry(null, "1.1.1.1\n"u8.ToArray()) == null);
        foreach (string line in new[] { "", "\n", "1.1.1.1", "1.1.1.1\r\n", "1.1.1.1\n\n", "1.1.1.1:1\n",
            "8.8.8.8\n", "001.1.1.1\n", "127.0.0.1\n", "0.0.0.0\n", "10.0.0.1\n", "100.64.0.1\n",
            "224.0.0.1\n", "host.org\n", " 1.1.1.1\n", "1.1.1.1 \n", "1.1.1.1\n2.2.2.2\n",
            "\ufeff1.1.1.1\n", "::ffff:1.1.1.1\n", "1.1.1.１\n" })
            Require(Parse(line) == null);
        Require(Parse("123.123.123.123\n").Equals(IPAddress.Parse("123.123.123.123")));
        var entry = Parse("1.1.1.1\n");
        Require(entry.Equals(IPAddress.Parse("1.1.1.1")));

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        foreach (string mode in new[] { "same", "timeout", "refused", "declined", "closed", "wrong pin" })
        {
            var handler = Task.Run(() =>
            {
                if (mode == "declined" || mode == "closed" || mode == "wrong pin")
                {
                    using var first = listener.AcceptTcpClient();
                    Configure(first);
                    ReadEntryHeader(first);
                    if (mode == "declined")
                    {
                        first.GetStream().WriteByte(0);
                        Require(first.GetStream().ReadByte() == -1);
                    }
                    if (mode == "wrong pin")
                    {
                        first.GetStream().WriteByte(0xA5);
                        using var wrong = new SslStream(first.GetStream());
                        try
                        {
                            wrong.AuthenticateAsServer(other, false, SslProtocols.Tls12, false);
                            Require(wrong.ReadByte() == -1);
                        }
                        catch (AuthenticationException) { }
                        catch (IOException) { }
                    }
                }
                using var direct = listener.AcceptTcpClient();
                Configure(direct);
                using var tls = new SslStream(direct.GetStream());
                tls.AuthenticateAsServer(certificate, false, SslProtocols.Tls12, false);
                using var reader = new BinaryReader(tls, Encoding.UTF8, true);
                Require(Encoding.ASCII.GetString(reader.ReadBytes(32)) == "TABMP-INVITE-1".PadRight(32, '\0'));
                Require(reader.ReadByte() == 1 && Encoding.ASCII.GetString(reader.ReadBytes(8)) == "12345678");
                Require(reader.ReadBytes(16).Length == 16 && reader.ReadUInt16() == 1 && reader.ReadByte() == 'x');
                tls.Write(new byte[6]);
            });
            TcpClient firstSocket = null;
            int directAttempts = 0;
            Task Dial(TcpClient socket, IPAddress address, int port)
            {
                Require(firstSocket == null && address.Equals(entry) && port == endpoint.Port);
                firstSocket = socket;
                if (mode == "timeout") return new TaskCompletionSource<bool>().Task;
                if (mode == "refused") throw new SocketException((int)SocketError.ConnectionRefused);
                return socket.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
            }
            Stream Backup(TcpClient socket, PublicRoom primary, int timeout, Action<string> stage)
            {
                Require(++directAttempts == 1 && primary.SameEndpoint(endpoint));
                Require((firstSocket == null) == (mode == "same"));
                Require(firstSocket?.Client == null || firstSocket.Client.SafeHandle.IsClosed);
                if (mode == "timeout") Require(timeout > 7500 && timeout < 14500);
                socket.Connect((IPEndPoint)listener.LocalEndpoint);
                return primary.Protect(socket.GetStream(), timeout, stage);
            }
            using var invite = new RoomInvite("12345678", "x", Guid.NewGuid(), endpoint, Backup,
                mode == "same" ? endpoint.Address : entry, Dial);
            invite.Check();
            Require(!invite.ViaEntry && directAttempts == 1 && handler.Wait(5000) && !listener.Pending());
        }
    }

    static void InviteChecks(X509Certificate2 certificate, string pin, PublicRoom gateway, bool via = false)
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
            Require(!via && target.Edge == null && target.SameEndpoint(gateway));
            socket.Connect((IPEndPoint)listener.LocalEndpoint);
            return target.Protect(socket.GetStream(), timeout, stage);
        }
        var entry = IPAddress.Parse("1.1.1.1");
        Task Dial(TcpClient socket, IPAddress address, int port)
        {
            Require(via && address.Equals(entry) && port == endpoint.Port);
            return socket.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
        }
        RoomInvite Invite() => via ? new RoomInvite(room, password, client, endpoint, Connect, entry, Dial, delay: _ => { }) :
                                     new RoomInvite(room, password, client, endpoint, Connect);
        byte[] content = new byte[65539];
        new Random(917).NextBytes(content);
        content[65538] = 17;
        var server = Task.Run(() =>
        {
            void Reply(byte op, byte status = 0, byte slot = 0, bool drop = false, int from = 0, int count = -1)
            {
                using var socket = listener.AcceptTcpClient();
                Configure(socket);
                if (via)
                {
                    ReadEntryHeader(socket);
                    socket.GetStream().WriteByte(0xA5);
                }
                using var stream = new SslStream(socket.GetStream());
                stream.AuthenticateAsServer(certificate, false, SslProtocols.Tls12, false);
                using var reader = new BinaryReader(stream, Encoding.UTF8, true);
                Require(Encoding.ASCII.GetString(reader.ReadBytes(32)) == "TABMP-INVITE-1".PadRight(32, '\0'));
                Require(reader.ReadByte() == op && Encoding.ASCII.GetString(reader.ReadBytes(8)) == room);
                Require(new Guid(reader.ReadBytes(16)) == client);
                Require(Encoding.UTF8.GetString(reader.ReadBytes(reader.ReadUInt16())) == password);
                if (op == 4)
                    Require(reader.ReadByte() == slot && reader.ReadInt32() == content.Length && reader.ReadInt32() == from);
                if (drop) return;
                using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
                writer.Write(status);
                writer.Write(slot);
                writer.Write(slot == 0 ? 0 : content.Length);
                if (op == 4) writer.Write(SHA256.HashData(content));
                if (slot > 1) writer.Write(content, from, count < 0 ? content.Length - from : count);
            }
            Reply(1);
            for (byte denied = 1; denied <= 5; denied++) Reply(2, denied);
            Reply(2, 0, 1); // Host seat is forbidden.
            Reply(3);
            Reply(2, 0, 2); // Failed local preflight must release this seat.
            Reply(3);
            // A new TLS connection to the same entry must resume exactly
            // where this authenticated claim's body stopped.
            Reply(2, 0, 2, count: via ? 65535 : content.Length);
            if (via) Reply(4, 0, 2, from: 65535);
            if (via) Reply(1, drop: true);
        });
        using (var check = Invite())
        {
            check.Check();
            Require(check.ViaEntry == via);
        }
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
        using (var file = success.Claim(_ => { }))
        {
            var received = new byte[content.Length];
            file.ReadExactly(received);
            Require(received.AsSpan().SequenceEqual(content) && file.ReadByte() == -1);
            success.Verify(2, gateway);
            Require(success.ViaEntry == via);
            success.Complete();
        }
        if (via)
        {
            // The authenticated peer read the password then disconnected.
            // No second request may be sent on the direct route.
            using var lost = Invite();
            try { lost.Check(); throw new Exception("Missing invite reply"); }
            catch (IOException) { Require(lost.ViaEntry); }
        }
        Require(server.Wait(5000) && !listener.Pending());
    }

    // The TLS case above covers real disconnects. Script the remaining
    // response boundaries without sleeping or opening a socket per retry.
    sealed class InviteExchange : MemoryStream
    {
        readonly MemoryStream reply;
        internal InviteExchange(byte[] data) => reply = new MemoryStream(data, false);
        public override bool CanTimeout => true;
        public override int ReadTimeout { get; set; }
        public override int WriteTimeout { get; set; }
        public override int Read(byte[] buffer, int offset, int count) => reply.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => reply.Read(buffer);
        public override int ReadByte() => reply.ReadByte();
    }

    static void InviteResumeChecks(PublicRoom endpoint)
    {
        const string room = "81234567", password = " 原来的密码 ";
        var client = Guid.NewGuid();
        byte[] content = new byte[131075];
        new Random(9123).NextBytes(content);
        byte[] digest = SHA256.HashData(content);
        var wrong = (byte[])digest.Clone();
        wrong[^1] ^= 1;
        byte[] Status(byte code) => new byte[] { code, 0, 0, 0, 0, 0 };
        byte[] Data(int offset, int count, byte[] hash = null, byte slot = 3, int? length = null)
        {
            using var bytes = new MemoryStream();
            using var writer = new BinaryWriter(bytes);
            writer.Write((byte)0);
            writer.Write(slot);
            writer.Write(length ?? content.Length);
            if (hash != null) writer.Write(hash);
            writer.Write(content, offset, count);
            return bytes.ToArray();
        }

        var plan = new List<(byte Op, int Offset, InviteExchange Stream)>();
        var waits = new List<int>();
        var progress = new List<string>();
        int opened = 0;
        bool rejectResumeTls = false;
        void Expect(byte op, byte[] response, int offset = -1) =>
            plan.Add((op, offset, new InviteExchange(response)));
        Stream Connect(TcpClient socket, PublicRoom target, int timeout, Action<string> stage)
        {
            Require(target.SameEndpoint(endpoint) && timeout > 0 && opened < plan.Count);
            if (opened > 0) Require(!plan[opened - 1].Stream.CanWrite);
            if (rejectResumeTls && opened == 1)
            {
                rejectResumeTls = false;
                throw new AuthenticationException("test certificate rejected");
            }
            return plan[opened++].Stream;
        }
        RoomInvite Invite() => new RoomInvite(room, password, client, endpoint, Connect, null, delay: waits.Add);
        void Verify(int retries)
        {
            Require(opened == plan.Count && waits.Count == retries);
            foreach (var (op, offset, stream) in plan)
            {
                Require(!stream.CanWrite);
                using var reader = new BinaryReader(new MemoryStream(stream.ToArray()));
                Require(reader.ReadByte() == op && Encoding.ASCII.GetString(reader.ReadBytes(8)) == room);
                Require(new Guid(reader.ReadBytes(16)) == client);
                Require(Encoding.UTF8.GetString(reader.ReadBytes(reader.ReadUInt16())) == password);
                if (op == 4)
                    Require(reader.ReadByte() == 3 && reader.ReadInt32() == content.Length && reader.ReadInt32() == offset);
                Require(reader.BaseStream.Position == reader.BaseStream.Length);
            }
            plan.Clear();
            waits.Clear();
            progress.Clear();
            opened = 0;
        }
        void Failed(int retries, bool transport = false)
        {
            Expect(3, Status(0)); // only the reserved seat should be released, once
            using (var invite = Invite())
            {
                if (!transport) Reject(() => invite.Claim(progress.Add).Dispose());
                else
                {
                    try { invite.Claim(progress.Add).Dispose(); throw new Exception("Missing transfer error"); }
                    catch (IOException) { }
                }
            }
            Verify(retries);
        }

        // Offset zero is valid after the complete claim header. A busy
        // server must leave both the reservation and byte cursor intact.
        Expect(2, Data(0, 0));
        Expect(4, Status(5), 0);
        Expect(4, Data(0, 1, digest), 0);
        Expect(4, Data(1, 65535, digest), 1);
        Expect(4, Data(65536, content.Length - 65537, digest), 65536);
        Expect(4, Data(content.Length - 1, 1, digest), content.Length - 1);
        using (var invite = Invite())
        using (var file = invite.Claim(progress.Add))
        {
            Require(file.Position == 0 && file.Length == content.Length);
            var got = new byte[content.Length];
            file.ReadExactly(got);
            Require(got.AsSpan().SequenceEqual(content));
            invite.Verify(3, endpoint);
            invite.Complete();
        }
        Require(progress.Exists(s => s.Contains("续传")) && progress.Exists(s => s.Contains("100%")) &&
                !progress.Exists(s => s.Contains(password) || s.Contains(client.ToString())));
        Require(waits.Count == 5 && waits[0] > 0 && waits[1] > waits[0] && waits[2] == waits[0]);
        Verify(5); // Completed claims never release.

        // Neither a partial resume header nor a partial digest is ZIP data.
        // Keep the committed file offset and release if local preflight fails.
        Expect(2, Data(0, 9));
        Expect(4, Data(9, 0, digest)[..5], 9);
        Expect(4, Data(9, 0, digest)[..37], 9);
        const int maxResumes = 7;
        for (int i = 2; i < maxResumes - 1; ++i) Expect(4, Status(5), 9);
        Expect(4, Data(9, content.Length - 9, digest), 9);
        Expect(3, Status(0));
        using (var invite = Invite())
        using (var file = invite.Claim(progress.Add))
        {
            Require(file.Length == content.Length && file.Position == 0);
            invite.Verify(3, endpoint);
        }
        int waited = 0;
        foreach (int ms in waits) waited += ms;
        Require(waited >= 15000); // The previous sender can take 15 s to retire.
        Verify(maxResumes);

        Expect(2, Data(0, 0)[..5]); // partial header, no permission to resume
        Failed(0, transport: true);
        Expect(2, Data(0, 0, length: 0));
        Failed(0);
        Expect(2, Data(0, 9));
        rejectResumeTls = true;
        Failed(1, transport: true);
        Require(!rejectResumeTls);
        foreach (var reply in new[] {
            Status(1), Status(2), Status(3), Status(4), Status(6),
            Data(9, 0, digest, slot: 4), Data(9, 0, digest, length: content.Length - 1),
            Data(9, content.Length - 9, wrong) })
        {
            Expect(2, Data(0, 9));
            Expect(4, reply, 9);
            Failed(1);
        }
        // A later correct hash cannot retroactively replace the first one.
        Expect(2, Data(0, 9));
        Expect(4, Data(9, 2, wrong), 9);
        Expect(4, Data(11, content.Length - 11, digest), 11);
        Failed(2);

        // An IOException from local progress handling is not a broken link.
        Expect(2, Data(0, 1));
        Expect(3, Status(0));
        using (var invite = Invite())
        {
            try
            {
                invite.Claim(text => {
                    if (text.Contains('%') && !text.Contains("续传")) throw new IOException();
                }).Dispose();
                throw new Exception("Ignored local download failure");
            }
            catch (IOException) { }
        }
        Verify(0);

        // Even forward progress must not reset the connection budget.
        foreach (bool busy in new[] { true, false })
        {
            Expect(2, Data(0, 1));
            for (int i = 1; i <= maxResumes; i++)
                Expect(4, busy ? Status(5) : Data(i, 1, digest), busy ? 1 : i);
            Failed(maxResumes, transport: !busy);
        }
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
        InviteResumeChecks(PublicRoom.ParseServer(Encoding.ASCII.GetBytes($"TABMP-SERVER-1\n{host}\n8212\n{pin}\n")));
        var distributed = EdgeChecks(certificate, pin, text, pass);
        InviteChecks(certificate, pin, distributed);
        InviteChecks(certificate, pin, distributed, via: true);
        using var other = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-10), DateTimeOffset.UtcNow.AddHours(2));
        EntryFallback(certificate, other, pin);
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
