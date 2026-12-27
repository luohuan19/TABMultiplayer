using System;

namespace TABMP.MP;

// Desktop only. Keep the normal interpolation clock independent of decode
// cost. In recovery, check the wall clock *between* complete packet/ACK pairs.
internal sealed class NativeCatchUp
{
    const double SliceMs = 4;
    const double CatchUpPeriod = 1000.0 / 40;
    double previousEnd = -1, older, recent, outside, extended;
    bool recovering, finishing;
    internal int BatchLimit => extended > 0 ? 64 : NativePacing.MaxBatch;
    internal bool Backlogged { get; private set; }

    internal bool Begin(int buffered, double now, bool smoothingBurst = false, bool draining = false)
    {
        // A one-off hitch, alt-tab or expensive checkpoint must not buy a
        // second long frame. Only raise throughput on sustained slow draws.
        // Median time *outside* packet processing. Charging the previous
        // batch here would increase the next budget just because it was big.
        double gap = previousEnd < 0 ? 0 : Math.Max(0, now - previousEnd);
        outside = Math.Max(Math.Min(older, recent), Math.Min(Math.Max(older, recent), gap));
        // At one draw a second a twelve-update cap guarantees permanent
        // backlog even for cheap packets. Only borrow time after two
        // consecutive slow renders. Never include decoding in either gap.
        double shorter = Math.Min(recent, gap);
        // Once the reader has the complete tail, no new commands can be
        // accepted. Let consistently slow displays drain it within the
        // existing server deadline. A single hitch never increases work.
        finishing = draining && buffered >= 60 && shorter >= 50;
        extended = finishing ? Math.Min(240, shorter) :
            buffered >= 24 && shorter >= 300 ? Math.Min(240, shorter * 0.5) : 0;
        if (outside >= 300 && gap < 300) outside = gap;
        // Distinguish client catch-up speed from the live simulation in
        // the compact meter. Small delivery bursts must not flicker the HUD.
        Backlogged = buffered >= (Backlogged ? NativePacing.Recovery : 30);
        older = recent;
        recent = gap;

        // Keep draining below six instead of repeatedly restarting the pose
        // clock at 5/6. A 10 FPS display needs >2 packets even in steady state.
        recovering = (buffered >= NativePacing.Recovery && (!smoothingBurst || outside > 17)) ||
                     (recovering && buffered > 1) ||
                     (buffered >= 3 && outside >= CatchUpPeriod);
        return recovering;
    }

    internal void End(double now) => previousEnd = now;

    internal bool AllowExtra(int done, double elapsed)
    {
        if (!recovering) return elapsed < 3;
        // Never add to an exceptional stall such as a large checkpoint.
        if (elapsed > Math.Max(100, done * (1000.0 / 30))) return false;
        // If another packet would exceed our slice, yield unless the actual
        // throughput (including the rest of the paint) would fall below 40/s.
        double projected = elapsed + elapsed / done;
        if (done >= NativePacing.MaxBatch && projected > extended) return false;
        return projected <= (finishing ? extended : SliceMs) || outside + elapsed > done * CatchUpPeriod;
    }
}

// Display time only. The socket queue holds the next confirmed states. Never
// copy their payload, release a receipt or dispatch an event from this clock.
internal sealed class NativePacing
{
    const double Fast = 1000.0 / 30, Slow = 100;
    internal const int MaxBatch = 12;
    internal const int Recovery = 6;
    // Average across several heavy/light physics cycles. Store timestamps
    // only. The renderer does not queue twelve packets before displaying.
    const int Window = 12;
    readonly double[] arrivals = new double[Window];
    int head, samples;
    long newest;
    double phase, frameAt, receivedAt, speed;
    float shown;
    bool running, planned, smoothingBurst, previousGap, warmDesktop;
    double burstStart = double.NegativeInfinity;
    double desktopAt = double.NegativeInfinity, quietSince = double.NegativeInfinity;
    double splitUntil = double.NegativeInfinity, spreadAt = double.NegativeInfinity;
    int spreadDepth;
    internal bool BlendingBurst { get; private set; }
    internal double PeriodMs { get; private set; } = Fast;

    void Reset()
    {
        running = planned = smoothingBurst = previousGap = false;
        shown = 0;
        phase = 1;
        speed = 1;
        head = samples = 0;
        PeriodMs = Fast;
    }

    // Sample the highest arrived sequence once per render, independently of
    // how many frames were decoded. Distribute a burst's measured interval
    // over its tick count so it does not skew the rate when leaving the window.
    void Observe(long through, int buffered, double now)
    {
        if (through <= newest) return;
        int count = (int)Math.Min(Window, through - newest);
        for (int i = 0; i < count; i++)
        {
            if (samples < Window) samples++;
            double at = receivedAt + (now - receivedAt) * (i + 1) / count;
            double span = at - arrivals[samples == Window ? head : 0];
            PeriodMs = Math.Max(Fast, Math.Min(Slow, span / samples));
            arrivals[head] = at;
            head = (head + 1) % Window;
        }
        newest = through;
        receivedAt = now;
        // Correct toward a small (6 ms) reserve only on receipt. Correcting
        // every draw makes even a perfect stream speed up and slow down on
        // every tick as the queue empties.
        double error = buffered - phase - 6 / PeriodMs;
        // Recover excess backlog faster beyond a quarter tick.
        if (error > 0.25) error += error - 0.25;
        // A single late update followed by two close arrivals should not
        // immediately reverse the correction. Blend at the arrival rate.
        double ceiling = smoothingBurst && buffered >= 4 ? 1.70 : 1.50;
        double target = Math.Max(0.70, Math.Min(ceiling, 1 + error * 0.20));
        speed += (target - speed) * 0.5;
    }

    // The pose clock expires at 350 ms. Track a warm foreground separately:
    // a second network gap may arrive before we have another twelve samples.
    // Only an emptied queue can earn another bounded recovery. A stalled
    // renderer, a checkpoint or an interrupted session loses that evidence.
    int BurstLimit(long applied, int buffered, double now, bool enabled)
    {
        double elapsed = now - desktopAt;
        desktopAt = now;
        if (!enabled || elapsed < 0 || elapsed > Fast || buffered > 96)
        {
            warmDesktop = false;
            quietSince = splitUntil = double.NegativeInfinity;
            BlendingBurst = false;
            return int.MaxValue;
        }
        if (running && samples == Window) warmDesktop = true;
        if (buffered == 0)
        {
            BlendingBurst = false;
            if (warmDesktop && double.IsNegativeInfinity(quietSince))
                quietSince = running && applied == newest ? receivedAt : now;
        }
        else
        {
            double delay = now - quietSince;
            quietSince = double.NegativeInfinity;
            // Keep up to three seconds of withheld 30 TPS traffic eligible,
            // including a small first read before the rest of the burst.
            if (delay > 300 && delay <= 3500) splitUntil = now + 75;
            if (BlendingBurst)
                BlendingBurst = buffered > 1;
            else if (now <= splitUntil && buffered >= Recovery && elapsed <= 20)
            {
                splitUntil = double.NegativeInfinity;
                spreadAt = now;
                spreadDepth = buffered;
                BlendingBurst = true;
                return 1;
            }
            // Stop restricting packet work after 200 ms. A slower decoder
            // may need longer to catch up. Keep blending the last confirmed
            // step in that case, with no further delay to receipts.
            if (BlendingBurst && now - spreadAt <= 200)
            {
                // Allow for ticks still arriving at normal speed. If a TCP
                // burst was split over two paints, use the larger depth.
                spreadDepth = Math.Max(spreadDepth, buffered);
                return Math.Max(1, (int)Math.Ceiling(elapsed * (1 / Fast + spreadDepth / 180.0)));
            }
        }
        return int.MaxValue;
    }

    // A fast desktop can absorb one short delivery gap without snapping
    // forward several ticks in one paint. Require a full observation window,
    // an empty queue before the burst and uninterrupted foreground draws.
    // Never borrow this time for a slow renderer, a checkpoint or a pause.
    internal int DesktopBudget(long applied, int buffered, double now, bool smooth,
                               NativeCatchUp service, bool playing, out bool paced, bool draining = false)
    {
        int limit = BurstLimit(applied, buffered, now, playing && smooth && !draining);
        bool ready = playing && smooth && running && samples == Window && buffered <= 9 &&
                     now >= frameAt && now - frameAt <= 20;
        bool gap = ready && buffered > 0 && applied == newest && shown == 1 &&
                   now - receivedAt >= 120 && now - receivedAt <= 300;
        if (smoothingBurst)
            smoothingBurst = ready && buffered > 1 && now - burstStart <= 300;
        else if (ready && buffered >= Recovery && (gap || previousGap) && now - burstStart >= 1000)
        {
            // Bound both the extra time and how often it can be used. Keep
            // the cooldown across Reset, even when hard recovery intervenes.
            burstStart = now;
            smoothingBurst = true;
        }
        // The socket reader may split a burst across adjacent draws. Only
        // remember the gap for one draw. Never wait for another packet.
        previousGap = gap;
        if (service.Begin(buffered, now, smoothingBurst, draining))
        {
            paced = false;
            return Math.Min(buffered, Math.Min(limit, service.BatchLimit));
        }
        paced = smooth;
        return Budget(applied, buffered, now, smooth);
    }

    // Advance on one monotonic render timestamp. Carry the fractional step
    // across a pose boundary, including when the next state arrived early.
    // A healthy display normally takes zero or one packet, even after a pair.
    internal int Budget(long applied, int buffered, double now, bool smooth)
    {
        if (!smooth || buffered >= Recovery && !smoothingBurst)
        {
            Reset();
            return buffered >= 30 ? MaxBatch : buffered >= Recovery ? 6 : 2;
        }
        if (!running) return Math.Min(1, buffered);
        double elapsed = now - frameAt;
        if (elapsed < 0 || elapsed > 200 || now - receivedAt > 350)
        {
            // Lobby, reconnect or a blocked display. No time debt.
            Reset();
            return Math.Min(1, buffered);
        }
        // If the next packet is already late, ease the final third of
        // the confirmed motion. Still reach the exact endpoint in finite time.
        bool late = buffered == 0 && phase > 0.65 && now - receivedAt > PeriodMs;
        phase = Math.Min(1 + buffered, phase + elapsed * speed * (late ? 0.45 : 1) / PeriodMs);
        frameAt = now;
        planned = true;
        Observe(applied + buffered, buffered, now);
        return Math.Min(buffered, Math.Min(2, (int)phase));
    }

    internal void Applied(long tick, double now, bool smooth)
    {
        if (!smooth || tick == 0)
        {
            Reset();
            return;
        }
        if (!planned)
        {
            Reset();
            running = true;
            phase = 0;
            newest = tick;
            frameAt = receivedAt = arrivals[0] = now;
            head = 1;
        }
        else phase = Math.Max(0, phase - 1);
        shown = 0;
    }

    internal float Sample(double now, bool snap, bool vSync = false)
    {
        if (snap) Reset();
        if (!running) return 1;
        // Direct scene readers and the first pose have no scheduled sample.
        if (!planned)
        {
            phase += Math.Max(0, now - frameAt) / PeriodMs;
            frameAt = now;
        }
        // The limiter runs before Budget. With immediate presentation a
        // packet's decode cost delays this draw, but not the next idle draw.
        // Sample at the end of that work without changing the scheduler's
        // timestamp or phase. VSync uses the existing frame-start cadence.
        double spent = planned && !vSync ? Math.Max(0, now - frameAt) * speed / PeriodMs : 0;
        planned = false;
        phase = Math.Min(1, phase);
        // Late easing or a live VSync change must not rewind a pose. Only
        // Applied may start the next segment. Never cross its confirmed end.
        shown = Math.Max(shown, (float)Math.Min(1, phase + spent));
        return shown;
    }
}
