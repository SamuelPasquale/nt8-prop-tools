# Prop Risk Guard

A base class for NinjaTrader 8 strategies that enforces one shared set of account-level limits across every guarded strategy on the account. Integration requires
deriving the strategy from `PropGuardStrategy` instead of `Strategy` and adding five calls.

## The problem

NinjaTrader manages each strategy independently, while a prop firm evaluates the account as a whole. Strategies that each operate as designed can
still breach the firm's limits collectively:

- Strategy A is long MNQ while strategy B sells ES. Many firms treat this as hedging and close the account.
- Each strategy is within its own size, but the combined position exceeds the firm's contract limit.
- One strategy incurs a large loss, and the others continue trading until the account exceeds the daily loss limit.
- A strategy holds a position past the firm's required flat time, or opens one on a half day with an early close.
- The data feed stalls, and a strategy acts on a bar that is several minutes old.

Prop Risk Guard shares state between all guarded strategies on an account and evaluates each of these conditions before an entry is submitted.

## What it does

| Protection | Setting | Behavior |
|---|---|---|
| Daily loss stop | `DailyLossStop` | Applies to the whole account and uses realized plus unrealized P&L. When it is reached, every guarded instance on the account cancels its entries, flattens (retrying until flat), and takes no entries until the next session. The smallest value on any instance is used. |
| Hedge guard | `HedgeGuard` | An entry opposite to an open position in the same product family (NQ/MNQ/ES/MES, GC/MGC) is skipped, so whichever strategy enters first gets the trade. If a resting entry becomes opposite to a new position, it is cancelled. |
| Max contracts | `MaxMinis`, `MaxMicros` | Limits the open plus working contracts on the whole account, counted in micro-equivalents (1 mini = 10 micros). Contracts are reserved before each entry, so two strategies cannot both take the last slot. |
| Flat-by time | `HardFlatTimeEt`, `FirmFlatTimeEt` | Closes the position at that time and takes no entries until the next session. `FirmFlatTimeEt` applies to the whole account, and the earliest value on any instance is used. |
| Soft stops | `SoftStopDollars`, `PortfolioLossCap` | Stops new entries once the account's P&L for the day falls below this. Open trades are left to their own exits. |
| Account whitelist | `AllowedAccounts` | Only allows realtime entries on the accounts you list. The default is `Sim101`. |
| Calendar guard | `CalendarGuard` | Blocks entries on CME/NYSE half days and holiday trading days, and closes positions 10 minutes before an early close. The calendar for 2024 to 2027 is built in. |
| Stale data | `StaleDataSeconds` | Refuses an entry that is based on a stale bar, and sends an Alert with the reason. |
| Settings file | `UseSettingsFile` | Optional. One text file to pause strategies, set the size for each account stage and store the firm's limits. It can only make a strategy more restrictive than its screen settings. |

All times are US Eastern. A "session" starts at `SessionStartEt` (18:00:00 by default), and every block lasts until the next session starts.

### What it does not do

- It never sends an entry order.
- It never adds, removes or moves a stop or a target.
- The only order it sends is the market exit `PG_Flat`, on a hard block (daily loss stop, flat-by time or early close).
- It does **not** enforce a trailing or end-of-day drawdown. Your firm's own risk system still applies, so `DailyLossStop` should be set within that
  limit.
- It only shares information between strategies in the same NinjaTrader process. Manual trades placed after the check, other platforms and other PCs
  are not included.

## Install

1. Copy `src/PropGuardShared.cs` and `src/PropGuardStrategy.cs` to
   `Documents\NinjaTrader 8\bin\Custom\Strategies\`.
2. Optional, recommended for the first run: copy `samples/GuardedSmaCross.cs` and `samples/PropGuardDrill.cs` to the
   same folder.
3. In NinjaTrader: **New > NinjaScript Editor**, then press **F5** to compile. The status bar should report no errors.
4. The guard's settings are in each strategy's parameter list, under the group **Prop Guard**.

## Adding it to your own strategy

A complete example is in `samples/GuardedSmaCross.cs` (about 100 lines). The five required calls are:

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

Requirements:

- `PgEntriesAllowed` reserves the contracts and `PgHedgeOk` reserves the side, so both must come directly before the entry call, with
  `PgHedgeOk` last.
- If you override `OnMarketData`, call `base.OnMarketData(e)` first. The once-a-second account checks depend on it.
- If you submit your own exit orders (unmanaged approach), override `PgCancelAllWorking()` and `PgFlattenPosition()`,
  and never place or move an exit limit while `PgBlockedNow()` is true.
- Size with `PgSizeMult()` and return the same quantity from `PgNextEntryQty()`, so that the contract limit uses
  the actual size.

To verify the integration from the command line (fails if any entry call is not behind both checks):

```bash
python3 tools/gate_check.py path/to/MyStrategy.cs
```

## Set it up for a prop account

Set these on **every** guarded strategy instance on the account. Account-wide settings use the strictest value on any instance:

| Setting | Example | Note |
|---|---|---|
| `AllowedAccounts` | `Sim101` | Exactly as NinjaTrader shows the account name. Keep it on a simulation account until the drill passes. |
| `DailyLossStop` | `1000` | In dollars. Set below your firm's daily limit to allow for slippage. |
| `FirmFlatTimeEt` | `164500` | HHmmss ET. Use your firm's current rule. |
| `MaxMinis` / `MaxMicros` | `10` / `100` | Your firm's contract limit. |
| `HedgeGuard` | `true` | Leave on. |
| `CalendarGuard` | `true` | Requires a yearly update (see below). |

Presets for specific firms are not included, since rules differ between firms and change often. Enter the values from your firm's current rules.

## Test drill (five minutes, simulation account)

1. Connect a simulation account with a live or playback data feed.
2. Add `PropGuardDrill` to a 1-minute MNQ (or MES) chart. Set `DrillAccount` and `AllowedAccounts` to the simulation
   account name. Enable it.
3. At the next bar close it sends one 1-contract market entry with a stop and a target. After `FlattenAfterSeconds` it
   triggers a hard block. **Expected:** one `PROPGUARD BLOCK: DrillFlatten` Alert, the stop and target are cancelled, the
   position is closed by an order named `PG_Flat`, and the account is flat.
4. Hedge check: start a second `PropGuardDrill` instance on MES with the opposite `DrillSide` while the first position is
   open. **Expected:** `PROPGUARD ENTRY SKIPPED ... hedge guard: ...` in the Output window and no second entry while the first position is
   open. Once it is closed, the second instance may enter.
5. Remove the drill instances.

The drill refuses to trade unless the account name starts with `Sim`, `DEMO` or `Playback`.

## Settings file (optional)

With `UseSettingsFile = true`, each strategy reads
`Documents\NinjaTrader 8\PropGuard\propguard_settings.txt` in realtime. See
[`config/propguard_settings.example.txt`](config/propguard_settings.example.txt).

- It holds the account's limits, the account stage (`evaluation`, `funded`, `after_payout`) and a size per stage for each
  strategy, plus `pause` switches.
- It can only tighten limits. A value looser than the screen setting is ignored and reported once
  (`PROPGUARD SETTINGS LOOSER THAN SCREEN`).
- If the file is missing, incomplete or invalid, strategies that use it take no new entries, and open trades keep their own exits. One Alert
  states the line and the reason.
- Every edit must raise `version` and keep the `end =` line, so that a partially saved file is not applied.

Edits should be made with the helper script, which applies the same validation as the strategy and replaces the file in one step:

```bash
python3 tools/propguard_settings_edit.py check
python3 tools/propguard_settings_edit.py publish --draft my_edit.txt --by yourname
```

## Alerts

All messages start with `PROPGUARD` and are written to the Output window and, in realtime, to NinjaTrader's log. Those that need a person, such as
a daily loss stop or a hedge breach, also open a pop-up. When a strategy is enabled, the Output window also lists `BLOCK` lines for the flat-by times of
historical days, which can be ignored.

| Alert | Meaning |
|---|---|
| `PROPGUARD BLOCK: <reason>` | Hard block: entries cancelled, position flattened, no entries until the next session. |
| `PROPGUARD HEDGE GUARD` | A resting entry was cancelled because an opposite position opened in the same product family. |
| `PROPGUARD HEDGE BREACH` | The strategy is in a position and an opposite one has been open for more than a second, for example from a manual trade. Nothing is closed automatically. |
| `PROPGUARD ENTRY SKIPPED` | The hedge guard, a soft limit, the contract limit or the account whitelist refused an entry; the reason follows. |
| `PROPGUARD STALE BAR` / `DATA LAG` | The decision bar or the tick stream is older than allowed. |
| `PROPGUARD LOSS READING HELD` | A loss reading within 3 seconds of a fill was not latched, because NinjaTrader can count a just-closed position twice for a moment. It is re-read. |
| `PROPGUARD LIMITS DISAGREE` | Running instances on one account have different account-wide values. The strictest applies. |
| `PROPGUARD RECONCILE` | The account does not hold the position the strategy believes it has. |
| `PROPGUARD SETTINGS ...` | The settings file was applied, rejected, or told a strategy to stand aside. |
| `PROPGUARD ROLL DUE` | Reminder from the settings file. Nothing is blocked. |

## Yearly maintenance

The exchange calendar is built into `PropGuardStrategy.cs` (`PgCalRows`) and covers 2024 to 2027. To add more years, run:

```bash
pip install pandas_market_calendars
python3 tools/gen_calendar.py
```

Then paste the rows into `PgCalRows` and recompile. Unscheduled closures are not included and
must be added with `extra_closed_days` / `extra_half_days` in the settings file.

## Tests

```bash
bash tests/run.sh
```

Requires a .NET 8 SDK and Python 3. The tests type-check `src/` and `samples/` against a stub of the NinjaTrader API (`tests/NtStub.cs`), and run
178 behavior checks, 50 settings-file checks and 37 checks of the Python helper against the same fixture files. This is **not** a NinjaTrader
compile. The drills were completed inside NinjaTrader 8.1.9.1 on December 30, 2026, as described in the [main README](../README.md#status).

## Known limits

- Limited to one NinjaTrader instance and to strategies that use the guard.
- Product families are index (NQ, MNQ, ES, MES) and metals (GC, MGC). More can be added with `hedge_family_add` in the settings file. Any other
  instrument is treated as its own family.
- The daily loss is based on NinjaTrader's realized plus unrealized P&L for the account and is checked about once a second while ticks arrive. In a
  fast market the loss can exceed the limit before the flatten fills.
- Trailing and end-of-day drawdowns are not modeled.

Released under the MIT License with no warranty. Not trading advice.
