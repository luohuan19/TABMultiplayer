using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TABMP.Net;

/// <summary>Local launch settings. Only the guest endpoint is shared in an invitation.</summary>
public static class RelayEndpoint
{
	public const int GamePort = 27077;
	public const int LinkPort = 27078;

	public static string Helper(string modDir) => Path.Combine(modDir, "relay", "tabmp-relay.exe");

	// Match privateIP in relay/main.go. Reject shorthand, DNS, IPv6 and noncanonical IPs.
	public static bool ValidAddress(string address)
	{
		if (!IPAddress.TryParse(address, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
			ip.ToString() != address) return false;
		var b = ip.GetAddressBytes();
		return b[0] == 10 || b[0] == 127 || (b[0] == 100 && b[1] >= 64 && b[1] <= 127) ||
			(b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
	}

	public static bool ValidPort(int port) => port > 0 && port <= 65535;

	public static bool ValidHost(string address, int game, int link) =>
		ValidAddress(address) && ValidPort(game) && ValidPort(link) && game != link;

	// Run off the UI thread. A plain TCP connect can succeed even if the server
	// rejects this host. Only the server's full reply constitutes a positive check.
	public static (string Mode, int Port, long Ms) Probe(string address, int link)
	{
		if (!ValidAddress(address) || !ValidPort(link)) throw new ArgumentException();
		using var client = new TcpClient(AddressFamily.InterNetwork);
		var elapsed = Stopwatch.StartNew();
		const int timeout = 3000;
		var pending = client.BeginConnect(IPAddress.Parse(address), link, null, null);
		using (var wait = pending.AsyncWaitHandle)
		{
			if (!wait.WaitOne(timeout)) throw new TimeoutException();
			client.EndConnect(pending);
		}
		using var stream = client.GetStream();
		stream.WriteTimeout = stream.ReadTimeout = timeout;
		byte[] request = Encoding.ASCII.GetBytes("TABMP-CHECK/1\n");
		stream.Write(request, 0, request.Length);
		var line = new StringBuilder();
		while (line.Length < 40 && elapsed.ElapsedMilliseconds < timeout)
		{
			int b = stream.ReadByte();
			if (b < 0) break;
			if (b == '\n')
			{
				var parts = line.ToString().Split(' ');
				if (parts.Length == 3 && parts[0] == "TABMP/1" &&
					(parts[1] == "SYNC" || parts[1] == "RELAY" || parts[1] == "BUSY") &&
					int.TryParse(parts[2], out var port) && ValidPort(port))
					return (parts[1], port, elapsed.ElapsedMilliseconds);
				break;
			}
			line.Append((char)b);
		}
		throw new InvalidDataException();
	}
}
