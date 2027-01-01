# nt8-prop-tools

NinjaTrader is a trading platform that supports automated strategies. It manages each strategy independently, while a prop firm enforces its
limits on the account as a whole. Several strategies can therefore breach a limit collectively, even when each one operates as designed.

This repository contains three open source tools for NinjaTrader 8 that address this and two related problems. They enforce shared limits across a
group of strategies, compare live execution with the backtest, and send an alert when a position is left open without a stop order.

| Tool | What it does | What it is |
|---|---|---|
| [Prop Risk Guard](prop-risk-guard/) | Enforces one set of account limits across every strategy that uses it, including a daily loss stop, a contract limit, a closing time and a check for opposing positions | A NinjaScript base class (`PropGuardStrategy`), added to the code of each strategy |
| [Exec Logger + Drift Report](exec-logger/) | Records every fill to a file for each strategy and reconciles the fills with a backtest to identify missed trades, extra trades and slippage in ticks | A read-only NinjaTrader add-on plus a Python script |
| [Naked-Position Watchdog](naked-position-watchdog/) | Sends an alert when a position has no working stop, a strategy is switched off, or a position is still open near the close | A PowerShell script run by Task Scheduler, which requires a separate bridge add-on |

The tools are independent of each other. Each folder has its own README with the problem, installation steps and a test drill.

## Common problems

- **Opposing positions:** One strategy is long while another is short in the same index, which many firms treat as hedging.
- **Excess contracts:** Each strategy is within its own size, but the combined position exceeds the account's limit.
- **Missing stop:** A connection drop cancels the stop and leaves the position open.
- **Late exit:** A position is held past the firm's required closing time.

NinjaTrader does not check for any of these across strategies.

## Status

The risk guard, logger and watchdog were run through their drills inside NinjaTrader 8.1.9.1 on December 30, 2026, on the Sim101 simulation
account with live data. The drills found seven problems that the tests outside of NinjaTrader had missed, and all of them have been corrected.

| | Inside NinjaTrader | Automated tests |
|---|---|---|
| Prop Risk Guard | Flatten, hedge guard, contract limit, account whitelist, settings file, closing time and daily loss stop all worked | 178 behavior checks, 50 settings-file checks and 37 checks of the settings helper |
| Exec Logger | Logged manual and strategy fills correctly, with no duplicates after a reload | 16 file writer checks |
| Watchdog | Alerts, armed flatten, session end, re-enable and the scheduled task all worked | 26 scenario checks on PowerShell 7 and Windows PowerShell 5.1 |
| Drift Report | Read the real log from the drills, compared to a constructed trade list | 9 unit tests |

- **Fixes checked again in NinjaTrader:** Four of the seven were tested again the same day, including the daily loss stop on the corrected version.
- **Fixes checked by automated tests only:** The drift report's handling of positions closed by hand, the `LIMITS DISAGREE` alert, and the
  watchdog's session-end check for strategies that use both NQ and MNQ.

NinjaTrader cannot run in CI, so the automated tests use a minimal stub of its API (`tests/NtStub.cs`). The drills were done on one PC and one
simulation account, so please complete the drill in each README on your own simulation account before using the tools on any account that matters.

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
