using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace TABMP.MP;

internal enum PartyReload { Manual, Joined, Desync }

/// <summary>
/// Host-side measurements for a whole map, across multiple lockstep sessions.
/// All transitions run on the game thread with the session's monotonic clock.
/// </summary>
internal sealed class PartyStability
{
	private enum Phase { Paused, Playing, Waiting, Repair, Reload, Ended }
	private readonly double[] _elapsed = new double[6];
	private readonly string _path;
	private readonly string _build;
	private Phase _phase;
	private double _last;
	private int _players, _delay;
	private int _missingMask;
	private double _currentWait;
	private readonly double[] _missingMs = new double[LockstepN.MaxPlayers];
	internal int LongWaits { get; private set; }
	internal double LongestWaitMs { get; private set; }
	internal int LongFrameGaps { get; private set; }
	internal double LongestFrameGapMs { get; private set; }
	private double _nextReport;
	private string _latest = "等待开局";
	private bool _writeFailed;

	internal int Holds { get; private set; }
	internal int Recovered { get; private set; }
	internal int Transient { get; private set; }
	internal int PatchedPlayers { get; private set; }
	internal int LevelOnly { get; private set; }
	internal int Snapshots { get; private set; }
	internal int DesyncReloads { get; private set; }
	internal int JoinReloads { get; private set; }
	internal int ManualReloads { get; private set; }
	internal int Drops { get; private set; }
	internal int Rejoined { get; private set; }
	internal int MemoryRepairs { get; private set; }
	internal double LongestMemoryMs { get; private set; }
	internal int QuickReturns { get; private set; }
	internal int QuickFallbacks { get; private set; }
	internal int BackgroundReloads { get; private set; }
	internal int BackgroundDrops { get; private set; }
	internal double BackgroundMs { get; private set; }
	internal double PlayingMs => _elapsed[(int)Phase.Playing];
	internal double WaitingMs => _elapsed[(int)Phase.Waiting];
	internal double RepairMs => _elapsed[(int)Phase.Repair];
	internal double ReloadMs => _elapsed[(int)Phase.Reload];
	internal double InterruptedMs => WaitingMs + RepairMs + ReloadMs;
	internal bool Reloading => _phase == Phase.Reload;

	internal PartyStability(string gameLog, string build)
	{
		_build = build;
		if (!string.IsNullOrEmpty(gameLog)) _path = Path.ChangeExtension(gameLog, "stability.txt");
	}

	private void Change(double now, Phase next)
	{
		double elapsed = Math.Max(0, now - _last);
		_elapsed[(int)_phase] += elapsed;
		if (_phase == Phase.Waiting)
		{
			if (_currentWait < 50 && _currentWait + elapsed >= 50) LongWaits++;
			_currentWait += elapsed;
			LongestWaitMs = Math.Max(LongestWaitMs, _currentWait);
			for (int i = 1; i < _missingMs.Length; i++)
				if ((_missingMask & (1 << i)) != 0) _missingMs[i] += elapsed;
		}
		if (next != Phase.Waiting) _currentWait = 0;
		_last = now;
		_phase = next;
	}

	internal void Begin(double now, int players, int delay)
	{
		if (!Reloading) _last = now;
		Change(now, Phase.Paused);
		_players = players;
		_delay = delay;
		if (ManualReloads + DesyncReloads + JoinReloads == 0) _latest = "开始联机";
		Write();
	}

	internal void Frame(double now, bool paused, int missingMask)
	{
		if (_phase == Phase.Ended) return;
		// A repair followed by a reload must never also count as a wait for player input.
		Phase next = _phase == Phase.Repair || Reloading ? _phase :
			paused ? Phase.Paused : missingMask != 0 ? Phase.Waiting : Phase.Playing;
		// Sample consecutive normal game frames separately from missing input.
		// A gap can include rendering or scheduling time, not just simulation.
		if (_phase == Phase.Playing && next == Phase.Playing)
		{
			if (now - _last >= 50) LongFrameGaps++;
			LongestFrameGapMs = Math.Max(LongestFrameGapMs, now - _last);
		}
		Change(now, next);
		_missingMask = missingMask;
		if (now >= _nextReport) Write();
	}

	internal void Hold(double now, long tick)
	{
		Change(now, Phase.Repair);
		Holds++;
		_latest = $"第 {tick} 帧出现差异，正在比对";
	}

	internal void Repaired(double now, long tick, int clients, int levelOnly, int snapshots)
	{
		Change(now, Phase.Paused); // Frame resumes timing on the next host pump.
		Recovered++;
		if (clients == 0) Transient++;
		PatchedPlayers += clients;
		LevelOnly += levelOnly;
		Snapshots += snapshots;
		_latest = $"第 {tick} 帧通过复核，修复 {clients} 台，资源修复 {levelOnly} 台，内存重试 {snapshots} 台";
		Write();
	}

	internal void Reload(double now, PartyReload cause, string why)
	{
		if (Reloading) return;
		Change(now, Phase.Reload);
		switch (cause)
		{
		case PartyReload.Desync:
			DesyncReloads++;
			_latest = "失步重载，" + why;
			break;
		case PartyReload.Joined:
			JoinReloads++;
			_latest = "玩家加入或重连";
			break;
		default:
			ManualReloads++;
			_latest = "手动重载";
			break;
		}
		Write();
	}

	internal void Drop() => Drops++;

	internal void MemoryVerified(double elapsed)
	{
		MemoryRepairs++;
		LongestMemoryMs = Math.Max(LongestMemoryMs, elapsed);
	}

	internal void QuickFallback() => QuickFallbacks++;

	internal void BackgroundResult(double elapsed, bool rejoined, bool quick = false)
	{
		if (rejoined) Rejoined++; else BackgroundReloads++;
		if (rejoined && quick) QuickReturns++;
		BackgroundMs += Math.Max(0, elapsed);
		_latest = quick ? "快速校验通过，免读档恢复输入" :
			rejoined ? "后台追帧完成，收到恢复后的首帧输入" : "追帧失败，正在全员重同步";
		Write();
	}

	internal void BackgroundDisconnected(double elapsed)
	{
		BackgroundDrops++;
		BackgroundMs += Math.Max(0, elapsed);
		_latest = "追帧玩家断线，重连后全员重同步";
		Write();
	}

	internal void End(double now)
	{
		Change(now, Phase.Ended);
		Write();
	}

	internal string Report()
	{
		string Seconds(double ms) => (ms / 1000).ToString("0.00", CultureInfo.InvariantCulture);
		var missing = new StringBuilder();
		for (int i = 1; i < _missingMs.Length; i++)
			if (_missingMs[i] > 0) missing.Append($" P{i + 1} {Seconds(_missingMs[i])} 秒");
		if (missing.Length == 0) missing.Append(" 无");
		string rate = PlayingMs > 0 ? (DesyncReloads * 3600000.0 / PlayingMs).ToString("0.00", CultureInfo.InvariantCulture) : "暂无数据";
		int attempts = Recovered - Transient + Rejoined + DesyncReloads;
		string success = attempts == 0 ? "暂无数据" :
			(100.0 * (Recovered - Transient + QuickReturns) / attempts).ToString("0.0", CultureInfo.InvariantCulture) + "%";
		return string.Join(Environment.NewLine, new[]
		{
			$"TABMP {_build}    房主联机统计    最近开局 {_players} 人    输入延迟 {_delay} 帧",
			$"有效游戏 {Seconds(PlayingMs)} 秒    等待玩家 {Seconds(WaitingMs)} 秒    玩家离开 {Drops} 次",
			$"连续等待输入 ≥50 毫秒 {LongWaits} 次    最长 {LongestWaitMs:0} 毫秒",
			$"缺少输入的席位（可重叠）   {missing}",
			$"未等输入时房主画面帧间隔 ≥50 毫秒 {LongFrameGaps} 次    最长 {LongestFrameGapMs:0} 毫秒",
			$"修复等待 {Seconds(RepairMs)} 秒    整档重载 {Seconds(ReloadMs)} 秒    合计中断 {Seconds(InterruptedMs)} 秒",
			$"失步重载 {DesyncReloads} 次    加入或重连重载 {JoinReloads} 次    手动重载 {ManualReloads} 次",
			$"每小时失步重载 {rate}    免读档修复率 {success}",
			$"同帧内存复核通过 {MemoryRepairs} 轮    成功轮次最长用时 {Seconds(LongestMemoryMs)} 秒（含抵达校验帧）",
			$"发起比对 {Holds} 轮    原地恢复 {Recovered} 轮    其中自行恢复 {Transient} 轮",
			$"后台追帧成功 {Rejoined} 次    转全员重载 {BackgroundReloads} 次    追帧断线 {BackgroundDrops} 次    追帧累计 {Seconds(BackgroundMs)} 秒（单独统计）",
			$"后台恢复中，免读档回归 {QuickReturns} 次    快修转单机读档 {QuickFallbacks} 次",
			$"成功修复 {PatchedPlayers} 台次    其中仅基地数值 {LevelOnly} 台次    其中内存快照重试 {Snapshots} 台次",
			$"最近事件    {_latest}",
			"",
			"同一地图跨读档累计。等待、修复、重载互不重复，主动暂停不计入有效游戏时间。",
			"按房主每帧采样。缺少输入可能来自网络或队友电脑。画面帧间隔包含模拟、绘制和系统调度时间。",
			"免读档修复率统计常规纠正和免读档回归占比。单机读档回归与失步全员重载计入分母。排除常规自行恢复、加入和手动重载。",
			"本表只统计房主观察到的等待。当前文件会定期更新，逐次记录见同目录 TABMP 日志。"
		});
	}

	private void Write()
	{
		_nextReport = _last + 30000;
		if (_path == null) return;
		try
		{
			File.WriteAllText(_path, Report(), new UTF8Encoding(true));
			_writeFailed = false;
		}
		catch (Exception e)
		{
			if (!_writeFailed) Log.Warn("Party statistics unavailable: " + e.Message);
			_writeFailed = true;
		}
	}
}
