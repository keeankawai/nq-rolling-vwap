# PLAN

## Target version

v0.1

## Goal

Build an ATAS X C# indicator named NQ Rolling VWAP. It continuously measures volume-weighted traded price over a selectable elapsed-time window, default 24 hours. Include selectable 1-hour, 4-hour, 24-hour and 7-day presets plus a custom duration, and optional standard deviation bands.

## v0.1 data choice

Use native per-candle footprint volume at price for efficient historical and live calculation. This gives exact price weighting for included candles but a candle-granularity approximation at the left time cutoff. Clearly label this in README and the settings description. An exact execution-timestamp cutoff is a later version requiring verified historical execution access. Do not represent this version as exact to the second.

## Indicator and inputs

- Create NqRollingVwap.cs for the ATAS X Script Editor. Use the candle panel, native value series for the center and bands, and supported serialized settings. Inspect current official API documentation before relying on new calls.
- Preset enum: Hour1, Hours4, Hours24 (default), Days7, Custom. For Custom, use a numeric duration and unit Minutes/Hours/Days. Duration is elapsed time, independent of chart timeframe. Reject nonpositive/overflowing values.
- Show VWAP on, Show 1 SD bands on, Show 2 SD bands off. Bands symmetric around VWAP, using the same window and volume weights as the center. Expose center/band colors, widths and visibility using native series settings. Initial center cyan, bands muted cyan, widths 2 and 1 respectively, no shaded fill.
- Daily preset means last 24 elapsed hours. Weekly preset means last 7 elapsed calendar days. These are rolling durations; document the difference from a current-session/current-week anchor. No reset at midnight, session open or Monday.
- Restrict v0.1 to time-based charts, targeting NQ 15-second and 1-minute charts. For unsupported chart types show a clear message. A window shorter than chart bar duration needs a clear unsupported/insufficient-resolution state rather than a plausible-looking line.

## Time and cutoff

1. For each historical bar i, evaluate as of that candle's LastTime and use only bars up to i. For the forming bar, prefer a verified replay-aware ATAS clock converted to the candle timestamp basis; otherwise use the latest candle LastTime and document that the rolling window advances on executions. Never use machine wall-clock time for replay. Support seeking backward via a clean recalculation.
2. Window is (asOf - duration, asOf]. Include only candle contributions with candle.Time strictly greater than the cutoff, plus an exactly-at-cutoff start if the candle's first execution is known to be later than the cutoff. For implementation simplicity choose candle.Time >= cutoff consistently and document the equality convention. Exclude the oldest straddling candle entirely; never prorate it by seconds, since traded volume is uneven through a candle. Include the current candle's available footprint.
3. This conservative rule can omit up to roughly one chart candle of in-window volume at the left edge. Compare results across chart timeframes with that expected boundary difference. Values update live from the current candle. With no trades and zero retained volume, clear all series values rather than carrying a stale average.
4. If an API supports an event-time timer reliably, let it evict expired contributions during pauses in trading and update the latest output. Otherwise define the line as evaluated at the last execution. Record the behavior verified in ATAS X.
5. Treat timestamps in a single consistent time basis, accounting for session timezone and DST. A 24-hour duration is 24 elapsed hours, not always the same local clock time on a DST transition. Closed hours contribute no volume. Seven calendar days naturally includes weekends. A missing data interval is not evidence of zero trading.

## Volume-weighted calculation

For each included candle, iterate GetAllPriceLevels() once when its contribution is first needed, summing raw positive Total Volume by price. Do not approximate with HLC3 or closing price times candle volume when footprint data is unavailable.

Let V=sum(volume), A=sum(volume*(price-origin)), B=sum(volume*(price-origin)^2), using a fixed numerical origin and decimal accumulators. Then VWAP=origin+A/V and population variance=B/V-(A/V)^2. SD=sqrt(variance), bands=VWAP +/- SD and +/-2*SD. This is volume-weighted price dispersion, not dispersion of successive VWAP line values. Clamp only tiny negative rounding residue to zero and investigate material negative variance. Guard missing instrument/candle data, zero volume and overflow.

When candles have volume but lack a usable footprint, mark the affected output as incomplete/unavailable and explain it. Do not silently synthesize volume-at-price data or pretend the window is complete.

## State and performance

- Maintain per-bar cached moments and a sliding queue/window sum so expired bars are subtracted once. Avoid iterating all retained footprint rows on every live tick.
- Keep completed-bar contributions immutable except when ATAS signals a recalculation/correction. Replace the forming candle's moments on refresh, rather than adding its entire cumulative footprint repeatedly. At rollover, commit its final snapshot once and start the new forming contribution.
- Perform a single chronological history pass. Historical value at i must use that bar's as-of timestamp, never the latest chart time or later bars.
- On settings/instrument/timeframe changes, history reload, replay seek or out-of-order callbacks, rebuild consistently through supported ATAS lifecycle hooks.
- Use thread-safe state if timers and calculation overlap. The render/status path must not mutate calculation state.

## Coverage indication

Default to show available partial-window results with a small Partial window status until loaded history reaches the requested cutoff. Show the amount of loaded coverage when practical. Add Require full window, default off, to suppress partial outputs when enabled. Reaching a history timestamp before the cutoff shows coverage span, not proof that no feed gaps exist. Mark known missing footprint data separately.

A rolling week on a 15-second chart can require tens of thousands of loaded bars. Document the history requirement and avoid an arbitrary max-bars-back setting that silently shortens the requested window. If the platform provides insufficient data, show partial/unavailable state. Never substitute a shorter duration silently.

## Verification

- Compile in ATAS X Script Editor and compare an included sample with price 100 volume 1 and price 102 volume 1: VWAP 101, SD 1, first bands 100/102, second bands 99/103. Different volume weights must change both center and variance correctly.
- Test a candle just before, exactly at and just after cutoff. At 10:00:30 with a 60-minute window on a 1-minute chart, the 09:00 candle is excluded as straddling; later candles through the forming candle contribute. Document the approximation.
- Verify repeated forming snapshots do not double-count and the final candle footprint is committed once at rollover. Check expired bars are removed exactly once.
- Replay across hourly, daily and weekly boundaries. The center must not restart there. Verify window eviction, zero volume, missing footprints, insufficient history, DST and closed-market gaps.
- Compare 15-second and 1-minute charts at matched times and account for expected cutoff resolution differences. Do not require agreement with native anchored VWAP whose window or deviation method differs.
- Reload/replay the same point with identical data and verify completed outputs. Test performance with 7 calendar days on a 15-second chart where history permits.
- Create README.md with installation, elapsed-time semantics, formula, coverage and cutoff limitations. Record implementation, tests and remaining ATAS desktop checks in NOTES.md.

## References

- https://docs.atas.net/en/chart-indicators/market-data/candles-and-footprint.html
- https://docs.atas.net/en/chart-indicators/sessions.html
- https://docs.atas.net/en/chart-indicators/performance.html
