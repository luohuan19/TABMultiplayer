using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

public sealed partial class Session
{
	private const int MemoryCapability = 0x314D4254; // TBM1 instead of TBC1
	private const byte RepUnits = 15, RepRows = 16, RepPatch = 17, RepFull = 18, RepVerified = 19;
	private const int MaxPatchUnits = 256;
	private const int MaxPatchBytes = 2 * 1024 * 1024;
	private const int MaxSnapshotBytes = 12 * 1024 * 1024;
	private const double LocalPatchMs = 2000, MemoryLimitMs = 5000;
	private bool _hostOffersMemory, _memoryArmed, _memoryRound, _sampleWarning;
	private ProbeHistory _probes;
	private long _memoryVerifiedFrom = -1;
	private readonly Dictionary<PartyPeer, long> _memoryStable = new Dictionary<PartyPeer, long>();
	private UnitEvidence _units;
	private ulong _heldUnitHash, _heldGridHash;

	private void ResetMemoryMode()
	{
		_memoryArmed = _sampleWarning = false;
		_probes = null;
		_memoryStable.Clear();
		_memoryVerifiedFrom = -1;
	}

	private void BeginMemoryMode()
	{
		if (!Cfg.MemoryRepair) return;
		_memoryArmed = IsClient ? _hostOffersMemory :
			Cfg.AutoResync && InGame.Count() >= 2 && InGame.All(p => p.CanMemoryRepair);
		if (!_memoryArmed)
		{
			Log.Info("Memory repair unavailable for this roster. Using ordinary party repair.");
			return;
		}
		_probes = new ProbeHistory();
		if (HostMode) foreach (var p in InGame) p.Probes = new ProbeHistory();
		Log.Info("Memory repair armed: shared colony, 5 s total hold budget");
	}

	private void SampleUnits(long tick)
	{
		if (!_memoryArmed) return;
		try
		{
			var snap = Checksum.Get(tick);
			if (snap != null) _probes.Store(tick, snap.EntityHash, UnitEvidence.Sample(snap, tick));
		}
		catch (Exception e)
		{
			// A missing sample may never authorize the numbers-only shortcut.
			if (!_sampleWarning) Log.Warn("Unit sample unavailable: " + (e.InnerException ?? e).Message);
			_sampleWarning = true;
		}
	}

	private void SendChecksumWithProbe(long tick, ulong hash)
	{
		_peer?.Send(MsgType.Checksum, w =>
		{
			w.Write(tick);
			w.Write(hash);
			WriteProbe(w, tick);
		});
	}

	private void WriteProbe(BinaryWriter w, long tick)
	{
		if (_memoryArmed && _probes.TryGet(tick, out ulong entities, out ulong sample))
		{
			w.Write(entities);
			w.Write(sample);
		}
	}

	private void ReceiveProbe(PartyPeer p, long tick, BinaryReader r)
	{
		if (_memoryArmed && p.Probes != null && r.BaseStream.Length - r.BaseStream.Position == 16)
			p.Probes.Store(tick, r.ReadUInt64(), r.ReadUInt64());
	}

	private bool CanCompareUnits(PartyPeer p, long tick, out bool differ)
	{
		differ = false;
		if (!_memoryArmed || p.Probes == null ||
			!_probes.TryGet(tick, out var mine, out var sample) ||
			!p.Probes.TryGet(tick, out var theirs, out var other)) return false;
		differ = mine != theirs || sample != other;
		return true;
	}

	private void ObserveMemoryRepair(PartyPeer p, long tick, bool comparable)
	{
		if (_memoryVerifiedFrom < 0 || !_memoryStable.TryGetValue(p, out long previous) || tick <= previous) return;
		if (!comparable || tick != previous + 1 || _repairR >= 0)
		{
			_memoryStable.Clear();
			return;
		}
		if (tick - _memoryVerifiedFrom < 119) { _memoryStable[p] = tick; return; }
		_memoryStable.Remove(p);
		if (_memoryStable.Count == 0)
			Log.Info($"Memory repair stable for 120 ticks from {_memoryVerifiedFrom}");
	}

	private void RequireMemoryTime()
	{
		if (Now - _repairStarted >= MemoryLimitMs) throw new TimeoutException("memory repair exceeded 5 s");
	}

	private void SendUnitCheck(Checksum.Snapshot snap)
	{
		if (snap.Globals == null || snap.Globals.Length < Checksum.HashedGlobals)
			throw new InvalidDataException("colony checksum unavailable");
		_units = new UnitEvidence(snap);
		_heldUnitHash = _units.Units;
		_heldGridHash = _units.Grid;
		RequireMemoryTime();
		using var stream = new MemoryStream();
		using var w = new BinaryWriter(stream);
		w.Write(snap.Hash);
		w.Write(_heldNextId);
		w.Write(snap.Count);
		w.Write(_heldUnitHash);
		w.Write(_heldGridHash);
		SendPartyRepair(RepUnits, stream.ToArray());
	}

	private bool VerifyUnits(Checksum.Snapshot snap, UnitEvidence units) =>
		snap.Hash == _heldHash && snap.Count == _heldCount && SimContext.NextId == _heldNextId &&
		units.Units == _heldUnitHash && units.Grid == _heldGridHash;

	private void CheckHeldHost(Checksum.Snapshot snap)
	{
		if (snap.Hash != _heldHash || (_memoryRound && !VerifyUnits(snap, new UnitEvidence(snap))))
			throw new InvalidDataException("the host's state changed during the hold");
		if (_memoryRound) RequireMemoryTime();
	}

	private void VerifyOrRequest(Checksum.Snapshot snap, RepairPhase after)
	{
		if (snap == null || snap.Globals == null || snap.Globals.Length < Checksum.HashedGlobals)
			throw new InvalidDataException("missing held checksum");
		if (snap.Count != _heldCount || SimContext.NextId != _heldNextId)
			throw new InvalidDataException("different unit count or next entity ID");
		var units = new UnitEvidence(snap);
		if (VerifyUnits(snap, units))
		{
			_clientPhase = RepairPhase.Verified;
			using var stream = new MemoryStream();
			using var w = new BinaryWriter(stream);
			w.Write(snap.Hash);
			w.Write(units.Units);
			w.Write(units.Grid);
			SendPartyRepair(RepVerified, stream.ToArray());
		}
		else if (after == RepairPhase.Waiting)
		{
			_clientPhase = RepairPhase.Correcting;
			SendPartyRepair(RepRows, units.Rows());
		}
		else if (after == RepairPhase.Correcting)
		{
			_clientPhase = RepairPhase.Retrying;
			SendPartyRepair(RepRetry);
		}
		else throw new InvalidDataException("still different after one memory snapshot");
	}

	private void SendUnitState(PartyPeer p, byte[] data)
	{
		if (RecentPartyRepairs(p.Slot).Count >= PartyCorrectionsPerWindow)
			throw new InvalidDataException(p.Label + " needs a third correction within 20 s");
		var changed = _units.Different(data, out bool sameGrid);
		_correctedPeers.Add(p);
		if (changed.Count > MaxPatchUnits || Now - _repairStarted >= LocalPatchMs)
		{
			SendMemorySnapshot(p);
			return;
		}
		int neighbours = Cfg.RepairNeighbours ? AddNeighbours(changed) : 0;
		if (changed.Count > MaxPatchUnits) { SendMemorySnapshot(p); return; }
		var state = StateSync.Capture(new HashSet<ulong>(changed));
		RequireMemoryTime();
		// Avoid shipping the map and the entire noise layer for one moved unit.
		// Both are still verified after applying the patch.
		var patch = sameGrid
			? PackCorrections(state, _levelNumbers ??= LevelBytes(includeActivity: false), Array.Empty<byte>())
			: PackCorrections(state, _repairLevel ??= LevelBytes(), _repairGrid ??= GridSync.Capture());
		RequireMemoryTime();
		if (patch.Length > MaxPatchBytes) { SendMemorySnapshot(p); return; }
		_repairPeers[p] = RepairPhase.Correcting;
		Log.Info($"Memory repair patch slot {p.Slot}: {changed.Count - neighbours} changed units, {neighbours} neighbours, {patch.Length} bytes");
		SendPartyRepair(RepPatch, patch, p);
	}

	private void SendMemorySnapshot(PartyPeer p)
	{
		RequireMemoryTime();
		if (_partySnapshot == null)
		{
			CheckHeldHost(Checksum.Take(-1));
			byte[] state = StateSync.Capture(null, () => Now - _repairStarted >= MemoryLimitMs);
			RequireMemoryTime();
			_repairLevel ??= LevelBytes();
			_repairGrid ??= GridSync.Capture();
			if ((long)state.Length + _repairLevel.Length + _repairGrid.Length + 12 > MaxSnapshotBytes)
				throw new InvalidDataException("memory snapshot exceeds 12 MiB");
			_partySnapshot = PackCorrections(state, _repairLevel, _repairGrid);
		}
		RequireMemoryTime();
		_repairPeers[p] = RepairPhase.Retrying;
		_snapshotsSent++;
		Log.Info($"Memory repair snapshot slot {p.Slot}: {_partySnapshot.Length} bytes");
		SendPartyRepair(RepFull, _partySnapshot, p);
	}

	// Called only inside a negotiated, round- and tick-matched hold. A suspended
	// replay has no role here. No client is allowed to release its own hold.
	private void OnMemoryHost(PartyPeer p, RepairPhase phase, byte op, byte[] data)
	{
		RequireMemoryTime();
		if (op == RepRows && phase == RepairPhase.Waiting) SendUnitState(p, data);
		else if (op == RepRetry && phase == RepairPhase.Correcting && data.Length == 0) SendMemorySnapshot(p);
		else if (op == RepVerified)
		{
			if (data.Length != 24 || BitConverter.ToUInt64(data, 0) != _heldHash ||
				BitConverter.ToUInt64(data, 8) != _heldUnitHash || BitConverter.ToUInt64(data, 16) != _heldGridHash)
				throw new InvalidDataException("invalid memory repair acknowledgement");
			_repairPeers[p] = RepairPhase.Verified;
		}
	}

	private void OnMemoryClient(byte op, byte[] data)
	{
		if (op == RepUnits && !_heldHash.HasValue)
		{
			if (data.Length != 36) throw new InvalidDataException("invalid memory repair header");
			_heldHash = BitConverter.ToUInt64(data, 0);
			_heldNextId = BitConverter.ToInt64(data, 8);
			_heldCount = BitConverter.ToInt32(data, 16);
			_heldUnitHash = BitConverter.ToUInt64(data, 20);
			_heldGridHash = BitConverter.ToUInt64(data, 28);
			return;
		}
		if (!AtHold() || !_heldHash.HasValue) return;
		bool full = op == RepFull;
		if (full ? _clientPhase != RepairPhase.Correcting && _clientPhase != RepairPhase.Retrying
			: op != RepPatch || _clientPhase != RepairPhase.Correcting) return;
		if (data.Length > (full ? MaxSnapshotBytes : MaxPatchBytes))
			throw new InvalidDataException("memory correction too large");
		if (!full && Cfg.TestMemoryRetry)
		{
			// Opt-in Windows bot test. Skip the first patch so it must exercise the real retry.
			Cfg.TestMemoryRetry = false;
			_clientPhase = RepairPhase.Retrying;
			SendPartyRepair(RepRetry);
			Log.Info("Memory repair test requested snapshot");
			return;
		}
		ApplyCorrections(data, out var summary, full);
		Log.Info($"Memory repair {(full ? "snapshot" : "patch")} applied: {summary}");
		VerifyOrRequest(Checksum.Get(_repairR - 1), full ? RepairPhase.Retrying : RepairPhase.Correcting);
	}
}
