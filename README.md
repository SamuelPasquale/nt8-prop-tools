# nt8-prop-tools

Three independent tools for running automated NinjaTrader 8 strategies on futures prop firm accounts. Each one is designed to prevent or
detect a specific operational error that can cost the account.

| Tool | What it is | What it solves |
|---|---|---|
| [Prop Risk Guard](prop-risk-guard/) | A NinjaScript base class (`PropGuardStrategy`) | Gives every strategy on the account one shared set of limits: daily loss stop, hedge guard, max contracts, flat-by time, holiday calendar, stale-data checks |
| [Exec Logger + Drift Report](exec-logger/) | A read-only NinjaTrader add-on plus a Python report | Saves every fill to a CSV file for each strategy, and then compares those fills to a backtest to show missed trades, extra trades and slippage in ticks |
| [Naked-Position Watchdog](naked-position-watchdog/) | A PowerShell script run by Task Scheduler | Alerts on conditions a strategy cannot detect on its own: a position with no working stop, a strategy that is switched off, or a position left open near the close |

Each folder has its own README with the problem, installation steps and a test drill. The tools do not depend on each other.

## Purpose

A prop firm account can be lost to an operational error even when the strategy performs as expected. Common examples include two strategies holding
opposite sides of the same index (which many firms treat as hedging), an additional strategy pushing the account over its contract limit, a
connection drop that cancels a stop and leaves the position open, and a position held past the firm's flat time. NinjaTrader does not check
for any of these across strategies.

## Status

| | Checked how | Result |
|---|---|---|
| Prop Risk Guard | 165 behavior checks and 50 settings-file checks against a NinjaTrader stub; 37 checks of the settings helper | pass in CI |
| Exec Logger | 16 writer checks (crash safety, de-duplication, file rollover) against a stub | pass in CI |
| Drift Report | 5 unit tests on synthetic fills | pass in CI |
| Watchdog | 21 scenario checks against a fake bridge folder | pass in CI |
| All C# files | Built once by hand against the assemblies of a NinjaTrader 8.1.9.1 installation, with the compiler settings of NinjaTrader's own project file (2026-12-28) | 0 errors, 0 warnings |

**Please read before use.** NinjaTrader cannot run in CI, so the C# code is type-checked and tested against a small stub of the NinjaTrader
API (`tests/NtStub.cs`). It has also been compiled once against the real NinjaTrader 8.1.9.1 assemblies, outside of the application, with no
errors or warnings. This confirms that the code matches the real API but not how it behaves at runtime. This version has not been loaded in
NinjaTrader or run through its drills on a simulation account. The guard logic comes from code that has run on a NinjaTrader 8 simulation
account and has since been renamed and generalized. Compile it in your own NinjaTrader and complete the drill in each README on a simulation
account before using it on any account that matters.

## Requirements

- NinjaTrader 8 (8.1 or later recommended) on Windows.
- Python 3.9+ for the helper tools and the drift report (standard library only).
- Windows PowerShell 5.1 or PowerShell 7 for the watchdog, plus the file-based NT8 bridge add-on that it reads
  from. The bridge is a separate project, described in the watchdog README.
- .NET 8 SDK, Python 3 and PowerShell 7 to run the tests.

## Running all of the checks

```bash
scripts/check_all.sh
```

## Limitations

- Not trading advice. No strategy with an edge is included, and `GuardedSmaCross` is only an integration example.
- Not a replacement for your firm's own risk system. The guard does not model a trailing or end-of-day drawdown.
- Not affiliated with NinjaTrader or any prop firm. Firms change their rules often, so please confirm your firm's current rules.

Futures trading carries substantial risk of loss. This software is provided under the MIT License with no warranty, and you are responsible
for every order your account sends.

## License

[MIT](LICENSE)
