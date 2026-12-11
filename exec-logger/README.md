# Exec Logger + Drift Report

Two parts that answer one question: **is the live account trading what the backtest says it should?**

- **Exec Logger** is a NinjaTrader 8 add-on that appends every execution on the accounts you name to a CSV file, one file
  per strategy. It is read-only toward trading.
- **Drift Report** is a Python script that pairs those fills into round-trip trades, matches them against a backtest
  trade list and reports missed trades, extra trades and slippage in ticks.

## The problem

A backtest is a claim about what a strategy would have done. Once the strategy runs live, three things can quietly break
that claim: the strategy misses trades the backtest takes (it was switched off, the data lagged, a filter behaved
differently in realtime), it takes trades the backtest does not, or it gets worse prices than the backtest assumed.
NinjaTrader's Executions grid has the raw fills, but it is not attributed per strategy in a durable file, it can lose
history, and comparing it with a backtest by hand does not happen every week.

## Exec Logger

### What it writes

`Documents\NinjaTrader 8\ExecLogger\fills\<strategy>_<account>_execlog.csv`, one row per execution:

```
Instrument,Action,Quantity,Price,Time,ID,Order ID,E/X,Name,Commission,Account display name,Strategy,Logger session
MNQ MAR26,Buy,1,20990.25,2026-02-03 10:00:01.250,e2a,o2a,Entry,SMA,0.35,Sim101,GuardedSmaCross,S1
```

The first eleven columns match NinjaTrader's own Executions grid export. Executions that belong to no strategy (an
order placed or closed by hand) go to `manual_<account>_execlog.csv`.

### What makes it safe to leave running

- **Read-only.** It places, changes and cancels no order, closes no position and switches no strategy on or off.
- **Crash-safe.** A row counts as written only after it is on disk. A failed write keeps the row in memory, retries every
  30 seconds, and is saved to `exec_logger.pending` so a restart does not lose it.
- **De-duplicated.** NinjaTrader re-raises old fills after a restart. The same execution ID is written once, and the same
  fill under a new ID is dropped only when an earlier logger session already wrote it. Two identical partial fills in
  one session are both kept. Dropped rows are copied to `exec_logger_dropped.csv`.
- **Observable.** `exec_logger.heartbeat` is rewritten every 30 seconds, so a monitor can tell the logger is alive. One
  Output line when writing starts failing, one when it works again.
- **Opt-in.** Nothing is logged until you name an account.

### Install

1. Copy `src/ExecLogger.cs` to `Documents\NinjaTrader 8\bin\Custom\AddOns\`.
2. In NinjaTrader: **New > NinjaScript Editor**, press **F5** to compile.
3. The first run creates `Documents\NinjaTrader 8\ExecLogger\exec_logger.txt`. Edit it:

   ```
   account=Sim101
   # optional: a shorter file name for a strategy
   map=MyVeryLongStrategyName=mvl
   ```

   Repeat the `account=` line for more accounts. The file is re-read within 30 seconds; no restart needed.
4. Check the Output window (**New > NinjaScript Output**) for a line starting `ExecLogger 1.3:`.

### Test drill

On a simulation account, place and close one manual 1-contract trade. Within a second,
`fills\manual_<account>_execlog.csv` has two rows. Open the file in a text editor, not Excel: Excel locks the file, and
rows then wait in memory until it is closed.

## Drift Report

### Run it

```bash
python3 drift_report/drift_report.py \
  --fills "C:/Users/you/Documents/NinjaTrader 8/ExecLogger/fills" \
  --backtest backtest_trades.csv \
  --out drift.md
```

Standard library only, Python 3.9+.

The backtest trade list is either:

1. NinjaTrader's own export: **Strategy Analyzer > Trades tab > right click > Export**, or
2. a plain CSV with the columns `strategy, instrument, side, qty, entry_time, entry_price, exit_time, exit_price`.

| Option | Meaning |
|---|---|
| `--map live=backtest` | Pair names that differ between the log and the backtest. Repeatable. |
| `--tolerance 120` | Seconds within which a live entry and a backtest entry count as the same trade. |
| `--shift 1` | Hours to add to backtest times when the two clocks are in different time zones. |
| `--point-value MNQ=2`, `--tick MNQ=0.25` | Add or override contract specs. Common CME index, metal and energy futures are built in; check them against the exchange's specs. |

### What you get

A Markdown report. This one is generated from the synthetic files in [`examples/`](examples/) (made-up prices, not market
data):

| Strategy | Live trades | Backtest trades | Matched | Live only | Backtest only | Mean entry slip (ticks) | Mean exit slip (ticks) | Live P&L, matched | Backtest P&L, matched | Difference |
|---|---|---|---|---|---|---|---|---|---|---|
| GuardedSmaCross | 9 | 9 | 8 | 1 | 1 | +0.50 | +0.50 | -64.00 | -60.00 | -4.00 |

followed by one row per matched trade and a list of every unmatched one:

```
- LIVE ONLY: 2026-02-11 14:05:00 MNQ MAR26 long 1 at 21100.00 (no backtest trade within 120 s)
- BACKTEST ONLY (missed live): 2026-02-05 10:00:00 MNQ MAR26 long 1 at 21105.00
```

Full example: [`examples/drift_example.md`](examples/drift_example.md).

### How to read it

- **Backtest only** is the line to chase first. Each one is a trade the strategy should have taken and did not.
- **Live only** means the live strategy saw something the backtest did not: a different data feed, a realtime-only code
  path, or a manual trade attributed to the strategy.
- **Slippage** is positive when the live fill was worse than the backtest price. A stable mean is a cost to put back into
  the backtest. A growing one is a problem.
- P&L is gross, price only, on the quantity both sides traded. Commissions are in the log but not in the comparison.

### Method and limits

Fills are merged per order, then paired first-in first-out into round trips per strategy and instrument root. A close
without an open, or a position still open at the end of the log, is reported and left out, never guessed. Matching is
nearest entry time within the tolerance, same strategy, root and side. Backtest trades outside the period the live log
covers are ignored. The report does not test whether a difference is statistically meaningful; with a few dozen trades
it usually is not.

## Tests

```bash
bash tests/run.sh
```

Five unit tests of the report on synthetic fills, and 16 checks of the logger's file writer (crash safety,
de-duplication, header change) against a stub of the NinjaTrader API. Needs Python 3 and a .NET 8 SDK. This is not a
NinjaTrader compile: compile the add-on in NinjaTrader and run the drill above.

MIT License, no warranty. Not trading advice.
