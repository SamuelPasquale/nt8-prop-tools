# Naked-Position Watchdog

A scheduled PowerShell check that runs **outside** NinjaTrader and watches for the states a strategy cannot protect
itself from.

## The problem

A strategy's stop order protects its position only while the strategy is alive and the order is working. Three ordinary
events break that:

1. **A connection drop.** NinjaTrader can cancel a strategy's working orders or disable the strategy when the connection
   is lost, while the position stays open at the broker. The position is now "naked": no stop, no owner.
2. **A strategy that is off.** Someone pressed Flatten (which switches off every strategy on the account), a strategy hit
   an error, or NinjaTrader restarted and the strategy did not come back. Nothing tells you; the day just has no trades.
3. **A position left open into the close** because the strategy that would have exited it is no longer running.

Code inside the strategy cannot fix this, because in each case the strategy is the thing that stopped. The check has to
live outside.

## What it does

| Mode | Schedule | Check |
|---|---|---|
| `Watch` | every minute | Each watched strategy is Enabled and in state Realtime on the account. Each open position has a working stop order on its exit side. |
| `PreOpen` | once before your session | Every watched strategy is running, or one alert listing those that are not. |
| `SessionEnd` | shortly before the close | A position whose strategy is not running is reported (or closed, when armed). A position whose strategy is running is left to it. |

It alerts **once per change**. A strategy that is off for an hour is one message when it goes down and one when it is
back, not sixty.

### Alert-only by default

Out of the box the watchdog sends no order of any kind. It sends a flatten request for one instrument on the one
configured account only when **both** are true:

- `"onNaked": "flatten"` or `"onSessionEnd": "flatten"` is set in the config, **and**
- a file named `ARMED_FLATTEN` exists next to the config.

Delete the file to disarm immediately. `-NoAction` on the command line overrides both.

Even when armed, it never acts on an unknown state. If the bridge does not answer, the account cannot be read, or the
connection is not reported as connected, it alerts ("NOT ACTING") and sends nothing. An unreadable account is never
treated as flat.

**Understand the risk before arming it.** An automatic flatten is a market order sent by a script while you are not
looking. A position can look unprotected for legitimate reasons (a strategy that exits by logic instead of a stop order,
or a stop being replaced at that moment), which is why there is a delay (`nakedFlattenSeconds`). If your strategies do
not keep a resting stop, leave it on alert.

## Requirements

- Windows with NinjaTrader 8, and Windows PowerShell 5.1 or PowerShell 7.
- The **file-based NT8 bridge add-on by eman007** (the `cli-nt-bridge` project, MIT licensed), installed in NinjaTrader.
  It is a separate project and is not included or redistributed here; install it from its author. The watchdog was
  written against the bridge's v0.9.5 file interface.
- Optional: an alert endpoint that accepts an HTTP POST with the message as the body and a `Title` header
  (an [ntfy](https://ntfy.sh/) topic works as is).

### The bridge interface it uses

If you use a different bridge, this is all the watchdog needs. It writes a JSON request to
`<bridgeDir>\trigger\<kind>_<id>.json` and waits for `<bridgeDir>\result\<kind>_<id>.json`.

| Request | Fields | Answer fields read |
|---|---|---|
| `strategies` | `dryRun: true` | `status`, `strategies[]`: `name`, `account`, `instrument`, `enabled`, `state` |
| `account` | `account` | `status`, `accounts[]`: `name`, `positions[]` (`instrument`, `marketPosition`, `quantity`, `avgPrice`), `workingOrders[]` (`instrument`, `type`, `action`) |
| `connections` | none | `status`, `connections[]`: `name`, `connected`, `status`, `inadvertentlyDropped` |
| `flatten` (armed only) | `account`, `instrument` | logged as returned |
| `strategies` (re-enable only) | `enable: <name>` | `status` |

It also expects `<bridgeDir>\result\heartbeat.json` to be rewritten at least once a minute.

## Install

1. Copy this folder anywhere on the trading PC, for example `C:\Tools\naked-position-watchdog`.
2. Copy `watchdog.config.example.json` to `watchdog.config.json` and edit it:

   | Key | Meaning |
   |---|---|
   | `account` | The account name exactly as NinjaTrader shows it. Start with a simulation account. |
   | `strategies` | Strategy names to watch. Empty list = every strategy the grid shows on the account. |
   | `connectionName` | The NinjaTrader connection that carries the account. Empty = the connection check is skipped. Fine for alert-only; always set it before arming a flatten, so a dropped connection is recognised as an unknown state. |
   | `alertUrl` | Where alerts are POSTed. Empty = log only. Treat the URL as a secret. |
   | `nakedAlertSeconds` | How long a position may be without a stop before the alert (default 60). |
   | `nakedFlattenSeconds` | How long before the armed backstop acts (default 120). |
   | `onNaked`, `onSessionEnd` | `alert` (default) or `flatten`. |
   | `reenableWhenFlat` | `true` = switch a watched strategy back on when it is off and the account is flat with no working orders. One per run, at most once per strategy per 10 minutes. A file `PAUSE_REENABLE` next to the config suspends it. |
   | `timeZone`, `watchWindow` | When `Watch` is active. Default Sunday 18:00 to Friday 17:00 Eastern (the CME Globex week). |
   | `ninjaTraderDir`, `bridgeDir`, `stateDir` | Optional path overrides. |

3. Dry run, with NinjaTrader and the bridge running:

   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File watchdog.ps1 -Mode PreOpen -NoAlert -NoAction
   ```

   It prints what it found and writes `watchdog.log` next to the config.

4. Schedule it (run in a normal PowerShell window; adjust the path and times to your session):

   ```powershell
   $dir = 'C:\Tools\naked-position-watchdog'
   schtasks /Create /TN "NT8 Watchdog Watch"      /SC MINUTE /MO 1        /TR "wscript.exe `"$dir\run_hidden.vbs`" Watch"
   schtasks /Create /TN "NT8 Watchdog PreOpen"    /SC WEEKLY /D MON,TUE,WED,THU,FRI /ST 09:15 /TR "wscript.exe `"$dir\run_hidden.vbs`" PreOpen"
   schtasks /Create /TN "NT8 Watchdog SessionEnd" /SC WEEKLY /D MON,TUE,WED,THU,FRI /ST 16:40 /TR "wscript.exe `"$dir\run_hidden.vbs`" SessionEnd"
   ```

   `run_hidden.vbs` starts the script without a console window. Task times are in the PC's local time.

## Test drill (simulation account)

1. With a watched strategy enabled, run `-Mode PreOpen -NoAlert`. **Expected:** `OK: 1/1 strategies Enabled + Realtime`.
2. Disable the strategy in NinjaTrader and run `-Mode Watch -NoAlert`. **Expected:** one line
   `ALERT (not sent, -NoAlert): Watchdog: <name> is not running`. Run it again: no second alert. Enable the strategy and
   run again: one "Realtime again" line.
3. Place a manual 1-contract market order on the simulation account with no stop. Run `-Mode Watch -NoAlert -NoAction`
   twice, more than a minute apart. **Expected:** `position with no working stop seen` on the first run and an
   `UNPROTECTED position` alert on the second. Close the position by hand.
4. Only if you intend to arm it: repeat step 3 with `"onNaked": "flatten"`, the `ARMED_FLATTEN` file present and without
   `-NoAction`, on the simulation account, and confirm that the position is closed after `nakedFlattenSeconds`.

## Files it writes

`watchdog.log` and `watchdog.state.json` in `stateDir` (default: next to the config), and request files in the bridge's
`trigger` folder. Nothing else.

## Tests

```powershell
pwsh -NoProfile -File tests/Test-Watchdog.ps1
```

21 scenario checks against a fake bridge folder: alert once per change, unknown state never acts, not armed never
flattens, armed backstop, session end, re-enable rules. These run in CI on PowerShell 7 under Linux. They do not exercise
a real NinjaTrader or the real bridge; run the drill above for that.

## Limits

- It sees what the bridge reports. A position at the broker that NinjaTrader does not show is invisible to it.
- "Protected" means a working stop order on the exit side of the same instrument on the account. It does not check that
  the stop's quantity or price is sensible.
- A once-a-minute check is a backstop, not a risk system. The worst case between a stop disappearing and an armed
  flatten is about `nakedFlattenSeconds` plus one minute.
- If the PC or Windows itself is down, so is the watchdog.

MIT License, no warranty. Not trading advice. Not affiliated with NinjaTrader or with the bridge's author.
