# Prop Risk Guard

A base class for NinjaTrader 8 strategies. Derive your strategy from `PropGuardStrategy` instead of `Strategy`, add five
calls, and every guarded strategy on the account shares one set of account-level limits.

## The problem

NinjaTrader runs each strategy in isolation. A prop firm judges the account as a whole. The gap between the two is where
evaluations are lost:

- Strategy A is long MNQ, strategy B sells ES. Many firms treat that as hedging and close the account.
- Each strategy is within its own size, but together they exceed the firm's contract limit.
- One strategy has a bad morning; the others keep trading until the account passes the daily loss limit.
- A strategy holds a position past the firm's required flat time, or opens one on a half-day session with an early close.
- The data feed stalls and a strategy acts on a bar that is minutes old.

Prop Risk Guard keeps shared, in-process state for all guarded strategy instances on an account and checks each of these
before an entry is sent.

## What it does

| Protection | Setting | Behaviour |
|---|---|---|
| Daily loss stop | `DailyLossStop` | Account-wide, on realized plus unrealized P&L. When reached, every guarded instance on the account cancels its entries, flattens (retrying until flat) and takes no entries until the next session. The smallest value on any instance applies to all. |
| Hedge guard | `HedgeGuard` | An entry opposite to an open position in the same product family (NQ/MNQ/ES/MES, GC/MGC) is skipped. A resting entry that becomes opposite is cancelled. First entry wins. |
| Max contracts | `MaxMinis`, `MaxMicros` | Account-wide cap on open plus working contracts, counted in micro-equivalents (1 mini = 10 micros), with reservations so two strategies cannot both take the last slot. |
| Flat-by time | `HardFlatTimeEt`, `FirmFlatTimeEt` | Flat, and no entries until the next session. `FirmFlatTimeEt` is account-wide: the earliest value on any instance applies to all. |
| Soft stops | `SoftStopDollars`, `PortfolioLossCap` | No new entries below an account day P&L. Open trades run to their own exits. |
| Account whitelist | `AllowedAccounts` | Realtime entries only on the accounts you list. Default `Sim101`. |
| Calendar guard | `CalendarGuard` | No entries on a CME/NYSE half day or holiday trading day, and flat 10 minutes before an early close. Calendar embedded for 2024 to 2027. |
| Stale data | `StaleDataSeconds` | An entry decided on a stale bar is refused, with the reason in an Alert. |
| Settings file | `UseSettingsFile` | Optional. One text file to pause strategies, set size by account stage and hold the firm's limits. It can only make a strategy more careful than its screen settings. |

All times are US Eastern. A "session" starts at `SessionStartEt` (default 18:00:00), and every block lasts until the next
session start.

### What it never does

- It never sends an entry order.
- It never adds, removes or moves a stop or a target.
- Its only order is the market exit `PG_Flat` on a hard block (daily loss stop, flat-by time, early close).
- It does **not** enforce a trailing drawdown or an end-of-day drawdown. Your firm's own risk system remains the limit
  that counts; set `DailyLossStop` inside it.
- It shares state only between strategies in the same NinjaTrader process. It knows nothing about manual trades placed
  after the check, other platforms, or a second PC.

## Install

1. Copy `src/PropGuardShared.cs` and `src/PropGuardStrategy.cs` to
   `Documents\NinjaTrader 8\bin\Custom\Strategies\`.
2. Optional, recommended for the first run: copy `samples/GuardedSmaCross.cs` and `samples/PropGuardDrill.cs` to the same
   folder.
3. In NinjaTrader: **New > NinjaScript Editor**, then press **F5** to compile. The status bar should report no errors.
4. The guard's settings appear in each strategy's parameter list under the group **Prop Guard**.

## Wire your own strategy

`samples/GuardedSmaCross.cs` is a complete example in about 100 lines. The five calls:

```csharp
public class MyStrategy : PropGuardStrategy            // was: Strategy
{
    protected override void OnStateChange()
    {
        if (State == State.Configure)        PgInit();          // 1
        else if (State == State.Terminated)  PgTerminated();    // 2
    }

    protected override int PgNextEntryQty() { return BaseQuantity * PgSizeMult(); }

    protected override void OnBarUpdate()
    {
        if (BarsInProgress != 0) return;
        DateTime et = PgToEt(Time[0]);
        PgOnBar(et);                                            // 3: first thing on every primary bar

        // ... your signal ...
        int side = goLong ? 1 : -1;
        // 4: both gates, in this order. Third argument of PgHedgeOk: true for a limit or stop entry.
        if (!PgEntriesAllowed(et) || !PgHedgeOk(side, false, et)) return;
        EnterLong(0, PgNextEntryQty(), "L");
    }

    protected override void OnOrderUpdate(Order order, double limitPrice, double stopPrice, int quantity, int filled,
        double averageFillPrice, OrderState orderState, DateTime time, ErrorCode error, string comment)
    {
        PgOnOrder(order, PgToEt(time));                         // 5
    }
}
```

Rules that matter:

- `PgHedgeOk` must be the **last** gate before the entry call, because it reserves the contract slots.
- If you override `OnMarketData`, call `base.OnMarketData(e)` first. The once-a-second account checks run from there.
- If you submit your own exit orders (unmanaged approach), override `PgCancelAllWorking()` and `PgFlattenPosition()`,
  and never place or move an exit limit while `PgBlockedNow()` is true.
- Size with `PgSizeMult()` and return the same quantity from `PgNextEntryQty()`, so the contract cap sees the real size.

Check the wiring from the command line. It fails when an entry call is not behind both gates:

```bash
python3 tools/gate_check.py path/to/MyStrategy.cs
```

## Set it up for a prop account

Set these on **every** guarded strategy instance on the account (the account-wide values take the strictest one, but an
instance that sets none contributes nothing):

| Setting | Example | Note |
|---|---|---|
| `AllowedAccounts` | `Sim101` | Exactly as NinjaTrader shows the account name. Keep it on a simulation account until the drill passes. |
| `DailyLossStop` | `1000` | Dollars. Set it inside your firm's daily limit, not at it. |
| `FirmFlatTimeEt` | `164500` | HHmmss ET. Use your firm's current rule. |
| `MaxMinis` / `MaxMicros` | `10` / `100` | Your firm's contract limit. |
| `HedgeGuard` | `true` | Leave on. |
| `CalendarGuard` | `true` | Regenerate the calendar yearly (below). |

Prop firm rules differ and change. This tool ships no firm presets on purpose: read your firm's current rule page and
enter the numbers yourself.

## Test drill (five minutes, simulation account)

1. Connect a simulation account with a live or playback data feed.
2. Add `PropGuardDrill` to a 1-minute MNQ (or MES) chart. Set `DrillAccount` and `AllowedAccounts` to the simulation
   account name. Enable it.
3. At the next bar close it sends one 1-contract market entry with a stop and a target. After `FlattenAfterSeconds` it
   triggers a hard block. **Expected:** one `PROPGUARD BLOCK: DrillFlatten` Alert, the stop and target are cancelled, the
   position is closed by an order named `PG_Flat`, and the account is flat.
4. Hedge check: start a second `PropGuardDrill` instance on MES with the opposite `DrillSide` while the first position is
   open. **Expected:** `PROPGUARD HEDGE GUARD` in the Alerts log and no second entry.
5. Remove the drill instances.

The drill refuses to trade unless the account name starts with `Sim`, `DEMO` or `Playback`.

## Settings file (optional)

With `UseSettingsFile = true`, each strategy reads
`Documents\NinjaTrader 8\PropGuard\propguard_settings.txt` in realtime. See
[`config/propguard_settings.example.txt`](config/propguard_settings.example.txt).

- It holds the account's limits, the account stage (`evaluation`, `funded`, `after_payout`) and a size per stage for each
  strategy, plus `pause` switches.
- It can only tighten. A file value looser than the screen value is ignored and reported once
  (`PROPGUARD SETTINGS LOOSER THAN SCREEN`).
- It fails closed. A missing, truncated or invalid file means no new entries on any strategy that uses it; open trades
  keep their own exits. One Alert names the line and the reason.
- Every edit must raise `version` and keep the `end =` line, so a half-saved file is never applied.

Edit it through the helper, which applies the same rules as the strategy and replaces the file in one step:

```bash
python3 tools/propguard_settings_edit.py check
python3 tools/propguard_settings_edit.py publish --draft my_edit.txt --by yourname
```

## Alerts

Every message starts with `PROPGUARD` and goes to NinjaTrader's Alerts log and the Output window.

| Alert | Meaning |
|---|---|
| `PROPGUARD BLOCK: <reason>` | Hard block: entries cancelled, position flattened, no entries until the next session. |
| `PROPGUARD HEDGE GUARD` | An opposite entry in the same product family was skipped or cancelled. |
| `PROPGUARD HEDGE BREACH` | An opposite position exists anyway (for example a manual trade). Investigate. |
| `PROPGUARD ENTRY SKIPPED` | A soft limit or the contract cap refused an entry; the reason follows. |
| `PROPGUARD STALE BAR` / `DATA LAG` | The decision bar or the tick stream is older than allowed. |
| `PROPGUARD LOSS READING HELD` | A loss reading within 3 seconds of a fill was not latched, because NinjaTrader can count a just-closed position twice for a moment. It is re-read. |
| `PROPGUARD LIMITS DISAGREE` | Instances on one account have different account-wide values. The strictest applies. |
| `PROPGUARD RECONCILE` | The account does not hold the position the strategy believes it has. |
| `PROPGUARD SETTINGS ...` | The settings file was applied, rejected, or told a strategy to stand aside. |
| `PROPGUARD ROLL DUE` | Reminder from the settings file. Nothing is blocked. |

## Yearly maintenance

The exchange calendar is embedded in `PropGuardStrategy.cs` (`PgCalRows`) and covers 2024 to 2027. To extend it:

```bash
pip install pandas_market_calendars
python3 tools/gen_calendar.py
```

Then paste the rows into `PgCalRows` and recompile. Unscheduled closures are not in any calendar; add them with
`extra_closed_days` / `extra_half_days` in the settings file.

## Tests

```bash
bash tests/run.sh
```

Needs a .NET 8 SDK and Python 3. It type-checks `src/` and `samples/` against a stub of the NinjaTrader API
(`tests/NtStub.cs`) and runs 165 behaviour checks, 50 settings-file checks and 37 checks of the Python helper against the
same fixture files. This is **not** a NinjaTrader compile: compile in NinjaTrader and run the drill before real use.

## Known limits

- In-process only: one NinjaTrader instance, guarded strategies only.
- Product families are index (NQ, MNQ, ES, MES) and metals (GC, MGC). Add roots with `hedge_family_add` in the settings
  file. Other instruments are each their own family.
- The daily loss reading is NinjaTrader's account realized plus unrealized P&L. It is checked about once a second while
  ticks arrive, so a fast move can overshoot the limit before the flatten fills.
- No trailing or end-of-day drawdown model.

Not trading advice. MIT License, no warranty.
