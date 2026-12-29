# Prop Risk Guard

This is a base class for NinjaTrader 8 strategies. You derive your strategy from `PropGuardStrategy` instead of `Strategy` and add five
calls, and then every strategy on the account that uses it will follow the same set of account-level limits.

## The problem

NinjaTrader runs each strategy separately, but a prop firm looks at the account as a whole. Because of that, you can break a rule even
when each strategy is doing exactly what it is supposed to do:

- Strategy A is long MNQ while strategy B sells ES. Many firms count this as hedging and will close the account.
- Each strategy stays within its own size, but together they go over the firm's contract limit.
- One strategy has a bad morning, and the others keep trading until the account goes past the daily loss limit.
- A strategy holds a position past the firm's required flat time, or opens one on a half day when the market closes early.
- The data feed freezes, and a strategy acts on a bar that is already a few minutes old.

Prop Risk Guard keeps track of all the guarded strategies on an account in one shared place, and it checks for each of these before an
entry is sent.

## What it does

| Protection | Setting | Behavior |
|---|---|---|
| Daily loss stop | `DailyLossStop` | Applies to the whole account and uses realized plus unrealized P&L. When it is reached, every guarded instance on the account cancels its entries, flattens (and keeps trying until it is flat), and takes no entries until the next session. If the instances have different values, the smallest one is used. |
| Hedge guard | `HedgeGuard` | An entry opposite to an open position in the same product family (NQ/MNQ/ES/MES, GC/MGC) is skipped, so whichever strategy enters first gets the trade. If a resting entry becomes opposite to a new position, it is cancelled. |
| Max contracts | `MaxMinis`, `MaxMicros` | Limits the open plus working contracts on the whole account, counted in micro-equivalents (1 mini = 10 micros). Contracts are reserved before each entry, so two strategies can't both take the last slot. |
| Flat-by time | `HardFlatTimeEt`, `FirmFlatTimeEt` | Closes the position at that time and takes no entries until the next session. `FirmFlatTimeEt` applies to the whole account, and the earliest value on any instance is used. |
| Soft stops | `SoftStopDollars`, `PortfolioLossCap` | Stops new entries once the account's P&L for the day falls below this. Open trades are left to their own exits. |
| Account whitelist | `AllowedAccounts` | Only allows realtime entries on the accounts you list. The default is `Sim101`. |
| Calendar guard | `CalendarGuard` | Blocks entries on CME/NYSE half days and holiday trading days, and closes positions 10 minutes before an early close. The calendar for 2024 to 2027 is built in. |
| Stale data | `StaleDataSeconds` | Refuses an entry that is based on a stale bar, and sends an Alert with the reason. |
| Settings file | `UseSettingsFile` | Optional. You can use one text file to pause strategies, set the size for each account stage and store the firm's limits. It can only make a strategy more careful than its settings on screen. |

All times are US Eastern. A "session" starts at `SessionStartEt` (18:00:00 by default), and every block lasts until the next session starts.

### What it doesn't do

- It never sends an entry order.
- It never adds, removes or moves a stop or a target.
- The only order it can send is a market exit called `PG_Flat`, and it only does that on a hard block (the daily loss stop, the flat-by
  time or an early close).
- It does **not** enforce a trailing drawdown or an end-of-day drawdown. Your firm's own risk system still has the final say, so set
  `DailyLossStop` somewhere inside of that limit.
- It only shares information between strategies in the same NinjaTrader process. It won't know about manual trades placed after the
  check, other platforms, or a second PC.

## Install

1. Copy `src/PropGuardShared.cs` and `src/PropGuardStrategy.cs` to
   `Documents\NinjaTrader 8\bin\Custom\Strategies\`.
2. For the first run I would also recommend copying `samples/GuardedSmaCross.cs` and `samples/PropGuardDrill.cs` to the
   same folder.
3. In NinjaTrader: **New > NinjaScript Editor**, then press **F5** to compile. The status bar should report no errors.
4. You will find the guard's settings in each strategy's parameter list, under the group **Prop Guard**.

## Adding it to your own strategy

There is a complete example in `samples/GuardedSmaCross.cs`, which is about 100 lines. These are the five calls you need to add:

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

There are a few things to watch out for:

- `PgHedgeOk` must be the **last** gate before the entry call, because that is where the contracts get
  reserved.
- If you override `OnMarketData`, call `base.OnMarketData(e)` first. The account checks that run once a second depend on it.
- If you submit your own exit orders (unmanaged approach), override `PgCancelAllWorking()` and `PgFlattenPosition()`,
  and never place or move an exit limit while `PgBlockedNow()` is true.
- Size with `PgSizeMult()` and return the same quantity from `PgNextEntryQty()`, so that the contract limit is checked
  against the real size.

You can check your work from the command line. This will fail if any entry call is not behind both checks:

```bash
python3 tools/gate_check.py path/to/MyStrategy.cs
```

## Set it up for a prop account

Set these on **every** guarded strategy instance on the account. For the account-wide settings the strictest value is used, but an instance
where you left them empty doesn't add anything:

| Setting | Example | Note |
|---|---|---|
| `AllowedAccounts` | `Sim101` | Exactly as NinjaTrader shows the account name. Keep it on a simulation account until the drill passes. |
| `DailyLossStop` | `1000` | In dollars. Set it a bit inside of your firm's daily limit, so there is room for slippage. |
| `FirmFlatTimeEt` | `164500` | HHmmss ET. Use your firm's current rule. |
| `MaxMinis` / `MaxMicros` | `10` / `100` | Your firm's contract limit. |
| `HedgeGuard` | `true` | Leave on. |
| `CalendarGuard` | `true` | The calendar needs to be updated once a year (see below). |

Every firm has different rules, and they change them often. I left out presets for specific firms for that reason, so please read your
firm's current rules and enter the numbers yourself.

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
- It can only make the limits tighter. If a value in the file is looser than the one on screen, it is ignored and reported once
  (`PROPGUARD SETTINGS LOOSER THAN SCREEN`).
- If the file is missing, cut off or invalid, the strategies that use it won't take any new entries, and open trades keep their own
  exits. You will get one Alert with the line and the reason.
- Each time you edit it, you need to raise `version` and keep the `end =` line. This is how the guard knows that the file was saved
  completely.

I would recommend editing it through the helper script, which checks the same rules as the strategy and replaces the file in one step:

```bash
python3 tools/propguard_settings_edit.py check
python3 tools/propguard_settings_edit.py publish --draft my_edit.txt --by yourname
```

## Alerts

Every message starts with `PROPGUARD`, and you can see them in NinjaTrader's Alerts log and in the Output window.

| Alert | Meaning |
|---|---|
| `PROPGUARD BLOCK: <reason>` | Hard block: entries cancelled, position flattened, no entries until the next session. |
| `PROPGUARD HEDGE GUARD` | An opposite entry in the same product family was skipped or cancelled. |
| `PROPGUARD HEDGE BREACH` | There is an opposite position anyway, for example from a manual trade. You should look into this one. |
| `PROPGUARD ENTRY SKIPPED` | A soft limit or the contract cap refused an entry; the reason follows. |
| `PROPGUARD STALE BAR` / `DATA LAG` | The decision bar or the tick stream is older than allowed. |
| `PROPGUARD LOSS READING HELD` | A loss reading within 3 seconds of a fill was not latched, because NinjaTrader can count a just-closed position twice for a moment. It is re-read. |
| `PROPGUARD LIMITS DISAGREE` | Instances on one account have different account-wide values. The strictest applies. |
| `PROPGUARD RECONCILE` | The account does not hold the position the strategy believes it has. |
| `PROPGUARD SETTINGS ...` | The settings file was applied, rejected, or told a strategy to stand aside. |
| `PROPGUARD ROLL DUE` | A reminder from the settings file. It doesn't block anything. |

## Yearly maintenance

The exchange calendar is built into `PropGuardStrategy.cs` (`PgCalRows`) and covers 2024 to 2027. To add more years, run:

```bash
pip install pandas_market_calendars
python3 tools/gen_calendar.py
```

Then paste the rows into `PgCalRows` and recompile. The calendar won't have any unscheduled closures, so you
will need to add those with `extra_closed_days` / `extra_half_days` in the settings file.

## Tests

```bash
bash tests/run.sh
```

You need a .NET 8 SDK and Python 3 to run these. They type-check `src/` and `samples/` against a stub of the NinjaTrader API
(`tests/NtStub.cs`), and then run 165 behavior checks, 50 settings-file checks and 37 checks of the Python helper against the same
fixture files. This is **not** the same as compiling it in NinjaTrader, so please do that and run the drill before you use it for real.

## Known limits

- It only works inside of one NinjaTrader instance, and only for strategies that use the guard.
- The product families are index (NQ, MNQ, ES, MES) and metals (GC, MGC). You can add more with `hedge_family_add` in the settings file.
  Any other instrument is treated as its own family.
- The daily loss is based on NinjaTrader's realized plus unrealized P&L for the account. It is checked about once a second while ticks are
  coming in, so in a fast market you can go past the limit before the flatten fills.
- It has no model of a trailing or end-of-day drawdown.

This is released under the MIT License with no warranty, and it is not trading advice.
