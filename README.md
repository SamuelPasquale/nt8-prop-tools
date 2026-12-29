# nt8-prop-tools

These are three small tools for people who run automated NinjaTrader 8 strategies on futures prop-firm accounts. Each one is meant to
prevent a specific kind of mistake that can cost you the account even when the strategy itself is fine.

| Tool | What it is | What it solves |
|---|---|---|
| [Prop Risk Guard](prop-risk-guard/) | A NinjaScript base class (`PropGuardStrategy`) | Gives every strategy on the account one shared set of limits: daily loss stop, hedge guard, max contracts, flat-by time, holiday calendar, stale-data checks |
| [Exec Logger + Drift Report](exec-logger/) | A read-only NinjaTrader add-on plus a Python report | Saves every fill to a CSV file for each strategy, and then compares those fills to a backtest to show missed trades, extra trades and slippage in ticks |
| [Naked-Position Watchdog](naked-position-watchdog/) | A PowerShell script run by Task Scheduler | Alerts you about things a strategy can't catch on its own: a position with no working stop, a strategy that is switched off, or a position left open near the close |

Each folder has its own README that explains the problem, how to install the tool, and how to test it. They don't depend on each other, so
you can use just one of them.

## Why I built these

You can lose a prop account to an operational mistake even if your strategy is good. For example, two strategies might hold opposite
sides of the same index, which many firms count as hedging. A fourth strategy might push the account over its contract limit, or a
connection drop might cancel a stop and leave the position open, or a position might be held past the firm's flat time. NinjaTrader
does not check for any of this across strategies, so I built these tools to do it.

## Status

| | Checked how | Result |
|---|---|---|
| Prop Risk Guard | 165 behavior checks and 50 settings-file checks against a NinjaTrader stub; 37 checks of the settings helper | pass in CI |
| Exec Logger | 16 writer checks (crash safety, de-duplication, file rollover) against a stub | pass in CI |
| Drift Report | 5 unit tests on synthetic fills | pass in CI |
| Watchdog | 21 scenario checks against a fake bridge folder | pass in CI |
| All C# files | Built once by hand against the assemblies of a NinjaTrader 8.1.9.1 installation, with the compiler settings of NinjaTrader's own project file (2026-12-28) | 0 errors, 0 warnings |

**Please read this before you rely on any of it.** NinjaTrader can't run in CI, so the C# code here is type-checked and tested against a
small stub of the NinjaTrader API (`tests/NtStub.cs`). I have also compiled it once against the real NinjaTrader 8.1.9.1 assemblies,
outside of the application, and there were no errors or warnings. That tells you the code matches the real API, but it does not tell
you how it behaves when it runs. This version has not been loaded in NinjaTrader yet, and I have not run its test drills on a
simulation account. The guard logic comes from code that has run on a NinjaTrader 8 simulation account, but I have renamed and
generalized it since then. Before you use any of this near an account you care about, compile it in your own NinjaTrader and run the
drill in each README on a simulation account.

## Requirements

- NinjaTrader 8 (8.1 or later recommended) on Windows.
- Python 3.9+ for the helper tools and the drift report. They only use the standard library.
- Windows PowerShell 5.1 or PowerShell 7 for the watchdog, plus the file-based NT8 bridge add-on that it reads
  from. The bridge is a separate project, and the watchdog README explains where it fits in.
- A .NET 8 SDK, Python 3 and PowerShell 7 if you want to run the tests.

## Running all of the checks

```bash
scripts/check_all.sh
```

## What to keep in mind

- This is not trading advice, and there is no strategy with an edge in here. `GuardedSmaCross` is only an example of how to connect a
  strategy to the guard.
- These tools do not replace your firm's own risk system. The guard does not model a trailing or end-of-day drawdown.
- I am not affiliated with NinjaTrader or with any prop firm. Firms change their rules, so please check your firm's current rules
  yourself.

Futures trading carries substantial risk of loss. This software is provided under the MIT License with no warranty, and you are
responsible for every order your account sends.

## License

[MIT](LICENSE)
