# nt8-prop-tools

NinjaTrader runs each strategy separately, while a prop firm evaluates the account as a whole. When several automated strategies trade one
account, they can break the firm's rules together even when each one works as designed. This repository contains three tools for NinjaTrader 8
that check for this and for two related problems: live trades that do not match the backtest, and positions left open without a stop.

| Tool | What it does | What it is |
|---|---|---|
| [Prop Risk Guard](prop-risk-guard/) | Applies one set of account limits to every strategy that uses it, including a daily loss stop, a contract limit, a closing time and a check for opposite positions | A NinjaScript base class (`PropGuardStrategy`), added to the code of each strategy |
| [Exec Logger + Drift Report](exec-logger/) | Saves every fill to a file for each strategy and compares the fills to a backtest, in order to show missed trades, extra trades and slippage in ticks | A read-only NinjaTrader add-on plus a Python script |
| [Naked-Position Watchdog](naked-position-watchdog/) | Sends an alert when a position has no working stop, a strategy is switched off, or a position is still open near the close | A PowerShell script run by Task Scheduler, which requires a separate bridge add-on |

The tools do not depend on each other. Each folder has its own README with the problem, installation steps and a test drill.

## Common problems

- **Opposite positions:** One strategy is long while another is short in the same index, which many firms treat as hedging.
- **Too many contracts:** Each strategy is within its own size, but the combined position is over the account's limit.
- **Missing stop:** A connection drop cancels the stop and leaves the position open.
- **Late exit:** A position is held past the firm's required closing time.

NinjaTrader does not check for any of these across strategies.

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
