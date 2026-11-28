# Signal parity: replay vs real signals

From 2026-11-27 IST; live StrategySettings; trading mode Paper; BreakoutProtection from StrategySettings; selector replayed (MarketRegimeGate, Range/Reversal/NoTrade/News routing); 5m confirmation, Chop/FastEma/SessionTrend/EarlyTrend/IndexStopFloor/AtrGate replayed; stateful gates are reported, not replayed.

**Settings changed on or after the replay start - the replay uses today's value unless overridden with --set:**

| SettingKey | Symbol | Current value | Active | UpdatedOn | Overridden |
|---|---|---:|---|---|---|
| AdaptiveLotMin | NIFTY | 2.000000 | True | 2026-11-28 18:11 | NO |

## Profit (Rs; backtest is gross, no brokerage/slippage)

| Total | Trades | Backtest P&L | Live P&L |
|---|---|---:|---:|
| TOTAL_BACKTEST | all replay entries: 13 trades, 3 win / 10 loss | +2,307.97 |  |
| TOTAL_BACKTEST_EXCL_STATEFUL | without entries a live position/cooldown blocked: 6 trades, 1 win / 5 loss | -1,483.36 |  |
| TOTAL_MATCH | signals both took (backtest vs live): 6 trades, 1 win / 5 loss | -1,483.36 | -3,889.00 |
| TOTAL_LIVE | real signals (TradeJournal): 6 trades, 1 win / 5 loss |  | -3,889.00 |

Real signals: 6; comparable (Directional, inside the window, with replay data): 6; reproduced by the replay: 6 (100.0%).

## Every status

| Status | Count |
|---|---:|
| BACKTEST_ONLY_STATEFUL | 7 |
| MATCH | 6 |

## Real signals the replay missed, by the replay gate that blocked them (fix these first)

| Replay BlockedBy | Count |
|---|---:|

## Replay-only entries, by the live gate that stopped them

| Live BlockedBy | Stateful (expected) | Count |
|---|---|---:|
| OnePositionGate | yes | 6 |
| DuplicateSignalGate | yes | 1 |

## Per day

| Date | Real | Reproduced | Missed | Replay-only (non-stateful) |
|---|---:|---:|---:|---:|
| 2026-11-27 | 6 | 6 | 0 | 0 |
