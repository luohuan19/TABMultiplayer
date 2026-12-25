using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace TABMP.Net;

/// <summary>
/// The host's listener in the 3+ player mode: accepts any number of connections, handshakes each on its own thread
/// and queues the good ones (<see cref="Accepted"/>) for the session to take in as players.
/// </summary>
public sealed class PeerListener : IDisposable
{
	private TcpListener _l;

	private volatile bool _disposed;

	public readonly ConcurrentQueue<Peer> Accepted = new ConcurrentQueue<Peer>();

	public string Error;

	/// <summary>Starts listening. The session decides who joins, so the handshake never reports "full" here.</summary>
	public static PeerListener Start(int port, bool localOnly = false)
	{
		Secure.Full = (string ip) => false;
		PeerListener pl = new PeerListener
		{
			_l = new TcpListener(localOnly ? IPAddress.Loopback : IPAddress.Any, port)
		};
		pl._l.Start();
		Thread thread = new Thread((ThreadStart)delegate
		{
			while (!pl._disposed)
			{
				try
				{
					TcpClient c = pl._l.AcceptTcpClient();
					Thread thread2 = new Thread((ThreadStart)delegate
					{
						if (Secure.ServerHandshake(c, out var why))
						{
							pl.Accepted.Enqueue(Peer.FromAccepted(c));
							return;
						}
						Secure.LogRefused(why);
						try
						{
							c.Close();
						}
						catch
						{
						}
					});
					thread2.IsBackground = true;
					thread2.Name = "TABMP net handshake";
					thread2.Start();
				}
				catch (Exception ex)
				{
					if (!pl._disposed)
					{
						pl.Error = "listen: " + ex.Message;
						Thread.Sleep(500);
					}
				}
			}
		});
		thread.IsBackground = true;
		thread.Name = "TABMP net accept (party)";
		thread.Start();
		return pl;
	}

	public void Dispose()
	{
		_disposed = true;
		try
		{
			_l?.Stop();
		}
		catch
		{
		}
	}
}
