using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using DXVision;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

public sealed partial class Session
{
    // Generate a new reference with the original algorithm. No state is
    // loaded at the old boundary. Do not settle physics there or repeat HUD
    // requests in the new interval. A fresh process must prove the result.
    internal void RunAuthorityExtension(DXGame game, long limit)
    {
        int prefix = _refHashes.Count;
        bool sample = ReplayClock.Sampling;
        if (!ReplayClock.Extending || !AuthorityBenchmark.Baseline || AuthorityBenchmark.Paced ||
            !Replaying || Coop || Lock.NextTick != 0 || _lastTick != limit - 1 || EndGame.Active ||
            (sample ? limit < 240 || Cfg.BotSeed != 451 || prefix != 0 || _refCmds.Count != 0
                    : prefix < 1 || prefix >= limit || _refCmds.Count == 0) ||
            _refCmds.Any(kv => kv.Key <= 0 || kv.Key >= prefix || kv.Value.Skip(1).Any(l => l.Count > 0)))
            throw new InvalidDataException("Expected a fresh start or a shorter authority journal");

        var empty = new List<NetCommand>();
        NetCommand pending = null;
        uint sequence = 0;
        var clock = Stopwatch.StartNew();
        using (var journal = new BinaryWriter(File.Create(Path.Combine(_runDir, "commands.bin"))))
        {
            for (long tick = 0; tick < limit; tick++)
            {
                var orders = _refCmds.TryGetValue(tick, out var phases) ? phases[0] : empty;
                if (pending != null)
                {
                    orders = new List<NetCommand> { pending };
                    pending = null;
                }
                ulong hash = AuthorityStep(game, tick, orders);
                AuthorityWire.Complete(tick, hash, orders);
                if (tick < prefix && (!_refHashes.TryGetValue(tick, out var expected) ||
                    expected.Hash != hash || !expected.Buckets.SequenceEqual(Buckets(Checksum.Get(tick)))))
                    throw new InvalidDataException($"Authority extension mismatch at tick {tick}");
                if (orders.Count != 0)
                {
                    journal.Write(tick);
                    journal.Write((byte)0);
                    NetCommand.WriteList(journal, orders);
                }
                // Observe only the completed state. A successful bot request
                // belongs to the next tick, with one seat and no retransmits.
                if (sample && tick % 90 == 10 && tick < limit - 60)
                {
                    ProbeSubmit = (kind, data) =>
                    {
                        if (pending != null) throw new InvalidDataException("Multiple sample orders in one tick");
                        sequence++;
                        pending = new NetCommand { Player = 1, Seq = sequence, IssueTime = sequence,
                                                   Kind = (ushort)kind, Data = data };
                    };
                    try { Bot.ProbeOrder(this, (int)(tick / 90 % 3)); }
                    finally { ProbeSubmit = null; }
                }
            }
        }
        if (sample && (sequence == 0 || pending != null))
            throw new InvalidDataException("Expected at least one completed sample order");
        ReportElapsed(clock, limit);
        NullPlatform.Report();
        ProbeRecording.Replayed(this);
        _w.Flush();
        // FinishReplay would claim the unreferenced suffix already matched.
        End("authority extension generated");
        Log.Info(sample ? $"SAMPLE GENERATED seed=451 orders={sequence} ticks={limit} workers={AuthorityBenchmark.Workers}"
                        : $"EXTEND GENERATED prefix={prefix} ticks={limit} workers={AuthorityBenchmark.Workers}");
        Log.Info($"AUTH COMPLETE ticks={limit} slot=0");
        Diag.Shutdown("authority extension generated");
        Environment.Exit(0);
    }
}
