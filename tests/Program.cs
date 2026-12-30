// Deterministic checks of NqRollingVwap's pure calculation (Window, MomentsBuilder, durations,
// chart parsing). No ATAS runtime is started; only the indicator's types are loaded.
using System;
using System.Collections.Generic;
using System.Linq;
using W = NqRollingVwap;

static class Program
{
    static int _ok, _fail;

    static void Check(bool cond, string msg)
    {
        if (cond) { _ok++; Console.WriteLine("PASS " + msg); }
        else { _fail++; Console.WriteLine("FAIL " + msg); }
    }

    static bool Near(decimal a, decimal b, decimal tol = 1e-9m) => Math.Abs(a - b) <= tol;

    static readonly DateTime T0 = new(2026, 12, 1, 9, 0, 0);

    // One candle: start time, last trade time, footprint rows, candle volume.
    sealed class Bar
    {
        public DateTime Start, Last;
        public (decimal p, decimal v)[] Rows;
        public decimal CandleVolume;
    }

    static W.Moments M(W.Window w, Bar b)
    {
        var mb = new W.MomentsBuilder(w);
        foreach (var (p, v) in b.Rows) mb.Add(p, v);
        return mb.Finish(b.CandleVolume);
    }

    static Bar B(DateTime start, TimeSpan len, params (decimal p, decimal v)[] rows)
        => new() { Start = start, Last = start + len - TimeSpan.FromSeconds(1), Rows = rows, CandleVolume = rows.Where(r => r.v > 0).Sum(r => r.v) };

    // Feeds bars as the indicator does (history: each bar once) and evaluates the last one.
    static W.Result Run(TimeSpan duration, IList<Bar> bars, DateTime? asOf = null, W.Window w = null)
    {
        w ??= new W.Window(duration);
        foreach (var b in bars) w.Add(b.Start, M(w, b));
        return w.Evaluate(asOf ?? bars[^1].Last);
    }

    // Reference: direct formulas without origin or sliding state.
    static (decimal v, decimal vwap, decimal sd) Brute(IEnumerable<Bar> bars, DateTime cutoff)
    {
        decimal v = 0, pv = 0;
        var inc = bars.Where(b => b.Start >= cutoff).ToList();
        foreach (var b in inc) foreach (var (p, x) in b.Rows) if (x > 0) { v += x; pv += p * x; }
        if (v == 0) return (0, 0, 0);
        decimal mean = pv / v, ss = 0;
        foreach (var b in inc) foreach (var (p, x) in b.Rows) if (x > 0) ss += x * (p - mean) * (p - mean);
        return (v, mean, (decimal)Math.Sqrt((double)(ss / v)));
    }

    static void Main()
    {
        var min = TimeSpan.FromMinutes(1);
        var hour = TimeSpan.FromHours(1);

        // ---- Formula -------------------------------------------------------------------------
        var r = Run(hour, new[] { B(T0, min, (100m, 1m), (102m, 1m)) });
        Check(r.State == W.WindowState.Ok && r.Vwap == 101m && Near(r.Sd, 1m), "100x1 + 102x1 -> VWAP 101, SD 1");
        Check(r.Vwap - r.Sd == 100m && r.Vwap + r.Sd == 102m && Near(r.Vwap - 2 * r.Sd, 99m) && Near(r.Vwap + 2 * r.Sd, 103m), "bands 100/102 and 99/103");
        r = Run(hour, new[] { B(T0, min, (100m, 3m), (104m, 1m)) });
        Check(r.Vwap == 101m && Near(r.Sd, (decimal)Math.Sqrt(3)), "weights 3:1 at 100/104 -> VWAP 101, population SD sqrt(3)");
        r = Run(hour, new[] { B(T0, min, (100m, 1m), (104m, 3m)) });
        Check(r.Vwap == 103m && Near(r.Sd, (decimal)Math.Sqrt(3)), "weights 1:3 move the center (103) and keep variance consistent");
        r = Run(hour, new[] { B(T0, min, (21000.25m, 5m)), B(T0 + min, min, (21000.25m, 7m)) });
        Check(r.Vwap == 21000.25m && r.Sd == 0m && r.State == W.WindowState.Ok, "single price -> SD exactly 0 (no negative residue)");
        r = Run(hour, new[] { B(T0, min, (100m, 0m), (101m, -5m), (102m, 2m)) });
        Check(r.Volume == 2m && r.Vwap == 102m, "only raw positive volume rows count");

        // ---- Cutoff --------------------------------------------------------------------------
        var bars = Enumerable.Range(0, 61).Select(i => B(T0 + TimeSpan.FromMinutes(i), min, (100m + i, 1m))).ToList(); // 09:00..10:00
        var asOf = new DateTime(2026, 12, 1, 10, 0, 30);
        r = Run(hour, bars, asOf);
        var bf = Brute(bars, asOf - hour);
        Check(r.Bars == 60 && r.Volume == 60m, "10:00:30, 60 min, 1-min chart: 09:00 straddling candle excluded, 09:01..10:00 included (60)");
        Check(r.Vwap == bf.vwap, "cutoff result equals brute force over candles with Time >= cutoff");
        r = Run(hour, bars, new DateTime(2026, 12, 1, 10, 0, 0));
        Check(r.Bars == 61, "candle starting exactly at the cutoff (09:00 at 10:00:00) is included");
        r = Run(hour, bars, new DateTime(2026, 12, 1, 10, 0, 0, 1));
        Check(r.Bars == 60, "1 ms later the 09:00 candle is excluded whole (never prorated)");
        var w15 = new W.Window(TimeSpan.FromSeconds(15));
        r = Run(TimeSpan.FromSeconds(15), new[] { B(T0, min, (100m, 1m)) }, T0 + TimeSpan.FromSeconds(59), w15);
        Check(r.State == W.WindowState.Empty && r.Bars == 0, "window shorter than the forming candle's age: nothing in window (no plausible line)");

        // ---- Forming bar refresh and rollover ------------------------------------------------
        var w = new W.Window(hour);
        w.Add(T0, M(w, B(T0, min, (100m, 1m))));
        for (int k = 1; k <= 50; k++) w.ReplaceLast(M(w, B(T0, min, (100m, k), (102m, k))));
        r = w.Evaluate(T0 + TimeSpan.FromSeconds(59));
        Check(r.Volume == 100m && r.Vwap == 101m && w.Commits == 0, "50 forming snapshots replace, never accumulate (cumulative 50+50)");
        w.Add(T0 + min, M(w, B(T0 + min, min, (104m, 2m))));
        r = w.Evaluate(T0 + min + TimeSpan.FromSeconds(5));
        Check(w.Commits == 1 && r.Volume == 102m, "rollover commits the final snapshot exactly once");

        // ---- Eviction exactly once -----------------------------------------------------------
        w = new W.Window(TimeSpan.FromMinutes(10));
        var many = Enumerable.Range(0, 200).Select(i => B(T0 + TimeSpan.FromMinutes(i), min, (100m + i % 7, 1m + i % 3))).ToList();
        foreach (var b in many) { w.Add(b.Start, M(w, b)); r = w.Evaluate(b.Last); }
        Check(w.Commits == 199 && w.Left == w.Evictions && r.Bars == 10, "each expired bar subtracted exactly once (evictions == left index)");
        bf = Brute(many, many[^1].Last - TimeSpan.FromMinutes(10));
        Check(Near(r.Vwap, bf.vwap) && Near(r.Sd, bf.sd, 1e-9m), "sliding totals after 190 evictions equal brute force");

        // ---- Randomized: sliding window vs brute force at every bar, with forming refreshes ---
        var rnd = new Random(12345);
        bool allOk = true; int checks = 0;
        foreach (var dur in new[] { TimeSpan.FromMinutes(15), hour, TimeSpan.FromHours(4) })
        {
            w = new W.Window(dur);
            var hist = new List<Bar>();
            DateTime t = T0;
            for (int i = 0; i < 400; i++)
            {
                var len = TimeSpan.FromSeconds(15);
                t += len * (rnd.Next(20) == 0 ? rnd.Next(2, 40) : 1);           // occasional gaps
                decimal basePx = 21000m + rnd.Next(-200, 200) * 0.25m;
                var full = Enumerable.Range(0, rnd.Next(1, 6)).Select(_ => (basePx + rnd.Next(-8, 8) * 0.25m, (decimal)rnd.Next(1, 50))).ToArray();
                // forming refreshes with growing prefixes of the final footprint
                for (int k = 1; k <= full.Length; k++)
                {
                    var snap = new Bar { Start = t, Last = t + TimeSpan.FromSeconds(k), Rows = full.Take(k).ToArray(), CandleVolume = full.Take(k).Sum(x => x.Item2) };
                    if (k == 1) w.Add(t, M(w, snap)); else w.ReplaceLast(M(w, snap));
                    var cur = hist.Concat(new[] { snap }).ToList();
                    var res = w.Evaluate(snap.Last);
                    var bb = Brute(cur, snap.Last - dur);
                    checks++;
                    if (!(Near(res.Volume, bb.v) && Near(res.Vwap, bb.vwap, 1e-9m) && Near(res.Sd, bb.sd, 1e-7m))) allOk = false;
                }
                hist.Add(new Bar { Start = t, Last = t + TimeSpan.FromSeconds(full.Length), Rows = full, CandleVolume = full.Sum(x => x.Item2) });
            }
        }
        Check(allOk, $"randomized 15s chart, 15m/1h/4h windows, gaps and forming refreshes: {checks} evaluations equal brute force");

        // ---- Boundaries: no restart at hour/day/week -----------------------------------------
        var fri = new DateTime(2026, 12, 4, 21, 0, 0); // Friday 21:00
        var cross = Enumerable.Range(0, 300).Select(i => B(fri + TimeSpan.FromMinutes(i), min, (100m + i % 5, 1m))).ToList(); // across midnight
        r = Run(TimeSpan.FromHours(24), cross);
        Check(r.Bars == 300, "24 h window continues across midnight and the hour (no reset)");
        var sunday = new DateTime(2026, 12, 6, 23, 0, 0);
        var gap = cross.Concat(new[] { B(sunday, min, (200m, 1m)) }).ToList();
        r = Run(TimeSpan.FromHours(24), gap);
        Check(r.Bars == 1 && r.Vwap == 200m, "closed-market gap: Friday bars older than 24 elapsed hours are evicted on Sunday");
        r = Run(TimeSpan.FromDays(7), gap);
        Check(r.Bars == 301, "7-day window spans the weekend gap");

        // ---- Zero volume, missing footprint, partial coverage --------------------------------
        r = Run(hour, new[] { new Bar { Start = T0, Last = T0, Rows = Array.Empty<(decimal, decimal)>(), CandleVolume = 0m } });
        Check(r.State == W.WindowState.Empty, "zero retained volume -> Empty (values cleared, no stale average)");
        var miss = new List<Bar> { B(T0, min, (100m, 1m)), new() { Start = T0 + min, Last = T0 + min, Rows = Array.Empty<(decimal, decimal)>(), CandleVolume = 25m }, B(T0 + 2 * min, min, (102m, 1m)) };
        r = Run(hour, miss);
        Check(r.NoFootprintBars == 1 && r.Vwap == 101m, "candle with volume but no footprint is flagged, never synthesized");
        w = new W.Window(TimeSpan.FromMinutes(2));
        foreach (var b in miss) w.Add(b.Start, M(w, b));
        w.Add(T0 + 5 * min, M(w, B(T0 + 5 * min, min, (103m, 1m))));
        r = w.Evaluate(T0 + 5 * min + TimeSpan.FromSeconds(10));
        Check(r.NoFootprintBars == 0, "missing-footprint flag leaves the window when its candle expires");
        r = Run(hour, new[] { new Bar { Start = T0, Last = T0, Rows = new[] { (100m, 4m) }, CandleVolume = 5m } });
        Check(r.MismatchBars == 1, "footprint total != candle volume is reported");
        r = Run(TimeSpan.FromHours(24), bars);
        Check(r.Partial && r.Coverage == bars[^1].Last - T0, "history shorter than window -> Partial with loaded coverage span");
        r = Run(hour, bars, asOf);
        Check(!r.Partial, "history reaching before the cutoff -> full window");

        // ---- Out of order --------------------------------------------------------------------
        w = new W.Window(TimeSpan.FromMinutes(5));
        foreach (var b in bars) w.Add(b.Start, M(w, b));
        w.Evaluate(bars[^1].Last);
        r = w.Evaluate(bars[^1].Last - TimeSpan.FromMinutes(30));
        Check(r.State == W.WindowState.OutOfOrder, "as-of moving back past evicted candles -> OutOfOrder (indicator rebuilds)");

        // ---- Durations and chart types -------------------------------------------------------
        Check(W.DurationOf(W.WindowPreset.Hour1, 0, W.DurationUnit.Hours) == hour && W.DurationOf(W.WindowPreset.Hours4, 0, 0) == TimeSpan.FromHours(4)
              && W.DurationOf(W.WindowPreset.Hours24, 0, 0) == TimeSpan.FromHours(24) && W.DurationOf(W.WindowPreset.Days7, 0, 0) == TimeSpan.FromDays(7), "presets 1h/4h/24h/7d");
        Check(W.DurationOf(W.WindowPreset.Custom, 90m, W.DurationUnit.Minutes) == TimeSpan.FromMinutes(90) && W.DurationOf(W.WindowPreset.Custom, 1.5m, W.DurationUnit.Days) == TimeSpan.FromHours(36), "custom 90 min, 1.5 days");
        Check(W.DurationOf(W.WindowPreset.Custom, 0m, W.DurationUnit.Hours) == null && W.DurationOf(W.WindowPreset.Custom, -1m, W.DurationUnit.Hours) == null, "nonpositive custom duration rejected");
        Check(W.DurationOf(W.WindowPreset.Custom, 367m, W.DurationUnit.Days) == null && W.DurationOf(W.WindowPreset.Custom, 527040m, W.DurationUnit.Minutes) == TimeSpan.FromDays(366), "over 366 days rejected; 366 days accepted");
        Check(W.BarDurationOf("Seconds", "15") == TimeSpan.FromSeconds(15) && W.BarDurationOf("TimeFrame", "M1") == min, "15-second and 1-minute charts recognized");
        Check(W.BarDurationOf("TimeFrame", "H4") == TimeSpan.FromHours(4) && W.BarDurationOf("TimeFrame", "Hourly") == hour && W.BarDurationOf("TimeFrame", "M30") == TimeSpan.FromMinutes(30), "M30/Hourly/H4 recognized");
        Check(W.BarDurationOf("TimeFrame", "Daily") == null && W.BarDurationOf("TimeFrame", "Weekly") == null && W.BarDurationOf("TimeFrame", "Monthly") == null, "session-length Daily/Weekly/Monthly unsupported");
        Check(W.BarDurationOf("Tick", "500") == null && W.BarDurationOf("Range", "10") == null && W.BarDurationOf(null, "M1") == null, "non-time charts unsupported");

        // ---- Performance: 7 calendar days of 15-second candles (40,320), one pass ------------
        var sw = System.Diagnostics.Stopwatch.StartNew();
        w = new W.Window(TimeSpan.FromDays(7));
        int nBars = 7 * 24 * 60 * 4 + 1; // +1: the last as-of (start + 14 s) must reach 7 days past bar 0
        var rows = new (decimal, decimal)[12];
        for (int i = 0; i < nBars; i++)
        {
            var st = T0 + TimeSpan.FromSeconds(15 * i);
            var mb = new W.MomentsBuilder(w);
            for (int k = 0; k < rows.Length; k++) mb.Add(21000m + (i % 400 + k) * 0.25m, 1m + k);
            w.Add(st, mb.Finish(78m));
            r = w.Evaluate(st + TimeSpan.FromSeconds(14));
        }
        sw.Stop();
        Check(r.State == W.WindowState.Ok && !r.Partial && sw.Elapsed < TimeSpan.FromSeconds(5), $"7 days of 15 s candles x 12 rows: one pass in {sw.ElapsedMilliseconds} ms");

        Console.WriteLine($"\n{_ok} passed, {_fail} failed");
        Environment.Exit(_fail == 0 ? 0 : 1);
    }
}
