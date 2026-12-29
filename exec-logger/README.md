# Exec Logger + Drift Report

These two tools help you check whether your live account is trading the way the backtest said it would.

- **Exec Logger** is a NinjaTrader 8 add-on that saves every execution on the accounts you choose to a CSV file, with one file for each
  strategy. It only reads, so it can't affect your trading.
- **Drift Report** is a Python script that turns those fills into round-trip trades and matches them to a backtest trade list. It then
  shows you the missed trades, the extra trades and the slippage in ticks.

## The problem

Once a strategy is running live, there are a few common reasons why it might not match its backtest. It can miss trades that the
backtest took, because it was switched off, the data was delayed, or a filter behaved differently in realtime. It can also take
trades that the backtest did not, or it can get worse prices than the backtest assumed. NinjaTrader's Executions grid does have the
raw fills, but it doesn't save them to a permanent file for each strategy, it can lose history, and very few people are going to
compare it to a backtest by hand every week.

## Exec Logger

### What it writes

`Documents\NinjaTrader 8\ExecLogger\fills\<strategy>_<account>_execlog.csv`, with one row for each execution:

```
Instrument,Action,Quantity,Price,Time,ID,Order ID,E/X,Name,Commission,Account display name,Strategy,Logger session
MNQ MAR26,Buy,1,20990.25,2026-02-03 10:00:01.250,e2a,o2a,Entry,SMA,0.35,Sim101,GuardedSmaCross,S1
```

The first eleven columns are the same as in NinjaTrader's own Executions grid export. If an execution doesn't belong to a strategy, for
example because you placed or closed the order by hand, it goes to `manual_<account>_execlog.csv`.

### Leaving it running

- **It only reads:** It never places, changes or cancels an order, never closes a position, and never turns a strategy on or off.
- **Crashes and failed writes:** A row only counts as written once it is actually on disk. If a write fails, the row stays in memory and
  is retried every 30 seconds. It is also saved to `exec_logger.pending`, so that a restart does not lose it.
- **Duplicates:** NinjaTrader sends old fills again after a restart, so the logger only writes each execution ID once. If the same fill
  shows up under a new ID, it is only dropped when an earlier logger session already wrote it. Two identical partial fills in the
  same session are both kept. Anything that gets dropped is copied to `exec_logger_dropped.csv`.
- **Checking that it is running:** `exec_logger.heartbeat` is rewritten every 30 seconds, so a monitor can tell that the logger is still
  alive. It also prints one line in the Output window when writing starts to fail and another when it works again.
- **Choosing accounts:** It doesn't log anything until you name an account.

### Install

1. Copy `src/ExecLogger.cs` to `Documents\NinjaTrader 8\bin\Custom\AddOns\`.
2. In NinjaTrader: **New > NinjaScript Editor**, press **F5** to compile.
3. The first run creates `Documents\NinjaTrader 8\ExecLogger\exec_logger.txt`. Edit it:

   ```
   account=Sim101
   # optional: a shorter file name for a strategy
   map=MyVeryLongStrategyName=mvl
   ```

   Repeat the `account=` line if you want to log more accounts. Changes are picked up within 30 seconds, so you don't need to restart.
4. Check the Output window (**New > NinjaScript Output**) for a line starting `ExecLogger 1.3:`.

### Test drill

On a simulation account, place and close one manual 1-contract trade. Within a second, `fills\manual_<account>_execlog.csv` should have two
rows in it. Open the file in a text editor and not in Excel, because Excel locks the file, and new rows would then have to wait in
memory until you close it.

## Drift Report

### Run it

```bash
python3 drift_report/drift_report.py \
  --fills "C:/Users/you/Documents/NinjaTrader 8/ExecLogger/fills" \
  --backtest backtest_trades.csv \
  --out drift.md
```

It needs Python 3.9 or newer and only uses the standard library.

The backtest trade list can be either of these:

1. NinjaTrader's own export, from **Strategy Analyzer > Trades tab > right click > Export**.
2. A plain CSV with the columns `strategy, instrument, side, qty, entry_time, entry_price, exit_time, exit_price`.

| Option | Meaning |
|---|---|
| `--map live=backtest` | Pair names that differ between the log and the backtest. Repeatable. |
| `--tolerance 120` | Seconds within which a live entry and a backtest entry count as the same trade. |
| `--shift 1` | Hours to add to backtest times when the two clocks are in different time zones. |
| `--point-value MNQ=2`, `--tick MNQ=0.25` | Add or override contract specs. Common CME index, metal and energy futures are built in; check them against the exchange's specs. |

### What you get

You get a report in Markdown. This one was made from the synthetic files in [`examples/`](examples/), which have made-up prices and not
real market data:

| Strategy | Live trades | Backtest trades | Matched | Live only | Backtest only | Mean entry slip (ticks) | Mean exit slip (ticks) | Live P&L, matched | Backtest P&L, matched | Difference |
|---|---|---|---|---|---|---|---|---|---|---|
| GuardedSmaCross | 9 | 9 | 8 | 1 | 1 | +0.50 | +0.50 | -64.00 | -60.00 | -4.00 |

After that, it has one row for each matched trade and a list of all the unmatched ones:

```
- LIVE ONLY: 2026-02-11 14:05:00 MNQ MAR26 long 1 at 21100.00 (no backtest trade within 120 s)
- BACKTEST ONLY (missed live): 2026-02-05 10:00:00 MNQ MAR26 long 1 at 21105.00
```

You can see the full example in [`examples/drift_example.md`](examples/drift_example.md).

### How to read it

- **Backtest only:** I would look at these first, because each one is a trade that the strategy should have taken and didn't.
- **Live only:** This means the live strategy saw something that the backtest did not. It could be a different data feed, a part of the code
  that only runs in realtime, or a manual trade that was attributed to the strategy.
- **Slippage:** This is positive when the live fill was worse than the backtest price. If the average stays about the same over time, you can
  add it to your backtest as a cost. If it keeps growing, something is wrong.
- **P&L:** This is the gross result from price only, on the quantity that both sides traded. The log has the commissions, but the comparison
  does not include them.

### How it matches trades

The report combines the fills for each order, and then pairs them first-in first-out into round trips for each strategy and instrument root.
If there is a close without an open, or a position that is still open at the end of the log, it is reported and left out of the
comparison, because the script would otherwise have to guess. A live trade is matched to the backtest trade with the nearest entry
time within the tolerance, as long as the strategy, root and side are the same. Backtest trades outside of the period covered by the
live log are ignored.

The report does not test whether a difference is statistically significant, and with only a few dozen trades it usually won't be.

## Tests

```bash
bash tests/run.sh
```

There are five unit tests of the report on synthetic fills, and 16 checks of the logger's file writer (crash safety, duplicates and header
changes) against a stub of the NinjaTrader API. You need Python 3 and a .NET 8 SDK to run them. They do not compile the add-on in
NinjaTrader itself, so you should still do that and run the drill above.

This is released under the MIT License with no warranty, and it is not trading advice.
