using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using TABMP.Net;
using Txt = TABMP.Launcher.LauncherText;

namespace TABMP.Launcher;

internal sealed partial class MainForm
{
	private ComboBox _networkMode;
	private Control[] _directControls;
	private Panel _relayPanel;
	private TextBox _relayAddress;
	private NumericUpDown _relayPort, _linkPort;
	private Label _hostPortLabel, _joinAddressLabel, _joinPortLabel, _probeResult;
	private Button _probe;
	private int _routeGeneration;
	private bool _loadingRoute;

	private void BuildRouteControls(Panel page, int firstDirectControl)
	{
		page.Controls.Add(Theme.L(Txt.NetworkMode, 408, 24, Theme.Body, Theme.Sub));
		_networkMode = Theme.Combo(524, 20, 216);
		_networkMode.Items.AddRange(new object[] { Txt.DirectMode, Txt.RelayMode });
		_networkMode.SelectionChangeCommitted += delegate
		{
			RememberRoute();
			_s.UseRelay = _networkMode.SelectedIndex == 1;
			LoadRoute();
			if (_s.Hosting)
			{
				if (!_s.UseRelay && string.IsNullOrEmpty(_publicIp)) FetchPublicIp();
				CheckFirewall();
			}
			else QueryLobby(userAsked: false);
		};
		page.Controls.Add(_networkMode);

		_directControls = _hostPanel.Controls.Cast<Control>().Skip(firstDirectControl).ToArray();
		_relayPanel = new Panel { Location = new Point(16, 164), Size = new Size(680, 152), BackColor = Theme.Card };
		var controls = _relayPanel.Controls;
		controls.Add(Theme.L(Txt.RelayAddress, 0, 0, Theme.Small, Theme.Sub));
		controls.Add(Theme.L(Txt.RelayPort, 234, 0, Theme.Small, Theme.Sub));
		controls.Add(Theme.L(Txt.LinkPort, 346, 0, Theme.Small, Theme.Sub));
		_relayAddress = Theme.Box("", 0, 21, 216);
		_relayAddress.MaxLength = 15;
		_relayPort = Theme.Num(RelayEndpoint.GamePort, 1, 65535, 234, 21, 96);
		_linkPort = Theme.Num(RelayEndpoint.LinkPort, 1, 65535, 346, 21, 106);
		controls.AddRange(new Control[] { _relayAddress, _relayPort, _linkPort });
		_probe = Theme.Btn(Txt.TestRelay, 0, 54, 136, 30);
		_probe.Click += async delegate { await CheckRelay(); };
		controls.Add(_probe);
		_probeResult = Theme.L("", 146, 60, Theme.Small, Theme.Sub, 530);
		controls.Add(_probeResult);
		controls.Add(Theme.L(Txt.RelayHint, 0, 102, Theme.Small, Theme.Sub, 466));
		var invite = Theme.Btn(Txt.CopyInvite, 492, 14, 188);
		Theme.Tip.SetToolTip(invite, Txt.RelayInviteHint);
		invite.Click += delegate { CopyInvite(invite); };
		controls.Add(invite);
		var folder = Theme.Btn(Txt.ServerFolder, 492, 96, 188);
		folder.Click += delegate
		{
			var path = Path.Combine(_modDir, "server");
			try
			{
				if (File.Exists(Path.Combine(path, "TABMP-server.zip")))
				{
					Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
					return;
				}
			}
			catch { }
			MessageBox.Show(this, Txt.MissingServer, "TABMP");
		};
		controls.Add(folder);
		_hostPanel.Controls.Add(_relayPanel);
		_relayAddress.TextChanged += delegate { InvalidateRoute(); };
		_relayPort.ValueChanged += delegate { InvalidateRoute(); };
		_linkPort.ValueChanged += delegate { InvalidateRoute(); };
		_joinAddr.TextChanged += delegate { InvalidateRoute(); };
		_joinPort.ValueChanged += delegate { InvalidateRoute(); };
		LoadRoute();
	}

	private void InvalidateRoute()
	{
		if (_loadingRoute) return;
		_routeGeneration++;
		_querying = false;
		_probeResult.Text = "";
		_probe.Enabled = true;
		_lobbyRows.Controls.Clear();
		_lobbyHead.Text = _s.UseRelay ? Txt.RelayJoinHint : Txt.LobbyHint;
		_lobbyHead.ForeColor = Theme.Sub;
	}

	private void ChangeRole(bool hosting)
	{
		if (_s.Hosting == hosting) return;
		RememberRoute();
		_s.Hosting = hosting;
		LoadRoute();
		UpdateHostJoin();
		if (hosting)
		{
			if (!_s.UseRelay && string.IsNullOrEmpty(_publicIp)) FetchPublicIp();
			CheckFirewall();
		}
		else QueryLobby(userAsked: false);
	}

	// One relay endpoint shared by both roles. Keep the previous direct address
	// separate, including when an invitation changes the active network mode.
	private void RememberRoute()
	{
		_s.RelayLinkPort = (int)_linkPort.Value;
		if (_s.UseRelay && _s.Hosting)
		{
			_s.RelayAddress = _relayAddress.Text.Trim();
			_s.RelayPort = (int)_relayPort.Value;
			return;
		}
		string address = _joinAddr.Text.Trim();
		if (address.IndexOf("tabmp://", StringComparison.OrdinalIgnoreCase) >= 0) return;
		if (_s.UseRelay)
		{
			_s.RelayAddress = address;
			_s.RelayPort = (int)_joinPort.Value;
		}
		else
		{
			_s.JoinAddress = address;
			_s.JoinPort = (int)_joinPort.Value;
		}
	}

	private void LoadRoute()
	{
		_loadingRoute = true;
		bool relay = _s.UseRelay;
		try
		{
			_networkMode.SelectedIndex = relay ? 1 : 0;
			foreach (var control in _directControls) control.Visible = !relay;
			_relayPanel.Visible = relay;
			_hostPortLabel.Text = relay ? Txt.LocalPort : Txt.Port;
			Theme.Tip.SetToolTip(_port, relay ? Txt.RelayHint : Txt.PortHint);
			_relayAddress.Text = _s.RelayAddress;
			_relayPort.Value = Clamp(_relayPort, _s.RelayPort);
			_linkPort.Value = Clamp(_linkPort, _s.RelayLinkPort);
			_joinAddressLabel.Text = relay ? Txt.RelayAddress : Txt.HostAddress;
			_joinPortLabel.Text = relay ? Txt.RelayPort : Txt.Port;
			Theme.Tip.SetToolTip(_joinAddr, relay ? Txt.RelayJoinHint : Txt.AddressHint);
			_joinAddr.Items.Clear();
			if (!relay) foreach (var host in _s.RecentHosts) _joinAddr.Items.Add(host);
			_joinAddr.SelectedIndex = -1;
			_joinAddr.Text = relay ? _s.RelayAddress : _s.JoinAddress;
			_joinPort.Minimum = relay ? 1 : 1025;
			_joinPort.Maximum = relay ? 65535 : 65000;
			_joinPort.Value = Clamp(_joinPort, relay ? _s.RelayPort : _s.JoinPort);
			_joinPort.Text = _joinPort.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
		}
		finally { _loadingRoute = false; }
		InvalidateRoute();

		static decimal Clamp(NumericUpDown box, int value) => Math.Max(box.Minimum, Math.Min(box.Maximum, value));
	}

	private bool ValidateRoute(bool host)
	{
		if (!_s.Hosting && _joinAddr.Text.IndexOf("tabmp://", StringComparison.OrdinalIgnoreCase) >= 0)
		{
			MessageBox.Show(this, Txt.NoInvite, "TABMP");
			return false;
		}
		if (!_s.UseRelay) return true;
		string error = !RelayEndpoint.ValidAddress(_s.RelayAddress) ? Txt.RelayInvalid :
			host && _s.RelayPort == _s.RelayLinkPort ? Txt.SamePorts :
			host && !File.Exists(RelayEndpoint.Helper(_modDir)) ? Txt.MissingHelper : null;
		if (error == null) return true;
		MessageBox.Show(this, error, "TABMP", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
		if (_s.Hosting) _relayAddress.Focus();
		else _joinAddr.Focus();
		return false;
	}

	private async Task CheckRelay()
	{
		RememberRoute();
		if (!ValidateRoute(host: true)) return;
		int generation = _routeGeneration;
		string address = _s.RelayAddress;
		int link = _s.RelayLinkPort;
		_probe.Enabled = false;
		_probeResult.ForeColor = Theme.Sub;
		_probeResult.Text = Txt.Checking;
		try
		{
			var result = await Task.Run(() => RelayEndpoint.Probe(address, link));
			if (IsDisposed || generation != _routeGeneration) return;
			bool busy = result.Mode == "BUSY", match = result.Port == _s.RelayPort;
			_probeResult.Text = busy ? Txt.RelayBusy : !match ? Txt.RelayPortMismatch(result.Port)
				: Txt.RelayReady(result.Ms, result.Mode == "SYNC");
			_probeResult.ForeColor = match && result.Mode == "SYNC" ? Theme.Good : Theme.Warn;
		}
		catch
		{
			if (IsDisposed || generation != _routeGeneration) return;
			_probeResult.Text = Txt.ProbeError;
			_probeResult.ForeColor = Theme.Bad;
		}
		finally
		{
			if (!IsDisposed && generation == _routeGeneration) _probe.Enabled = true;
		}
	}
}
