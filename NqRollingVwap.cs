using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Drawing;
using System.Runtime.Serialization;
using ATAS.Indicators;
using OFT.Rendering.Context;
using OFT.Rendering.Tools;

// NQ Rolling VWAP v0.1
// Volume-weighted traded price over a rolling elapsed-time window (default 24 h), with optional
// symmetric 1 SD / 2 SD bands of volume-weighted price dispersion.
//
// Data: native per-candle footprint volume at price. Price weighting is exact for every included
// candle, but the left cutoff is candle-granular: a candle is included only if it STARTS at or
// after asOf - duration, and the oldest straddling candle is excluded whole (never prorated).
// The window can therefore miss up to about one chart candle of in-window volume at its left
// edge. This version is not exact to the second.
//
// As-of time: each bar is evaluated at its own LastTime (the time of its last trade). The forming
// bar is evaluated at its latest LastTime, so the window advances on executions: during a pause
// in trading the line stays at the value as of the last execution.
[DisplayName("NQ Rolling VWAP v0.1")]
[Category("ATASScript")]
[DataContract]
public class NqRollingVwap : Indicator
{
    // ======================================================================================
    // Pure calculation (no ATAS types). Tested off-platform by tests/RollingVwapTests.
    // ======================================================================================

    // Raw moments of one candle's footprint about a fixed numerical origin:
    // V = sum(v), A = sum(v * (p - origin)), B = sum(v * (p - origin)^2).
    public struct Moments
    {
        public decimal V, A, B;
        public bool NoFootprint;   // candle has volume but no usable volume-at-price rows
        public bool Mismatch;      // footprint total differs from the candle's own volume
    }

    // Accumulates one candle's footprint rows. The origin is fixed by the window on the first
    // positive row of the whole calculation and never changes until a rebuild.
    public struct MomentsBuilder
    {
        private readonly Window _w;
        private decimal _v, _a, _b;

        public MomentsBuilder(Window w) { _w = w; _v = _a = _b = 0m; }

        public void Add(decimal price, decimal volume)
        {
            if (volume <= 0m) return; // only raw positive total volume counts
            _w.Origin ??= price;
            decimal d = price - _w.Origin.Value;
            _v += volume;
            _a += volume * d;
            _b += volume * d * d;
        }

        public Moments Finish(decimal candleVolume) => new()
        {
            V = _v, A = _a, B = _b,
            NoFootprint = candleVolume > 0m && _v == 0m,
            Mismatch = _v > 0m && _v != candleVolume
        };
    }

    public enum WindowState { Ok, Empty, NumericalIssue, OutOfOrder }

    public sealed class Result
    {
        public WindowState State;
        public decimal Volume, Vwap, Sd;
        public bool Partial;               // loaded history does not reach the cutoff
        public TimeSpan Coverage;          // asOf - first loaded candle start (when Partial)
        public int Bars, NoFootprintBars, MismatchBars;
        public DateTime Cutoff;
    }

    // Sliding window over candles in chronological order. Committed (completed) candles are
    // summed once into running totals and subtracted exactly once when they expire; the last
    // (forming) candle's moments are replaced on every refresh and only added at rollover.
    public sealed class Window
    {
        private readonly List<DateTime> _start = new();
        private readonly List<Moments> _m = new();
        private int _left;                                  // first committed bar still in the window
        private decimal _sV, _sA, _sB;                      // committed bars [_left, Count - 2]
        private int _sNoFp, _sMismatch;
        private readonly TimeSpan _duration;

        public decimal? Origin;
        public int Count => _start.Count;
        public int Left => _left;
        public long Evictions { get; private set; }         // diagnostic: bars subtracted
        public long Commits { get; private set; }           // diagnostic: bars added to totals

        public Window(TimeSpan duration) { _duration = duration; }

        // Appends a new last candle. The previous last candle is committed with its current
        // (final) moments, once.
        public void Add(DateTime start, Moments m)
        {
            int n = Count;
            if (n > 0 && _left <= n - 1) Commit(n - 1, +1);
            _start.Add(start);
            _m.Add(m);
        }

        // Replaces the forming candle's moments (a refresh of the same bar never accumulates).
        public void ReplaceLast(Moments m)
        {
            if (Count == 0) throw new InvalidOperationException("no forming candle");
            _m[Count - 1] = m;
        }

        public Moments Last => _m[Count - 1];

        private void Commit(int i, int sign)
        {
            var m = _m[i];
            if (sign > 0) { _sV += m.V; _sA += m.A; _sB += m.B; Commits++; }
            else { _sV -= m.V; _sA -= m.A; _sB -= m.B; Evictions++; }
            _sNoFp += sign * (m.NoFootprint ? 1 : 0);
            _sMismatch += sign * (m.Mismatch ? 1 : 0);
        }

        // Window as of `asOf`: candles with start >= asOf - duration through the forming candle.
        // asOf must not move backwards past an already evicted candle (OutOfOrder: rebuild).
        public Result Evaluate(DateTime asOf)
        {
            var r = new Result();
            int n = Count;
            if (n == 0) { r.State = WindowState.Empty; return r; }
            DateTime cutoff = asOf - _duration;
            r.Cutoff = cutoff;
            if (_left > 0 && _start[_left - 1] >= cutoff) { r.State = WindowState.OutOfOrder; return r; }

            // Evict committed candles that start before the cutoff (straddling ones included).
            while (_left < n - 1 && _start[_left] < cutoff)
            {
                Commit(_left, -1);
                _left++;
            }

            decimal v = _sV, a = _sA, b = _sB;
            int bars = (n - 1) - _left, noFp = _sNoFp, mism = _sMismatch;
            if (_start[n - 1] >= cutoff)
            {
                var f = _m[n - 1];
                v += f.V; a += f.A; b += f.B; bars++;
                if (f.NoFootprint) noFp++;
                if (f.Mismatch) mism++;
            }
            else if (_left == n - 1)
            {
                // Even the forming candle starts before the cutoff: nothing is in the window.
                v = a = b = 0m; bars = 0; noFp = mism = 0;
            }

            r.Bars = bars; r.NoFootprintBars = noFp; r.MismatchBars = mism;
            r.Partial = _left == 0 && _start[0] > cutoff;
            if (r.Partial) r.Coverage = asOf - _start[0];
            r.Volume = v;
            if (v <= 0m || Origin == null) { r.State = WindowState.Empty; return r; }

            decimal mean = a / v;                      // relative to origin
            decimal variance = b / v - mean * mean;    // population variance
            if (variance < 0m)
            {
                // Tiny negative residue from rounding is clamped; anything material is reported.
                decimal tol = 1e-18m * Math.Max(1m, b / v);
                if (-variance > tol) { r.State = WindowState.NumericalIssue; return r; }
                variance = 0m;
            }
            r.Vwap = Origin.Value + mean;
            r.Sd = (decimal)Math.Sqrt((double)variance);
            r.State = WindowState.Ok;
            return r;
        }
    }

    // ---- Durations ------------------------------------------------------------------------

    public enum WindowPreset
    {
        [Display(Name = "1 hour")] Hour1,
        [Display(Name = "4 hours")] Hours4,
        [Display(Name = "24 hours")] Hours24,
        [Display(Name = "7 days")] Days7,
        [Display(Name = "Custom")] Custom
    }

    public enum DurationUnit { Minutes, Hours, Days }

    public const decimal MaxDurationDays = 366m;

    // Elapsed duration of a preset or custom value; null for nonpositive or too-large values.
    public static TimeSpan? DurationOf(WindowPreset preset, decimal customValue, DurationUnit unit)
    {
        switch (preset)
        {
            case WindowPreset.Hour1: return TimeSpan.FromHours(1);
            case WindowPreset.Hours4: return TimeSpan.FromHours(4);
            case WindowPreset.Hours24: return TimeSpan.FromHours(24);
            case WindowPreset.Days7: return TimeSpan.FromDays(7);
        }
        if (customValue <= 0m) return null;
        decimal days = unit switch
        {
            DurationUnit.Minutes => customValue / 1440m,
            DurationUnit.Hours => customValue / 24m,
            _ => customValue
        };
        if (days > MaxDurationDays) return null;
        long ticks = (long)Math.Round(days * TimeSpan.TicksPerDay);
        return ticks > 0 ? TimeSpan.FromTicks(ticks) : null;
    }

    // Bar duration of a time-based chart from ATAS's ChartType / TimeFrame strings, using the
    // conventions of ATAS's own indicators ("Seconds" + "15"; "TimeFrame" + "M1", "H4",
    // "Hourly"). Session-length bars (Daily/Weekly/Monthly) and non-time charts return null.
    public static TimeSpan? BarDurationOf(string chartType, string timeFrame)
    {
        if (string.IsNullOrWhiteSpace(chartType) || string.IsNullOrWhiteSpace(timeFrame)) return null;
        timeFrame = timeFrame.Trim();
        if (chartType == "Seconds")
        {
            string digits = TrailingDigits(timeFrame);
            return int.TryParse(digits, out int s) && s > 0 ? TimeSpan.FromSeconds(s) : null;
        }
        if (chartType != "TimeFrame") return null;
        if (timeFrame == "Hourly") return TimeSpan.FromHours(1);
        if (timeFrame.Length > 1 && (timeFrame[0] == 'M' || timeFrame[0] == 'H') && int.TryParse(timeFrame.Substring(1), out int k) && k > 0)
            return timeFrame[0] == 'M' ? TimeSpan.FromMinutes(k) : TimeSpan.FromHours(k);
        return null;
    }

    private static string TrailingDigits(string s)
    {
        int i = s.Length;
        while (i > 0 && char.IsDigit(s[i - 1])) i--;
        return s.Substring(i);
    }

    public static string FormatSpan(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        if (t.TotalDays >= 1) return $"{(int)t.TotalDays}d {t.Hours}h";
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours}h {t.Minutes}m";
        if (t.TotalMinutes >= 1) return $"{(int)t.TotalMinutes}m";
        return $"{(int)t.TotalSeconds}s";
    }

    // ======================================================================================
    // Settings
    // ======================================================================================

    private WindowPreset _preset = WindowPreset.Hours24;
    private decimal _customValue = 24m;
    private DurationUnit _customUnit = DurationUnit.Hours;
    private bool _requireFull;
    private bool _showVwap = true, _show1 = true, _show2;
    private bool _showStatus = true;

    [DataMember]
    [Display(Name = "Window", GroupName = "Rolling window", Order = 10,
        Description = "Elapsed-time window ending at each candle's last trade. 24 hours = the last 24 elapsed hours, 7 days = the last 7 calendar days; " +
                      "no reset at midnight, session open or Monday. Uses footprint volume at price; the left cutoff is candle-granular " +
                      "(the oldest candle that straddles the cutoff is excluded), so it is not exact to the second.")]
    public WindowPreset Preset { get => _preset; set { _preset = value; RecalculateValues(); } }

    // Nonpositive or overflowing input is rejected (the previous value is kept). The combined
    // value/unit limit (366 days) is checked at calculation time, because saved settings may be
    // applied in either order.
    public const decimal MaxCustomValue = 527040m; // 366 days in minutes

    [DataMember, Range(0.01, 527040)]
    [Display(Name = "Custom duration", GroupName = "Rolling window", Order = 20, Description = "Used when Window = Custom. Must be positive and at most 366 days in total.")]
    public decimal CustomDuration
    {
        get => _customValue;
        set
        {
            if (value <= 0m || value > MaxCustomValue) return; // rejected
            _customValue = value;
            RecalculateValues();
        }
    }

    [DataMember]
    [Display(Name = "Custom unit", GroupName = "Rolling window", Order = 30)]
    public DurationUnit CustomUnit { get => _customUnit; set { _customUnit = value; RecalculateValues(); } }

    [DataMember]
    [Display(Name = "Require full window", GroupName = "Rolling window", Order = 40,
        Description = "When on, values are hidden until loaded history reaches the cutoff and while any candle in the window lacks footprint data.")]
    public bool RequireFullWindow { get => _requireFull; set { _requireFull = value; RecalculateValues(); } }

    [DataMember]
    [Display(Name = "Show VWAP", GroupName = "Lines", Order = 10)]
    public bool ShowVwap { get => _showVwap; set { _showVwap = value; ApplyVisibility(); } }

    [DataMember]
    [Display(Name = "Show 1 SD bands", GroupName = "Lines", Order = 20)]
    public bool Show1Sd { get => _show1; set { _show1 = value; ApplyVisibility(); } }

    [DataMember]
    [Display(Name = "Show 2 SD bands", GroupName = "Lines", Order = 30)]
    public bool Show2Sd { get => _show2; set { _show2 = value; ApplyVisibility(); } }

    [DataMember]
    [Display(Name = "Show status", GroupName = "Lines", Order = 40)]
    public bool ShowStatus { get => _showStatus; set { _showStatus = value; RedrawChart(); } }

    // ======================================================================================
    // Series and state
    // ======================================================================================

    private static readonly Color CenterColor = Color.FromArgb(0x00, 0xE5, 0xFF);   // cyan
    private static readonly Color BandColor = Color.FromArgb(0x5F, 0x9E, 0xA8);     // muted cyan

    private readonly ValueDataSeries _vwap = new("Vwap", "VWAP") { Color = CenterColor, Width = 2, ShowZeroValue = false };
    private readonly ValueDataSeries _up1 = new("Up1", "+1 SD") { Color = BandColor, Width = 1, ShowZeroValue = false };
    private readonly ValueDataSeries _dn1 = new("Dn1", "-1 SD") { Color = BandColor, Width = 1, ShowZeroValue = false };
    private readonly ValueDataSeries _up2 = new("Up2", "+2 SD") { Color = BandColor, Width = 1, ShowZeroValue = false };
    private readonly ValueDataSeries _dn2 = new("Dn2", "-2 SD") { Color = BandColor, Width = 1, ShowZeroValue = false };

    private Window _window;
    private bool _lastIsFinal;                 // the last bar in the window was pushed as completed
    private readonly PriceVolumeInfo _levelCache = new();
    private volatile string _status;
    private readonly RenderFont _statusFont = new("Arial", 9);

    public NqRollingVwap() : base(true)
    {
        Panel = IndicatorDataProvider.CandlesPanel;
        DataSeries[0] = _vwap;
        DataSeries.Add(_up1);
        DataSeries.Add(_dn1);
        DataSeries.Add(_up2);
        DataSeries.Add(_dn2);
        ApplyVisibility();
        EnableCustomDrawing = true;
        SubscribeToDrawingEvents(DrawingLayouts.Final);
    }

    private void ApplyVisibility()
    {
        _vwap.VisualType = _showVwap ? VisualMode.Line : VisualMode.Hide;
        _up1.VisualType = _dn1.VisualType = _show1 ? VisualMode.Line : VisualMode.Hide;
        _up2.VisualType = _dn2.VisualType = _show2 ? VisualMode.Line : VisualMode.Hide;
        RedrawChart();
    }

    protected override void OnRecalculate()
    {
        // Fields survive a recalculation: reset them here (the platform clears the series).
        _window = null;
        _lastIsFinal = false;
        _status = null;
    }

    protected override void OnCalculate(int bar, decimal value)
    {
        var duration = DurationOf(_preset, _customValue, _customUnit);
        var chart = ChartInfo;
        var barDur = chart == null ? null : BarDurationOf(chart.ChartType, chart.TimeFrame);
        if (InstrumentInfo == null || chart == null || duration == null || barDur == null || duration.Value < barDur.Value)
        {
            ClearAt(bar);
            if (bar == CurrentBar - 1)
                _status = duration == null ? "NQ Rolling VWAP: invalid window duration (must be positive and at most 366 days)"
                    : chart == null ? "NQ Rolling VWAP: waiting for chart information"
                    : barDur == null ? $"NQ Rolling VWAP: unsupported chart ({chart.ChartType} {chart.TimeFrame}); v0.1 needs a seconds or minute/hour time chart"
                    : InstrumentInfo == null ? "NQ Rolling VWAP: no instrument data"
                    : $"NQ Rolling VWAP: window {FormatSpan(duration.Value)} is shorter than one {FormatSpan(barDur.Value)} candle (insufficient resolution)";
            _window = null;
            return;
        }

        try
        {
            if (_window == null || bar < _window.Count - 1) Rebuild(bar, duration.Value);
            else Advance(bar);

            var candle = GetCandle(bar);
            DateTime asOf = candle.LastTime > candle.Time ? candle.LastTime : candle.Time;
            var r = _window.Evaluate(asOf);
            if (r.State == WindowState.OutOfOrder)
            {
                Rebuild(bar, duration.Value);
                r = _window.Evaluate(asOf);
            }
            Write(bar, r);
            if (bar == CurrentBar - 1) _status = StatusOf(r, duration.Value);
        }
        catch (OverflowException)
        {
            ClearAt(bar);
            _window = null;
            if (bar == CurrentBar - 1) _status = "NQ Rolling VWAP: arithmetic overflow; values unavailable";
        }
    }

    // Brings the window up to `bar` in order: a refresh of the forming bar replaces its moments;
    // a new bar commits the previous one (re-reading its final footprint once if it was still
    // forming when last seen) and appends the new one.
    private void Advance(int bar)
    {
        int lastCompleted = CurrentBar - 2;
        if (bar == _window.Count - 1)
        {
            if (!_lastIsFinal) _window.ReplaceLast(MomentsOf(bar));
            _lastIsFinal = bar <= lastCompleted;
            return;
        }
        while (_window.Count <= bar)
        {
            int prev = _window.Count - 1;
            if (prev >= 0 && !_lastIsFinal) _window.ReplaceLast(MomentsOf(prev)); // final snapshot, once
            int b = _window.Count;
            var c = GetCandle(b);
            _window.Add(c.Time, MomentsOf(b));
            _lastIsFinal = b <= lastCompleted;
        }
    }

    // Clean chronological pass over bars 0..bar (settings change, seek, out-of-order callback).
    private void Rebuild(int bar, TimeSpan duration)
    {
        _window = new Window(duration);
        _lastIsFinal = false;
        Advance(bar);
    }

    private Moments MomentsOf(int bar)
    {
        var c = GetCandle(bar);
        var b = new MomentsBuilder(_window);
        foreach (var level in c.GetAllPriceLevels(_levelCache))
        {
            if (level == null) continue;
            b.Add(level.Price, level.Volume);
        }
        return b.Finish(c.Volume);
    }

    private void Write(int bar, Result r)
    {
        bool hide = r.State != WindowState.Ok || (_requireFull && (r.Partial || r.NoFootprintBars > 0));
        if (hide) { ClearAt(bar); return; }
        _vwap[bar] = r.Vwap;
        _up1[bar] = r.Vwap + r.Sd;
        _dn1[bar] = r.Vwap - r.Sd;
        _up2[bar] = r.Vwap + 2m * r.Sd;
        _dn2[bar] = r.Vwap - 2m * r.Sd;
    }

    private void ClearAt(int bar)
    {
        _vwap[bar] = 0m; _up1[bar] = 0m; _dn1[bar] = 0m; _up2[bar] = 0m; _dn2[bar] = 0m;
    }

    private string StatusOf(Result r, TimeSpan duration)
    {
        var parts = new List<string> { "Rolling VWAP " + FormatSpan(duration) };
        switch (r.State)
        {
            case WindowState.Empty: parts.Add("no volume in window"); break;
            case WindowState.NumericalIssue: parts.Add("numerical issue (negative variance); values unavailable"); break;
        }
        if (r.Partial)
            parts.Add($"Partial window: {FormatSpan(r.Coverage)} of {FormatSpan(duration)} loaded" + (_requireFull ? " (hidden: Require full window)" : ""));
        if (r.NoFootprintBars > 0)
            parts.Add($"Incomplete: {r.NoFootprintBars} candle(s) without footprint data" + (_requireFull ? " (hidden)" : ""));
        if (r.MismatchBars > 0)
            parts.Add($"{r.MismatchBars} candle(s) footprint total != candle volume");
        return string.Join(" | ", parts);
    }

    protected override void OnRender(RenderContext context, DrawingLayouts layout)
    {
        var s = _status;
        if (!_showStatus || s == null || ChartInfo == null) return;
        // Below the NQ Absorption Bubbles status line (drawn at y = 10).
        context.DrawString(s, _statusFont, Color.Gray, 10, 28);
    }
}
