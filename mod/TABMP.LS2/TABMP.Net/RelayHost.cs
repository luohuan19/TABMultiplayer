using System;
using System.Diagnostics;
using System.IO;

namespace TABMP.Net;

/// <summary>One hidden helper per host session, started only after the loopback listener is ready.</summary>
internal sealed class RelayHost : IDisposable
{
	private readonly Process _process;
	private volatile int _status = Connecting;
	internal const int Connecting = -1, Retrying = -2, Stopped = -3;
	internal int Status => _status; // Nonnegative values are the last successful handshake time in ms.

	public static RelayHost Start(Config c)
	{
		if (!c.UseRelay || c.Mode != Mode.Host || !RelayEndpoint.ValidPort(c.Port) ||
			!RelayEndpoint.ValidHost(c.RelayAddress, c.RelayPort, c.RelayLinkPort))
			throw new ArgumentException("Invalid TABMP relay settings.");
		var path = Path.GetFullPath(RelayEndpoint.Helper(c.ModDir));
		if (!File.Exists(path)) throw new FileNotFoundException("Missing relay/tabmp-relay.exe", path);
		var process = new Process
		{
			StartInfo = new ProcessStartInfo(path,
				$"host -managed -server {c.RelayAddress} -link-port {c.RelayLinkPort} -game-port {c.Port}")
			{
				WorkingDirectory = Path.GetDirectoryName(path),
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardInput = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true
			}
		};
		var host = new RelayHost(process);
		try
		{
			process.Start();
			process.BeginOutputReadLine();
			process.BeginErrorReadLine();
			return host;
		}
		catch
		{
			host.Dispose();
			throw;
		}
	}

	private RelayHost(Process process)
	{
		_process = process;
		process.OutputDataReceived += (_, e) =>
		{
			string line = e.Data;
			if (line == null) _status = Stopped;
			else if (line == "RETRY") _status = Retrying;
			else if (line.StartsWith("READY ", StringComparison.Ordinal) &&
				int.TryParse(line.Substring(6), out int ms) && ms >= 0) _status = ms;
		};
	}

	public void Dispose()
	{
		// Closing this pipe is also automatic when the parent process dies.
		try { _process.StandardInput.Close(); } catch { }
		try
		{
			if (!_process.WaitForExit(500)) _process.Kill();
		}
		catch (InvalidOperationException) { }
		catch (System.ComponentModel.Win32Exception) { }
		_process.Dispose();
	}
}
