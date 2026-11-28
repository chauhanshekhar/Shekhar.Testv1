# 2026-11-27 BANKNIFTY: live vs backtest parity

> **UPDATE (28 Nov, evening):** the result files were regenerated again after wiring CrossIndexAgreementGate into the parity run
> (it was never given the active-symbol list there) and with NIFTY at 2 lots (StrategySettings AdaptiveLotMin, set 28 Nov).
> The replay now takes exactly the 6 live trades (10456-10461): total -1,477 vs live -3,889; the whole difference is NIFTY
> 10457, which live traded with 4 lots (-4,667) and the replay with 2 (-2,340). The 4 CrossIndex rows and the 2 StaleEntry rows
> are no longer unexplained: the replay itself now blocks them on cross-index. 7 replay-only rows remain, all stateful
> (OnePositionGate x6, DuplicateSignalGate x1). Optional `--stale-entry-replay <seconds>` replays StaleEntryGate from MarketTicks;
> on this day it blocks none of the 6 real signals at 0 s or 19 s.
>
> **CORRECTION (28 Nov, re-run):** signal-parity.csv, signal-parity-summary.md and backtest-trades.* in this folder were
> regenerated with per-second exit replay ("Exit ticks: 6 live signals with SignalOptionTicks"). The earlier files were
> produced on minute-sampled premiums, so the "14:45 MINUTE_PATH_MISSED_STOP / +2,644 vs 0" explanation below describes
> those old files only. With ticks, matched trades are: 10456 -68/-68, 10458 +2,744/+2,659, 10459 -81/-81,
> 10460 -1,732/-1,732, 10461 0/0 (backtest/live); matched total -310 vs live -3,889.
> **Still unexplained:** NIFTY 10457 (live -4,667, replay -1,173). Replay-only entries still use minute prices, and
> StaleEntryGate is not replayed. The tables and root-cause text below are the old analysis and are kept for history.

Read-only. Commands (run from the repo root, Worker `appsettings.Production.json` connection, live StrategySettings):

```
dotnet run -c Release --project src/Trading.Backtest -- --signal-parity --from 2026-11-27 --out docs/research/2026-11-27-parity
dotnet run -c Release --no-build --project src/Trading.Backtest -- --tick-check --from 2026-11-27 --out docs/research/2026-11-27-parity
```

Files: `signal-parity.csv` / `signal-parity-summary.md` (per-minute replay vs live), `backtest-trades.csv` (stateful
simulation, one position at a time), `tick-check.csv` / `tick-check-summary.md` (replay exit vs the per-second
`SignalOptionTicks` path).

## Headline

BANKNIFTY **entries match 2 of 2** (13:15 PUT and 14:45 PUT, same minute, same side, same strike 63200 PE) in both the
per-minute parity and the stateful backtest. All 6 live signals across the three indices were reproduced (100%).
The day's difference is **exits**, not signals.

## BANKNIFTY rows

| Time | Side | Strike | Status | Live | Backtest | Root cause |
|---|---|---|---|---|---|---|
| 11:25 | PUT | — | BACKTEST_ONLY_STATEFUL | blocked: OnePositionGate (SENSEX 10458 open) | entry, 0.00 | Stateful: one-position rule. backtest-trades also skips it (its SENSEX 11:16 trade is open). Expected. |
| 13:15 | PUT | 63200 PE | MATCH (10459) | fill 1202.25, PROTECTED_SL_HIT 13:28:38, **−81** | entry 1207.80, PROTECTED_SL_HIT 13:34, **0.00** | Same exit reason; exit 6 min later and entry premium 5.55 higher because the replay samples one premium per minute (tick-check: SAME). |
| 13:17 | PUT | — | BACKTEST_ONLY_STATEFUL | blocked: OnePositionGate (own 10459) | entry | Stateful. Expected. |
| 13:30 | PUT | — | BACKTEST_ONLY_STATEFUL | blocked: DuplicateSignalGate (cooldown after PROTECTED_SL 13:28) | entry, −2,386 (OPTION_SL) | Stateful; in backtest-trades the 13:15 trade is still open until 13:34, so it is not taken there either. |
| 14:45 | PUT | 63200 PE | MATCH (10461) | fill 1199.05, PROTECTED_SL_HIT 14:46:36, **0.00** | FORCE_EXIT_EOD 15:15, **+2,643.87** | **MINUTE_PATH_MISSED_STOP** (tick-check). See below. |

### 14:45 PUT (signal 10461) — the whole P&L gap

- Breakeven arm level = entry 1199.05 + `BreakevenBufferPoints` 15 = **1214.05**.
- Live (per-second ticks): premium printed **1214.40 at 14:45:46** → ProtectedSL set to 1199.05 at 14:45:47 →
  premium back to **1199.05 at 14:46:35** → PROTECTED_SL_HIT at 0.00.
- Replay (`OptionMinuteHistory`, one LTP per minute): 14:45 1199.05, 14:46 1200.00, **14:47 1213.50**, 14:48 1183.40 …
  The highest sample, 1213.50, is 0.55 below the arm level, so the replay never arms breakeven; 1183.40 is above
  OptionSL 1162.07, so nothing stops it out and it rides to EOD.
- So the backtest's +2,644 is an artefact of minute-sampled premiums missing a 1-second peak and a 1-second trough.

## Things ruled out (evidence)

| Hypothesis | Result |
|---|---|
| 23 Nov fixes not on main | On main: `5671e31` (merge of `2ec4493`, breakout re-anchor + NoTradeWindowGate registration), `NoTradeWindowGate` is in `SignalWorker` PreGates. Working tree clean; main = origin/main = `c926aa2`. |
| Deployed build older than main | `SignalOptionTicks` (added by the newest Worker code, committed as `2499846` on 27 Nov 13:00) has rows from **2026-11-26 10:18** for 10 signals → the live Worker was already running that tick-recorder code on 26–27 Nov. No version table exists, so the exact deployed commit can't be proven. |
| 23 Nov fixes should have changed 27 Nov | Both features are **off** live: `EnableBreakoutProtection` IsActive=0 (since 23 Nov 10:19), `EnableNoTradeWindowGate` IsActive=0 (since 4 Oct). IsActive=0 on a bool key means OFF. Zero BreakoutProtection / NoTradeWindow / "level moved" blocks on 27 Nov; no BANKNIFTY CALL was generated all day (both signals PUT). |
| Settings changed mid-day | No StrategySettings row updated after 24 Nov 13:16. SystemSettings: only the Groww token (28 Nov). |
| Missing / late candles | BANKNIFTY 375/375 1m and 75/75 5m bars for 27 Nov, no gaps. |
| Indicator / 5m-bar drift, warm-up | The replay fired at the exact live minutes for both BANKNIFTY entries and for all 6 live signals → no evidence of candle revision or warm-up differences on this day. |
| HeroZero / selector | Both live signals were SINGLE / Directional / Breakdown; the replay matched them with the selector replayed. |

## Root causes by count (BANKNIFTY)

1. Stateful gates the per-minute replay doesn't share (OnePositionGate ×2, DuplicateSignalGate cooldown ×1) — 3 rows, expected, no P&L impact in the stateful backtest.
2. Minute-sampled option premium in the exit replay — 2 rows (both matched trades): 14:45 MINUTE_PATH_MISSED_STOP (+2,644 vs 0), 13:15 exit timing/entry premium (0 vs −81).

Other symbols, for context: CrossIndexAgreementGate is not replayed on per-minute parity rows (4 NIFTY/SENSEX BACKTEST_ONLY rows at 10:47–10:51),
StaleEntryGate blocked NIFTY/SENSEX at 10:45 live (not replayed), and that early divergence shifts the stateful SENSEX/NIFTY sequence.
