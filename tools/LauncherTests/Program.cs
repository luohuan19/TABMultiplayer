using System;
using System.IO;
using System.Linq;
using System.Reflection;
using TABMP;
using TABMP.Launcher;

internal static class Program
{
	private static void Check(bool ok, string what)
	{
		if (!ok) throw new Exception(what);
		Console.WriteLine("PASS " + what);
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
