# NOTES

## v0.1: rolling VWAP and deviation bands

### APIs used (checked 2026-12-30 against docs.atas.net and by reflection over the installed ATAS X assemblies)
- `IndicatorCandle`: `Time` (open), `LastTime` (last trade), `Volume`, `GetAllPriceLevels(PriceVolumeInfo cacheItem)`. The cache overload reuses one `PriceVolumeInfo`, as the performance page recommends; rows are read inside the loop and never kept. `PriceVolumeInfo.Price` / `.Volume` are `decimal`.
- `ChartInfo.ChartType` / `ChartInfo.TimeFrame` are strings. `Indicator.ChartType` / `.TimeFrame` exist but are `[Obsolete("Use ChartInfo...")]`, so only `ChartInfo` is used. The string conventions were taken from ATAS's own indicators (BarTimer, FairValueGap, VolumeSupResZones read by IL scan): `ChartType == "Seconds"` with `TimeFrame` like `"15"`; `ChartType == "TimeFrame"` with `"M1"`, `"M30"`, `"H4"`, `"Hourly"`, `"Daily"`, `"Weekly"`, `"Monthly"`. Everything else (`"Tick"`, `"Volume"`, `"Range"`, `"Renko"`, `"RangeX"`, `"ReversalX"`...) is non-time.
- `ValueDataSeries(id, name)` with `Color`, `Width`, `VisualType` (`VisualMode.Line` / `VisualMode.Hide`), `ShowZeroValue = false` so a cleared bar (0) isn't drawn.
- Lifecycle: `OnRecalculate` resets fields (the platform clears series but not fields), then `OnCalculate` runs for bars 0..N-1, then repeatedly for the last bar on every change. `OnCalculate` never runs concurrently with itself. Setters call `RecalculateValues()`.

### Design decisions
- **Pure core:** `Moments`, `MomentsBuilder`, `Window`, `DurationOf` and `BarDurationOf` use no ATAS types, so they're tested directly.
- **Moments:** `V, A, B` about a fixed origin (the first positive footprint price of the calculation, fixed until rebuild), in `decimal`. VWAP = `o + A/V`, variance = `B/V − (A/V)²`. A negative variance within `1e-18 × max(1, B/V)` is clamped; larger is `NumericalIssue` (values hidden, status says so). `OverflowException` hides values and reports overflow.
- **Window:** committed candles `[left, n−2]` are summed once into running totals. The forming candle `n−1` is held separately and replaced on each refresh. `Add` commits the previous last candle once. `Evaluate(asOf)` evicts committed candles with `start < asOf − duration`, each subtracted once; the forming candle is never evicted, but contributes nothing if it too starts before the cutoff. If `asOf` moves back past an evicted candle, `Evaluate` returns `OutOfOrder` and the indicator rebuilds.
- **Footprint reads:** a completed history bar is read once. The forming bar is re-read on every refresh (its own rows only, never the window's). At rollover the previous forming bar is re-read once more for its final snapshot before it's committed, unless it was already pushed as completed.
- **As-of:** `max(Time, LastTime)` of the bar being calculated. Historical values use only bars up to that bar.
- **Clock / pauses:** no timer. v0.1 defines the line as evaluated at the last execution. A timer would need a market clock in the candle timestamp basis and writing series from the GUI thread (`DoActionInGuiThread`); neither is verified yet, and the plan allows this fallback.
- **Coverage:** `Partial` when nothing has been evicted yet and the first loaded candle starts after the cutoff; coverage = `asOf − first candle start`. `Require full window` hides values when partial or when any candle in the window has volume but no footprint rows.
- **Footprint checks:** `NoFootprint` (candle volume > 0 but no positive rows) and `Mismatch` (row total ≠ `candle.Volume`) are counted in the window and shown in the status line. The docs don't say whether the row total always equals candle volume; the mismatch count is there to verify it on real data.
- **Unsupported states (no line, status message):** non-time charts, Daily/Weekly/Monthly bars (session-length, not a fixed duration), a window shorter than one candle, an invalid custom duration, missing instrument or chart information.
- **Custom duration:** the setter rejects ≤ 0 and > 527,040 (366 days in minutes) and keeps the previous value. The combined value × unit ≤ 366 days is checked at calculation time, because ATAS may apply saved settings in either order (checking in the setter would reject e.g. 10,000 minutes when the unit isn't loaded yet).
- **Status line** at (10, 28), below the NQ Absorption Bubbles status line at (10, 10). Render only reads a published string.
- **Threading:** all state is touched only in `OnCalculate`/`OnRecalculate`; there's no timer.

### Checked off-platform
- **Compiled** against the installed ATAS X assemblies (`ATAS.Indicators`, `ATAS.DataFeedsCore`, `ATAS.Types`, `OFT.Attributes`, `OFT.Rendering`, `OFT.Core`, `Utils.Common`, `System.Drawing.Common`), net10.0-windows: 0 errors, 0 warnings.
- `tests/` (`dotnet run --project tests`): 35 checks, all passing.
  - Formula: 100×1 + 102×1 → 101, SD 1, bands 100/102 and 99/103. 3:1 and 1:3 weights at 100/104 → 101 and 103, SD √3. Single price → SD exactly 0. Zero/negative rows ignored.
  - Cutoff: 10:00:30, 60 min, 1-minute chart → 09:00 excluded, 09:01..10:00 (60 candles) included and equal to brute force. Exactly at the cutoff included; 1 ms later excluded whole. A window shorter than the forming candle's age → empty.
  - 50 forming snapshots replace rather than accumulate; rollover commits once. 200 bars through a 10-minute window: evictions == left index, totals equal brute force.
  - Randomized 15-second data with gaps, 15 min / 1 h / 4 h windows and growing forming snapshots: 3,565 evaluations all equal a brute-force recomputation (volume, VWAP, SD).
  - No reset across midnight/hour; a Friday → Sunday gap evicts by elapsed time under 24 h and is spanned by 7 days.
  - Zero volume → empty. Missing footprint flagged and leaves the window with its candle. Row/volume mismatch reported. Partial coverage and its span; full window once history reaches the cutoff. Backwards as-of → OutOfOrder.
  - Presets, custom units, rejection of nonpositive and > 366 days. Chart parsing for Seconds/M/H/Hourly; Daily/Weekly/Monthly and non-time charts unsupported.
  - 7 days of 15-second candles (40,321 × 12 rows) in one pass: about 100 ms.

### Compile and runtime risks
- `GetAllPriceLevels(cacheItem)` may yield the same object each row; the code reads it immediately and doesn't keep it.
- `CurrentBar` during the history pass is assumed to be the full loaded count (so `bar <= CurrentBar − 2` means completed). If it grows during the pass, completed bars would only be re-read once extra at rollover; values are unaffected.
- `VisualMode.Hide` toggles override a line style chosen in the native series settings when Show is toggled.
- Time basis: candle timestamps are used directly. On a UTC feed (most), durations are true elapsed time across DST. If the NQ feed stamps exchange-local time, DST weeks would be off by one hour.

### Needs ATAS to verify
- Compile in the ATAS X Script Editor and load on NQ 15-second and 1-minute charts.
- Status line: chart recognized (no unsupported message), partial-window text on short history, and whether the footprint/volume mismatch count is zero on real data.
- Hand-check one small window (e.g. Custom 2 minutes on a 1-minute chart) against the footprint numbers.
- Live: the forming candle updates the line without drift, a new candle doesn't jump, and old candles leave the window.
- Replay across hour, midnight and weekly boundaries: no restart. Seek backward and reload at the same point: identical completed values.
- 15-second vs 1-minute at matched times: differences within about one candle of left-edge volume.
- 7 days on a 15-second chart: load time and smoothness with the history ATAS provides.
- Time basis of NQ candles on this feed (UTC vs exchange-local) around a DST change.
