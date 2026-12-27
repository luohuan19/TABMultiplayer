using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

internal sealed partial class NativeWorld
{
    // One decoder per connection, including a fresh history on checkpoint
    // entry. A transport resume on the same connection preserves that history.
    readonly ViewDelta.Reader reader = new ViewDelta.Reader();
    Checksum.Row[] displayed = Array.Empty<Checksum.Row>();
    Prefetch ahead;

    readonly struct Input
    {
        internal readonly long Tick;
        internal readonly byte[] Payload;
        internal readonly int Length;
        internal readonly bool Returning;

        internal Input(long tick, byte[] payload, int length, bool returning)
        {
            Tick = tick;
            Payload = payload;
            Length = length;
            Returning = returning;
        }
    }

    struct Decoded
    {
        internal Input Input;
        internal byte[] Plain;
        internal int Length, Offset, Rounds;
        internal long IA, NextId;
        internal double Time;
    }

    // No engine access here. The replay clock, vote and scene are committed
    // exclusively by Read on the game thread, after dispatch validation.
    Decoded Decode(Input input)
    {
        long tick = input.Tick;
        int length = input.Length;
        byte[] plain = Unpack(input.Payload, ref length);
        using var stream = new MemoryStream(plain, 0, length, false);
        using var r = new BinaryReader(stream);
        if (r.ReadInt32() != Version) throw new InvalidDataException("Unknown native packet version");
        double time = r.ReadDouble();
        long ia = r.ReadInt64(), nextId = r.ReadInt64();
        if (!(time >= 0 && time <= int.MaxValue) || ia != tick + 1 || nextId < 0)
            throw new InvalidDataException($"Invalid remote clock at {tick} time={time} ia={ia} id={nextId}");
        int rounds = input.Returning ? r.ReadInt32() : 0;
        if (rounds < 0 || rounds > 100000) throw new InvalidDataException("Invalid mayor history");
        int bytes = r.ReadInt32();
        if (bytes < 40 || bytes > ViewDelta.MaxBytes || bytes > stream.Length - stream.Position)
            throw new InvalidDataException("Invalid native row length");
        reader.ApplyMotion(plain, checked((int)stream.Position), bytes);
        if (reader.Tick != tick || reader.IsKeyframe != (tick == 0 || input.Returning))
            throw new InvalidDataException("Invalid native baseline");
        return new Decoded { Input = input, Plain = plain, Length = length,
            Offset = checked((int)stream.Position + bytes), Rounds = rounds,
            IA = ia, NextId = nextId, Time = time };
    }

    internal Action<long, byte[], int, bool> StartPrefetch()
    {
        if (source || last != -1 || ahead != null) throw new InvalidOperationException("Invalid decoder start");
        ahead = new Prefetch(this);
        return ahead.Enqueue;
    }

    internal bool DecodeReady(int wait, bool catchUp) => ahead == null || ahead.Ready(wait, catchUp);
    internal void EndDecodeBatch() => ahead?.EndBatch();
    internal void StopPrefetch() => ahead?.Stop();

    // At most one decoded frame. The socket queue accounts for all the bytes
    // until TryReceive. Only references to those same packets are queued here.
    // Each ApplyMotion writes the spare row array. Releasing the slot before
    // the display has switched arrays would let a second Apply overwrite it.
    sealed class Prefetch
    {
        readonly NativeWorld world;
        readonly Queue<Input> queue = new();
        bool held, stopped;
        Decoded slot;
        Exception failed;
        long background, inline, work;

        internal string Stats => $" prefetched={background} inline={inline} decodeMs={Millis(work):F1}";

        internal Prefetch(NativeWorld world)
        {
            this.world = world;
            new Thread(Run) { IsBackground = true, Name = "TABMP view decode" }.Start();
        }

        internal void Enqueue(long tick, byte[] payload, int length, bool returning)
        {
            lock (queue)
            {
                if (stopped || failed != null) return;
                if (queue.Count >= AuthorityWire.NativeWindow)
                    throw new InvalidDataException("Native decode queue full");
                queue.Enqueue(new Input(tick, payload, length, returning));
                Monitor.PulseAll(queue);
            }
        }

        bool Available => !held && slot.Plain == null && queue.Count > 0;

        void Run()
        {
            while (true)
            {
                Input input;
                lock (queue)
                {
                    while (!stopped && !Available) Monitor.Wait(queue);
                    if (stopped) return;
                    input = queue.Dequeue();
                }
                try
                {
                    long start = Stopwatch.GetTimestamp();
                    var frame = world.Decode(input);
                    long elapsed = Stopwatch.GetTimestamp() - start;
                    lock (queue)
                    {
                        if (stopped) return;
                        work += elapsed;
                        background++;
                        slot = frame;
                        Monitor.PulseAll(queue);
                    }
                }
                catch (Exception e)
                {
                    // Motion history may already have advanced. Never retry
                    // or acknowledge any data after a failed decode.
                    lock (queue)
                    {
                        failed = e;
                        Monitor.PulseAll(queue);
                    }
                    return;
                }
            }
        }

        internal bool Ready(int wait, bool catchUp)
        {
            lock (queue)
            {
                // Only a display-less test may wait. A desktop paints the
                // current pose when the worker has not finished in time.
                if (wait > 0 && !stopped && failed == null && slot.Plain == null && !held)
                    Monitor.Wait(queue, wait);
                if (failed != null) throw new InvalidDataException("Native decode failed", failed);
                return !stopped && (slot.Plain != null || (catchUp && held && queue.Count > 0));
            }
        }

        internal Decoded Get(Input input)
        {
            lock (queue)
            {
                bool direct = held && queue.Count > 0;
                var pending = direct ? queue.Peek() : slot.Input;
                if (stopped || (!direct && slot.Plain == null) || pending.Tick != input.Tick ||
                    pending.Length != input.Length || pending.Returning != input.Returning ||
                    !ReferenceEquals(pending.Payload, input.Payload))
                    throw new InvalidDataException("Unexpected prefetched native data");
                if (!direct) return slot;
                queue.Dequeue();
                inline++;
            }
            // Charge the cost to the same main-thread timer as a serial
            // Read. The worker stays parked until Release or EndBatch.
            return world.Decode(input);
        }

        internal void Release(bool more)
        {
            lock (queue)
            {
                slot = default;
                // Keep ownership across ACK and HUD work during a multi-step
                // draw. Otherwise the worker could take the next frame but
                // miss the next Ready check on every iteration, limiting a
                // slow display to just one authoritative update per draw.
                held = more;
                if (!held) Monitor.PulseAll(queue);
            }
        }

        internal void EndBatch()
        {
            lock (queue)
            {
                // The time budget may have expired before the next step.
                // Never discard a slot produced after a normal release.
                if (!held) return;
                held = false;
                Monitor.PulseAll(queue);
            }
        }

        internal void Stop()
        {
            lock (queue)
            {
                stopped = true;
                queue.Clear();
                slot = default;
                Monitor.PulseAll(queue);
            }
        }
    }
}
