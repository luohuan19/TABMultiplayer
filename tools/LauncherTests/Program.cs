using System;
using System.IO;
using System.Linq;
using System.Reflection;
using TABMP;
using TABMP.Launcher;
using TABMP.Net;

internal static class Program
{
	private static void Check(bool ok, string what)
	{
		if (!ok) throw new Exception(what);
		Console.WriteLine("PASS " + what);
	}

	private static void CheckNetwork(LauncherSettings settings, string file)
	{
		var c = new Config();
		settings.ApplyNetwork(c);
		Check(!settings.UseRelay && !c.UseRelay && c.Upnp && c.Mode == Mode.Host &&
			c.Port == 27077, "old launcher settings still host directly");
		Check(new[] { "10.12.0.1", "127.0.0.1", "100.64.0.1", "100.127.255.254", "172.16.0.1",
			"172.31.255.254", "192.168.1.2" }.All(RelayEndpoint.ValidAddress), "supported private IPv4 ranges");
		Check(!new[] { "", "localhost", "::1", "127.1", "0.0.0.0", "100.63.0.1", "100.128.0.1", "172.32.1.1",
			"192.0.2.1", "010.0.0.1", "10.0.0.1 -link-port 1" }.Any(RelayEndpoint.ValidAddress), "ambiguous and public relay addresses rejected");
		const string cloud = "100.100.1.2";
		Check(!RelayEndpoint.ValidHost(cloud, 0, 1) && !RelayEndpoint.ValidHost(cloud, 1, 65536) &&
			!RelayEndpoint.ValidHost(cloud, 27078, 27078) && RelayEndpoint.ValidHost(cloud, 27077, 27078),
			"distinct server ports required");
		settings.UseRelay = true;
		settings.Port = 27100;
		settings.RelayPort = 27200;
		settings.RelayLinkPort = 27300;
		settings.RelayAddress = cloud;
		settings.Save(file);
		var host = LauncherSettings.Load(file);
		Check(!host.CanHost(file), "missing helper prevents unattended relay hosting");
		host.ApplyNetwork(c);
		host.ApplyRecovery(c);
		var copy = Config.Deserialize(c.Serialize());
		Check(copy.Mode == Mode.Host && copy.UseRelay && !copy.Upnp && copy.Port == 27100 &&
			copy.RelayAddress == cloud && copy.RelayPort == 27200 && copy.RelayLinkPort == 27300 && copy.MemoryRepair,
			"host local, player, and link ports survive settings and AppDomain transport with memory repair");
		var inv = new Invite { Password = "abc_+=测试", Host = "房主", Addresses = { "10.0.0.9" } };
		inv.SetRelay(copy.RelayAddress, copy.RelayPort);
		string link = inv.ToLink();
		var parsed = Invite.Find(link);
		Check(parsed.Relay && parsed.Addresses.SequenceEqual(new[] { cloud }) && parsed.Port == 27200 &&
			!link.Contains("10.0.0.9") && !link.Contains("27300") && parsed.Password == inv.Password &&
			parsed.Host == inv.Host, "cloud invitations share only the player endpoint and existing invite fields");
		Check(Invite.Find(link.Replace(cloud, cloud + ",10.0.0.9")) == null &&
			Invite.Find(link.Replace(cloud, "example.com")) == null && Invite.Find(link.Replace("27200", "0")) == null,
			"invalid relay invitations are rejected");
		host.SetJoinTarget(parsed.Relay, parsed.Addresses[0], parsed.Port);
		host.ApplyNetwork(c);
		Check(c.Mode == Mode.Join && c.UseRelay && c.JoinAddress == cloud && c.Port == 27200 &&
			!c.Upnp && host.JoinAddress == "100.78.0.8", "joining via relay preserves the direct address");
		bool blocked = false;
		try { using var unexpected = RelayHost.Start(c); } catch (ArgumentException) { blocked = true; }
		Check(blocked, "joiners never start the host helper");
		var direct = Invite.Find("tabmp://join/?a=lan.example,192.168.0.1&p=27000");
		host.SetJoinTarget(direct.Relay, direct.Addresses[0], direct.Port);
		host.ApplyNetwork(c);
		Check(!c.UseRelay && c.JoinAddress == "lan.example" && c.Port == 27000 &&
			host.RelayAddress == cloud, "legacy invitation selects direct mode and preserves the relay");
		host.Hosting = true;
		host.ApplyNetwork(c);
		Check(!c.UseRelay && c.Upnp && c.Port == 27100 && !c.Serialize().Contains(cloud),
			"return to direct hosting restores router preference and clears cloud route");
	}

	private static void Main()
	{
		var file = Path.GetTempFileName();
		try
		{
			File.WriteAllText(file, "name=玩家六号\nplayers=6\nhostsave=Host\njoin=100.78.0.8\nhostpassword=Game\n");
			var settings = LauncherSettings.Load(file);
			Check(settings.Chinese && settings.Recovery == RecoveryMode.Standard, "upgrade keeps standard mode, defaults to Chinese");
			Check(!LauncherSettings.MenuRequested(Array.Empty<string>()) &&
				LauncherSettings.MenuRequested(new[] { "--menu" }) && !LauncherSettings.MenuRequested(new[] { "--memory-repair" }),
				"double-click always opens launcher, explicit menu shortcut still works");
			settings.Chinese = false;
			settings.Recovery = RecoveryMode.Memory;
			settings.Save(file);
			settings = LauncherSettings.Load(file);
			Check(!settings.Chinese && settings.Recovery == RecoveryMode.Memory, "language and mode survive reopening");
			Check(settings.Name == "玩家六号" && settings.Players == 6 && settings.HostSave == "Host" &&
				settings.JoinAddress == "100.78.0.8" && settings.HostPassword == "Game", "names, addresses, passwords and save names stay literal");
			CheckNetwork(settings, file);
			var relayDir = Environment.GetEnvironmentVariable("TABMP_TEST_RELAY_DIR");
			if (!string.IsNullOrEmpty(relayDir))
			{
				RelaySmoke.Run(relayDir);
				Console.WriteLine("PASS bundled helper probe, lobby, reconnect and shutdown");
			}
			File.WriteAllText(file, "language=unknown\nrecovery=9000\n");
			var unknown = LauncherSettings.Load(file);
			Check(unknown.Chinese && unknown.Recovery == RecoveryMode.Standard, "invalid preferences fall back safely");

			var cfg = new Config();
			settings.RestoreRecovery(cfg, unattended: true);
			Check(!cfg.BackgroundCatchUp, "unattended tests ignore saved mode");
			settings.RestoreRecovery(cfg, unattended: false);
			Check(cfg.BackgroundCatchUp && cfg.MemoryRepair && !cfg.RollingCheckpoints, "EXE reuses memory repair");
			cfg = new Config { BackgroundCatchUp = true, RollingCheckpoints = true };
			settings.RestoreRecovery(cfg, unattended: false);
			Check(LauncherSettings.SelectedRecovery(cfg) == RecoveryMode.Checkpoints && settings.Recovery == RecoveryMode.Memory,
				"explicit shortcut wins for this launch without overwriting the EXE setting");
			foreach (var mode in new[] { RecoveryMode.Memory, RecoveryMode.Checkpoints, RecoveryMode.Background, RecoveryMode.Standard })
			{
				settings.Recovery = mode;
				settings.ApplyRecovery(cfg);
				var copy = Config.Deserialize(cfg.Serialize());
				Check(LauncherSettings.SelectedRecovery(copy) == mode &&
					copy.MemoryRepair == (mode == RecoveryMode.Memory) && copy.RollingCheckpoints == (mode == RecoveryMode.Checkpoints) &&
					copy.BackgroundCatchUp == (mode != RecoveryMode.Standard) && copy.AutoResync && copy.Repair &&
					copy.ChecksumInterval == 1, "mode round trip " + mode);
			}

			UiText.Chinese = true;
			string original = cfg.Serialize();
			Check(LauncherText.ModeName(RecoveryMode.Memory) == "优先内存修复" && LauncherText.LaunchHost == "创建房间" &&
				LauncherText.TestKeysHint.Contains("Ctrl+Shift+D"), "Chinese launcher and test entry");
			Check(UiText.Duration("100 days") == "100 天" && SeedBook.DurationNames.All(n => n != UiText.Duration(n)) &&
				SeedBook.PopulationNames.All(n => n != UiText.Population(n)) && SeedBook.DurationText(1f) == "100 days",
				"localize durations and difficulty on display only");
			Check(UiText.Map("The Deep Forest") == "幽深森林" && UiText.Map("我的自定义地图") == "我的自定义地图" &&
				UiText.LobbyState("host") == "房主" && UiText.ColorName("orange") == "橙色", "lobby values");
			Check(UiText.RepairSummary("1 of 5 clients corrected in 1.4 s") == "已修复 1/5 台客户机，耗时 1.4 秒" &&
				UiText.RepairSummary("2 units repaired in 0,5 s") == "已修复 2 个单位，耗时 0,5 秒", "host and client repair summaries");
			Check(UiText.ResyncReason("the states differed from tick 817; party repair failed: timeout") ==
				"从第 817 帧起状态不一致，局部修复失败" && UiText.ResyncReason("unknown detail") == "unknown detail" &&
				UiText.ResyncReason("background catch-up failed for slot 5 from tick 46: timeout") == "玩家 P6 从第 46 帧失步，单人恢复失败",
				"desync tick and unknown diagnostics");
			var labels = typeof(LauncherText).GetProperties(BindingFlags.Static | BindingFlags.Public);
			foreach (var label in labels)
			{
				UiText.Chinese = true;
				var chinese = (string)label.GetValue(null);
				UiText.Chinese = false;
				var english = (string)label.GetValue(null);
				if (string.IsNullOrWhiteSpace(english) || string.IsNullOrWhiteSpace(chinese) || chinese == english ||
					!chinese.Any(c => c >= '\u4e00' && c <= '\u9fff')) throw new Exception("Untranslated " + label.Name);
			}
			Check(labels.Length > 250, $"both languages available for all {labels.Length} captions and tooltips");
			Check(LauncherText.Play == "Play" && UiText.LobbyState("in game") == "in game" &&
				UiText.RepairSummary("1 of 5 clients corrected in 1.4 s") == "1 of 5 clients corrected in 1.4 s" &&
				UiText.ResyncReason("the states differed from tick 84") == "the states differed from tick 84", "English fallback");
			Check(cfg.Serialize() == original, "UI language does not affect serialized game settings");
		}
		finally
		{
			File.Delete(file);
		}
	}
}
