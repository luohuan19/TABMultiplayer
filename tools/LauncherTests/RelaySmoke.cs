using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using TABMP;
using TABMP.Net;

/// <summary>Optional local test using the actual bundled helper. No game or NetBird install needed.</summary>
internal static class RelaySmoke
{
	public static void Run(string modDir)
	{
		const string ip = "127.0.0.1";
		using var game = new TcpListener(IPAddress.Loopback, 0);
		using var players = new TcpListener(IPAddress.Loopback, 0);
		using var link = new TcpListener(IPAddress.Loopback, 0);
		game.Start();
		players.Start();
		link.Start();
		var c = new Config
		{
			Mode = Mode.Host, ModDir = Path.GetFullPath(modDir), UseRelay = true, RelayAddress = ip,
			Port = ((IPEndPoint)game.LocalEndpoint).Port,
			RelayPort = ((IPEndPoint)players.LocalEndpoint).Port,
			RelayLinkPort = ((IPEndPoint)link.LocalEndpoint).Port
		};
		game.Stop();
		using var listener = PeerListener.Start(c.Port, localOnly: true);
		players.Stop();
		link.Stop();
		var start = new ProcessStartInfo(RelayEndpoint.Helper(c.ModDir),
			$"server -sync -bind {ip} -host-ip {ip} -players {ip} -game-port {c.RelayPort} -link-port {c.RelayLinkPort}")
		{
			UseShellExecute = false, CreateNoWindow = true
		};
		using var server = new Process { StartInfo = start };
		bool Ready()
		{
			if (server.HasExited) throw new Exception("Test server exited.");
			try
			{
				var result = RelayEndpoint.Probe(ip, c.RelayLinkPort);
				return result.Mode == "SYNC" && result.Port == c.RelayPort;
			}
			catch (SocketException) { return false; }
		}
		static void Wait(Func<bool> condition, string description)
		{
			if (!SpinWait.SpinUntil(condition, 8000)) throw new Exception("Timeout waiting for " + description);
		}
		void Stop()
		{
			if (!server.HasExited) server.Kill();
			server.WaitForExit();
		}

		server.Start();
		try
		{
			Wait(Ready, "launcher probe");
			using (var helper = RelayHost.Start(c))
			{
				Wait(() => helper.Status >= 0, "helper handshake");
				if (RelayEndpoint.Probe(ip, c.RelayLinkPort).Mode != "BUSY") throw new Exception("Host slot not reserved");
				string status = StatusServer.Query(ip, c.RelayPort, 3000, out string error);
				if (status != StatusServer.Text) throw new Exception("Lobby query failed " + error);
				using (var client = Peer.Connect(ip, c.RelayPort))
				{
					Wait(() => client.Connected && !listener.Accepted.IsEmpty, "TABMP handshake");
					if (!listener.Accepted.TryDequeue(out var host)) throw new Exception("Missing game peer");
					using (host)
					{
						client.Send(MsgType.Ping, BitConverter.GetBytes(1234L));
						Wait(() => host.TryReceive(out var t, out var data) && t == MsgType.Ping &&
							BitConverter.ToInt64(data) == 1234L, "client ping");
						host.Send(MsgType.Pong, BitConverter.GetBytes(1234L));
						Wait(() => client.TryReceive(out var t, out var data) && t == MsgType.Pong &&
							BitConverter.ToInt64(data) == 1234L, "host pong");
						// Exercise read-ahead with back-to-back inputs, a payload larger than
						// the read buffer and a zero-length message on the same socket.
						var large = new byte[32769];
						large[0] = 55;
						large[32768] = 56;
						host.Send(MsgType.File, large);
						host.Send(MsgType.SyncEnd, Array.Empty<byte>());
						for (int i = 0; i < 60; i++)
						{
							host.SendFrame(PartyFrame.Input(0, i, new()));
							host.SendFrame(PartyFrame.Checksum(i, (ulong)i));
						}
						byte[] Next(MsgType expected)
						{
							MsgType type = default;
							byte[] data = null;
							Wait(() => client.TryReceive(out type, out data), "host input burst");
							if (type != expected) throw new Exception("Expected " + expected + ", got " + type);
							return data;
						}
						if (!Next(MsgType.File).AsSpan().SequenceEqual(large) || Next(MsgType.SyncEnd).Length != 0)
							throw new Exception("Corrupted file or boundary");
						for (int i = 0; i < 60; i++)
						{
							var input = Next(MsgType.InputN);
							var check = Next(MsgType.Checksum);
							if (PartyFrame.ReadInput(input, out int slot, out long tick).Count != 0 || slot != 0 || tick != i ||
								BitConverter.ToInt64(check, 0) != i || BitConverter.ToUInt64(check, 8) != (ulong)i)
								throw new Exception("Out-of-order stream at tick " + i);
						}
					}
				}
				Stop();
				Wait(() => helper.Status == RelayHost.Retrying, "disconnect notification");
				server.Start();
				Wait(() => helper.Status >= 0, "automatic reconnect");
			}
			Wait(Ready, "release of host slot on disposal");
		}
		finally { Stop(); }
	}
}
