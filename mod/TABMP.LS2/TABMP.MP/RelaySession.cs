using TABMP.Net;

namespace TABMP.MP;

public sealed partial class Session
{
	private RelayHost _relay;
	private int _lastRelayStatus = RelayHost.Connecting;

	// Both the two-player and party listeners must bind successfully before the
	// helper can point the server at our game port. A resync keeps this link.
	private void StartRelay()
	{
		if (!Cfg.UseRelay) return;
		try
		{
			_relay = RelayHost.Start(Cfg);
			_lastRelayStatus = RelayHost.Connecting;
			Log.Info("TABMP relay helper started for the local game listener.");
		}
		catch
		{
			_peer?.Dispose();
			_pl?.Dispose();
			_peer = null;
			_pl = null;
			throw;
		}
	}

	private void StopRelay()
	{
		_relay?.Dispose();
		_relay = null;
	}

	public string RelayStatus
	{
		get
		{
			if (!Cfg.UseRelay || !Coop) return "";
			if (!HostMode) return UiText.Chinese ? "经中心服务器加入" : "Via relay";
			int status = _relay?.Status ?? RelayHost.Stopped;
			switch (status)
			{
			case RelayHost.Connecting:
				return UiText.Chinese ? "正在连接中心服务器…" : "Connecting to relay...";
			case RelayHost.Retrying:
				return UiText.Chinese ? "中心服务器未连接，每 3 秒重试" : "Relay offline, retrying every 3 s";
			case RelayHost.Stopped:
				return UiText.Chinese ? "中心服务器助手未运行，请检查安装包并重新开房" : "Relay helper stopped. Check the installation and host again.";
			default:
				return UiText.Chinese ? $"中心服务器已连接 · 握手 {status} ms" : $"Relay connected · handshake {status} ms";
			}
		}
	}

	private void ReportRelayChanges()
	{
		if (_relay == null || _relay.Status == _lastRelayStatus) return;
		_lastRelayStatus = _relay.Status;
		ShowNotice(RelayStatus, _lastRelayStatus < 0 ? 12000 : 4000);
	}
}
