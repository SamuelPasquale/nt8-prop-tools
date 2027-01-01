# Exec Logger + Drift Report

Two tools for reconciling live trades with the backtest of the same strategy.

- **Exec Logger** is a NinjaTrader 8 add-on that records every execution on the selected accounts to a CSV file, with one file per strategy. It
  is read-only and does not affect trading.
- **Drift Report** is a Python script that pairs the fills into round-trip trades, matches them to a backtest trade list, and reports missed
  trades, extra trades and slippage in ticks.

## The problem

Live results usually diverge from the backtest for one of three reasons: the strategy misses trades the backtest took (it was switched off, the
data was delayed, or a filter behaved differently in realtime), it takes trades the backtest did not, or its fills are worse than the backtest
assumed. NinjaTrader's Executions grid contains the raw fills, but it does not save them to a permanent file per strategy, can lose history,
and has to be compared to the backtest manually.

## Exec Logger

### What it writes

`Documents\NinjaTrader 8\ExecLogger\fills\<strategy>_<account>_execlog.csv`, with one row for each execution:

```
Instrument,Action,Quantity,Price,Time,ID,Order ID,E/X,Name,Commission,Account display name,Strategy,Logger session
MNQ MAR26,Buy,1,20990.25,2026-02-03 10:00:01.250,e2a,o2a,Entry,SMA,0.35,Sim101,GuardedSmaCross,S1
```

The first eleven columns match NinjaTrader's own Executions grid export. The `E/X` column is left blank when NinjaTrader does not say whether a
fill is an entry or an exit, and the drift report uses the `Action` column instead. Executions that do not belong to a strategy, such as orders placed or
closed by hand, are saved to `manual_<account>_execlog.csv`.

### Reliability

- **Read-only:** It does not place, change or cancel orders, close positions, or turn strategies on or off.
- **Failed writes:** A row counts as written once it is on disk. If a write fails, the row is kept in memory, retried every 30 seconds, and saved
  to `exec_logger.pending` in case of a restart.
- **Duplicates:** NinjaTrader sends old fills again after a restart. Each execution ID is written once, and the same fill under a new ID is only
  dropped if an earlier logger session already wrote it. Two identical partial fills in one session are both kept. Dropped rows are copied to
  `exec_logger_dropped.csv`.
- **Status:** `exec_logger.heartbeat` is rewritten every 30 seconds for use by a monitor. One line is printed in the Output window when writing
  starts to fail, and another when it recovers.
- **Accounts:** Nothing is logged until an account is named in the settings file.

### Install

1. Copy `src/ExecLogger.cs` to `Documents\NinjaTrader 8\bin\Custom\AddOns\`.
2. In NinjaTrader: **New > NinjaScript Editor**, press **F5** to compile.
3. The first run creates `Documents\NinjaTrader 8\ExecLogger\exec_logger.txt`. Edit it:

   ```
   account=Sim101
   # optional: a shorter file name for a strategy
   map=MyVeryLongStrategyName=mvl
   ```

   Repeat the `account=` line for additional accounts. Changes are applied within 30 seconds without a restart.
4. Check the Output window (**New > NinjaScript Output**) for a line starting `ExecLogger 1.3:`.

To remove the logger, delete the file, compile and restart NinjaTrader. Until the restart, the copy already in memory continues to log.

### Test drill

On a simulation account, place and close one manual 1-contract trade. Within a second, `fills\manual_<account>_execlog.csv` should contain two
rows. Open the file in a text editor and not in Excel, which locks the file and prevents new rows from being written until it is closed.

## Drift Report

### Run it

```bash
python3 drift_report/drift_report.py \
  --fills "C:/Users/you/Documents/NinjaTrader 8/ExecLogger/fills" \
  --backtest backtest_trades.csv \
  --out drift.md
```

Requires Python 3.9 or newer, standard library only.

The backtest trade list can be either of the following:

1. NinjaTrader's own export, from **Strategy Analyzer > Trades tab > right click > Export**.
2. A plain CSV with the columns `strategy, instrument, side, qty, entry_time, entry_price, exit_time, exit_price`.

| Option | Meaning |
|---|---|
| `--map live=backtest` | Pair names that differ between the log and the backtest. Repeatable. |
| `--tolerance 120` | Seconds within which a live entry and a backtest entry count as the same trade. |
| `--shift 1` | Hours to add to backtest times when the two clocks are in different time zones. |
| `--point-value MNQ=2`, `--tick MNQ=0.25` | Add or override contract specs. Common CME index, metal and energy futures are built in; check them against the exchange's specs. |

### What you get

The output is a Markdown report. The example below is generated from the synthetic files in [`examples/`](examples/), which use made-up prices
and not market data:

| Strategy | Live trades | Backtest trades | Matched | Live only | Backtest only | Mean entry slip (ticks) | Mean exit slip (ticks) | Live P&L, matched | Backtest P&L, matched | Difference |
|---|---|---|---|---|---|---|---|---|---|---|
| GuardedSmaCross | 9 | 9 | 8 | 1 | 1 | +0.50 | +0.50 | -64.00 | -60.00 | -4.00 |

This is followed by one row per matched trade and a list of all unmatched trades:

```
- LIVE ONLY: 2026-02-11 14:05:00 MNQ MAR26 long 1 at 21100.00 (no backtest trade within 120 s)
- BACKTEST ONLY (missed live): 2026-02-05 10:00:00 MNQ MAR26 long 1 at 21105.00
```

The full example is in [`examples/drift_example.md`](examples/drift_example.md).

### How to read it

- **Backtest only:** Trades the strategy should have taken and did not. These should be reviewed first.
- **Live only:** The live strategy acted on an input the backtest did not include, such as a different data feed, realtime-only code, or a manual
  trade attributed to the strategy.
- **Slippage:** Positive when the live fill was worse than the backtest price. A stable average should be added to the backtest as a cost. An
  increasing average indicates a problem.
- **P&L:** Gross, price only, on the quantity both sides traded. Commissions are in the log but not in the comparison.

### How it matches trades

Fills are combined per order and then paired first-in first-out into round trips for each strategy and instrument root. A close without an open,
or a position still open at the end of the log, is reported and excluded from the comparison. When a position was closed by hand or by an account
flatten, the manual fill is used as the strategy's exit and listed under "Log problems". Each live trade is matched to the backtest trade
with the nearest entry time within the tolerance and the same strategy, root and side. Backtest trades outside of the period covered by the live
log are ignored.

The report does not test for statistical significance, and differences over a few dozen trades are usually not significant.

## Tests

```bash
bash tests/run.sh
```

Includes nine unit tests of the report on synthetic fills, and 16 checks of the logger's file writer (crash safety, duplicates and header
changes) against a stub of the NinjaTrader API. Requires Python 3 and a .NET 8 SDK. These tests do not run in NinjaTrader. The
drill above was completed inside NinjaTrader 8.1.9.1 on December 30, 2026.

Released under the MIT License with no warranty. Not trading advice.
