# nt8-prop-tools

Three small, independent tools for running automated NinjaTrader 8 strategies on futures prop-firm accounts without
breaking the account by accident.

| Tool | What it is | What it solves |
|---|---|---|
| [Prop Risk Guard](prop-risk-guard/) | A NinjaScript base class (`PropGuardStrategy`) | An account-level safety layer shared by every strategy on the account: daily loss stop, hedge guard, max contracts, flat-by time, holiday calendar, stale-data checks |
| [Exec Logger + Drift Report](exec-logger/) | A read-only NinjaTrader add-on plus a Python report | A crash-safe CSV of every fill per strategy, and a report that compares those fills with a backtest trade list: missed trades, extra trades, slippage in ticks |
| [Naked-Position Watchdog](naked-position-watchdog/) | A PowerShell script run by Task Scheduler | Catches what a strategy cannot protect itself from: a position with no working stop, a strategy that is switched off, a position left open near the close |

Each folder has its own README with the problem, the install steps and a test drill. You can use any one without the others.

## Why these exist

A prop evaluation is usually lost to an operational mistake, not to the strategy: two strategies holding opposite sides
of the same index (a hedging violation), a fourth strategy pushing the account over its contract limit, a connection
drop that cancels a stop and leaves the position open, a position carried past the firm's flat time. NinjaTrader checks
none of these across strategies. These tools do.

## Status

| | Checked how | Result |
|---|---|---|
| Prop Risk Guard | 165 behaviour checks and 50 settings-file checks against a NinjaTrader stub; 37 checks of the settings helper | pass in CI |
| Exec Logger | 16 writer checks (crash safety, de-duplication, file rollover) against a stub | pass in CI |
| Drift Report | 5 unit tests on synthetic fills | pass in CI |
| Watchdog | 21 scenario checks against a fake bridge folder | pass in CI |
| All C# files | Built once by hand against the assemblies of a NinjaTrader 8.1.9.1 installation, with the compiler settings of NinjaTrader's own project file (2026-12-28) | 0 errors, 0 warnings |

**Read this before you rely on any of it.** The C# in this repository is type-checked and tested in CI against a small
stub of the NinjaTrader API (`tests/NtStub.cs`), because NinjaTrader cannot run there. It has also been built once
against the real NinjaTrader 8.1.9.1 assemblies, outside the application, with no errors or warnings. That shows the
code matches the real API. It does not show how it behaves at run time: this packaged version has not yet been loaded
in NinjaTrader or run through its drills on a simulation account. The guard logic comes from code that has run on a
NinjaTrader 8 simulation account, but it has been renamed and generalised since. Compile it in your own NinjaTrader, run
the drill in each README on a simulation account, and only then put it near an account you care about.

## Requirements

- NinjaTrader 8 (8.1 or later recommended) on Windows.
- Python 3.9+ for the helper tools and the drift report (standard library only).
- Windows PowerShell 5.1 or PowerShell 7 for the watchdog, plus the file-based NT8 bridge add-on it reads through
  (a separate project; see the watchdog README).
- To run the tests: a .NET 8 SDK, Python 3 and PowerShell 7.

## Run every check

```bash
scripts/check_all.sh
```

## What these tools are not

- Not trading advice, and no strategy with an edge is included. `GuardedSmaCross` is a wiring example.
- Not a substitute for your firm's own risk system. The guard does not model a trailing or end-of-day drawdown.
- Not affiliated with NinjaTrader or with any prop firm. Firm rules change; read your firm's current rules yourself.

Futures trading carries substantial risk of loss. This software is provided under the MIT License with no warranty; you
are responsible for every order your account sends.

## License

[MIT](LICENSE)
