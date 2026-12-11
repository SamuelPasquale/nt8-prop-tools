# Drift report

Live fills versus backtest trades. Slippage is in ticks, positive = the live fill was worse than the backtest price.

| Strategy | Live trades | Backtest trades | Matched | Live only | Backtest only | Mean entry slip (ticks) | Mean exit slip (ticks) | Live P&L, matched | Backtest P&L, matched | Difference |
|---|---|---|---|---|---|---|---|---|---|---|
| GuardedSmaCross | 9 | 9 | 8 | 1 | 1 | +0.50 | +0.50 | -64.00 | -60.00 | -4.00 |

P&L is gross (price only, before commissions) on the quantity both sides traded. Backtest trades outside the period the live log covers are left out.

## GuardedSmaCross

| Entry time (live) | Instrument | Side | Qty live / backtest | Entry live | Entry backtest | Entry slip (ticks) | Exit live | Exit backtest | Exit slip (ticks) | P&L live minus backtest |
|---|---|---|---|---|---|---|---|---|---|---|
| 2026-02-02 10:00:01 | MNQ MAR26 | short | 1 / 1 | 20975.00 | 20975.00 | +0.0 | 20930.00 | 20930.00 | +0.0 | +0.00 |
| 2026-02-03 10:00:01 | MNQ MAR26 | long | 1 / 1 | 20990.25 | 20990.00 | +1.0 | 20970.00 | 20970.00 | +0.0 | -0.50 |
| 2026-02-04 10:00:01 | MNQ MAR26 | long | 1 / 1 | 21030.00 | 21030.00 | +0.0 | 21075.00 | 21075.00 | +0.0 | +0.00 |
| 2026-02-06 10:00:01 | MNQ MAR26 | long | 1 / 1 | 21180.25 | 21180.00 | +1.0 | 21160.00 | 21160.00 | +0.0 | -0.50 |
| 2026-02-09 10:00:01 | MNQ MAR26 | short | 1 / 1 | 21120.00 | 21120.00 | +0.0 | 21140.00 | 21140.00 | +0.0 | +0.00 |
| 2026-02-10 10:00:01 | MNQ MAR26 | short | 1 / 1 | 21160.00 | 21160.00 | +0.0 | 21180.25 | 21180.00 | +1.0 | -0.50 |
| 2026-02-11 10:00:01 | MNQ MAR26 | long | 1 / 1 | 21100.25 | 21100.00 | +1.0 | 21080.00 | 21080.00 | +0.0 | -0.50 |
| 2026-02-12 10:00:01 | MNQ MAR26 | long | 1 / 1 | 21175.25 | 21175.00 | +1.0 | 21154.25 | 21155.00 | +3.0 | -2.00 |
- LIVE ONLY: 2026-02-11 14:05:00 MNQ MAR26 long 1 at 21100.00 (no backtest trade within 120 s)
- BACKTEST ONLY (missed live): 2026-02-05 10:00:00 MNQ MAR26 long 1 at 21105.00
