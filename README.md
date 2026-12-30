# ATAS X NQ Rolling VWAP v0.1 (experimental)

Volume-weighted average traded price over a **rolling elapsed-time window** (default 24 hours), with optional standard deviation bands. Built for NQ on 15-second and 1-minute charts.

## Install

1. Open the ATAS X Script Editor and create a new **C#** script.
2. Paste the whole contents of `NqRollingVwap.cs` and run it.
3. Add **NQ Rolling VWAP v0.1** to a seconds or minute/hour time chart. It draws on the price panel and can sit next to NQ HVN Zones and NQ Absorption Bubbles (its status line is drawn just below theirs).

## What you see

- **VWAP** (cyan, width 2): volume-weighted traded price of every candle in the window.
- **±1 SD bands** (muted cyan, width 1, on) and **±2 SD bands** (off): `VWAP ± SD` and `VWAP ± 2 × SD`. They use the same window and volume weights as the center.
- **Status line** (top left), for example `Rolling VWAP 24h | Partial window: 6h 12m of 24h loaded`.
- Colors, widths and line styles are the native series settings in the indicator's drawing settings. The *Show* toggles switch each line between Line and Hide.

## The window is elapsed time

- **1 hour / 4 hours / 24 hours / 7 days / Custom** (minutes, hours or days, up to 366 days).
- **24 hours** means the last 24 elapsed hours, not "today's session". **7 days** means the last 7 calendar days, weekends included, not "this week".
- The line never resets at midnight, the session open, the top of the hour or Monday. That's the difference from ATAS's anchored session/week VWAP, which restarts at each period. Don't expect the two to agree.
- The duration doesn't depend on the chart timeframe. The same 24 hours on a 15-second and a 1-minute chart cover the same time (see *Cutoff* for the small expected difference).
- Closed hours contribute no volume, but they still count as elapsed time. On Sunday evening, a 24-hour window no longer includes Friday's trading.

## Formula

For every footprint row (price `p`, total volume `v > 0`) of every candle in the window, about a fixed origin `o`:

```
V = Σ v        A = Σ v·(p − o)        B = Σ v·(p − o)²
VWAP = o + A / V
variance = B / V − (A / V)²        (population, volume-weighted)
SD = √variance
```

Example: price 100 volume 1 and price 102 volume 1 give VWAP 101, SD 1, 1 SD bands 100/102 and 2 SD bands 99/103.

SD is the volume-weighted dispersion of traded prices in the window. It isn't the dispersion of the VWAP line's own values. Arithmetic is in `decimal`. Tiny negative variance from rounding is clamped to zero; anything larger hides the values and reports a numerical issue.

## Data: footprint volume at price

v0.1 reads each candle's native footprint (`GetAllPriceLevels`), so price weighting is exact for every included candle. It never falls back to HLC3 or close × volume. A candle that has volume but no footprint rows is flagged as **Incomplete** in the status line, and its volume is not invented.

## Cutoff (candle-granular, not exact to the second)

Each value is evaluated **as of its candle's last trade** (`LastTime`). With `cutoff = as-of − duration`:
- A candle is included if it **starts** at or after the cutoff, through the as-of candle. A candle starting exactly at the cutoff is included.
- The oldest candle that **straddles** the cutoff is excluded whole. It's never prorated by seconds, because volume isn't spread evenly through a candle.
- So the window can miss up to about **one chart candle** of in-window volume at its left edge: up to 15 s on a 15-second chart, up to 1 min on a 1-minute chart. Compare timeframes with that in mind.
- Example: at 10:00:30 with a 60-minute window on a 1-minute chart, the cutoff is 09:00:30. The 09:00 candle straddles it and is excluded; 09:01 through the forming 10:00 candle are included.
- A window shorter than one chart candle is shown as *insufficient resolution* with no line.

## Live updates

- The forming candle's footprint is re-read on every update and replaces its previous contribution, so nothing is counted twice. Completed candles are added once and subtracted once when they expire.
- The window advances **on executions**. During a pause in trading, the line stays at its value as of the last trade; it doesn't evict expired candles on a timer.
- Replay: only candle timestamps are used, never the computer's clock, so replay speed doesn't matter. Seeking or reloading recalculates from scratch.

## Coverage

- **Partial window** (default: values shown): until loaded history reaches the cutoff, the status line shows how much is loaded, e.g. `Partial window: 6h 12m of 24h loaded`. Coverage is the span of loaded candles; it doesn't prove the feed has no gaps.
- **Require full window** (off): when on, values are hidden while the window is partial or any candle in it lacks footprint data.
- There's no max-bars-back setting, so the window is never silently shortened. A rolling 7 days on a 15-second chart needs about 40,000 loaded candles: load at least 7 days (plus a little) of history in the chart's settings. If ATAS provides less, you'll see the partial status instead of a shorter window.

## Supported charts

Seconds charts (e.g. 15 s) and minute/hour time charts (M1, M5, M30, Hourly, H4...). Tick, volume, range, Renko and other non-time charts, and session-length Daily/Weekly/Monthly bars, show an *unsupported chart* message and no line.

## Settings

| Group | Setting | Default |
|---|---|---|
| Rolling window | Window | 24 hours |
| Rolling window | Custom duration / Custom unit (Custom only) | 24 / Hours |
| Rolling window | Require full window | off |
| Lines | Show VWAP / Show 1 SD bands / Show 2 SD bands | on / on / off |
| Lines | Show status | on |

## Time zone and DST

Candle times are ATAS market-data time for the instrument, which is UTC for most feeds, and the window is measured on those timestamps directly. On a UTC feed a 24-hour window is always 24 elapsed hours, including across DST changes, so it won't always start at the same local clock time. If a feed stamps candles in exchange-local time, a DST change would make the window one hour off for a day; check `NOTES.md`.

## Limitations

- Not exact to the second (see *Cutoff*). An exact execution-timestamp cutoff is planned for a later version.
- **Not run in ATAS yet:** v0.1 compiles against the ATAS X assemblies (.NET 10). The window math is checked off-platform by `tests/` (`dotnet run --project tests`, needs ATAS X installed). See `NOTES.md` for the checks still to do on a chart.
