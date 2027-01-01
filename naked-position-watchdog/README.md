# Naked-Position Watchdog

A scheduled PowerShell script that runs **outside** of NinjaTrader and monitors for conditions a strategy cannot detect on its own, such as an open
position without a working stop.

## The problem

A stop order only protects a position while the strategy is running and the order is working. This can fail in three ways:

1. **Connection drop.** NinjaTrader can cancel a strategy's working orders or disable the strategy when the connection is lost, while the position
   stays open at the broker with no stop and no strategy managing it (a "naked" position).
2. **Strategy switched off.** This can be caused by pressing Flatten (which switches off every strategy on the account), an error in the strategy,
   or a NinjaTrader restart. There is no notification, and the only sign is a day without trades.
3. **Position open into the close,** when the strategy that would have exited it is no longer running.

In each case the strategy itself has stopped, so the check must run as an independent process.

## What it does

| Mode | Schedule | Check |
|---|---|---|
| `Watch` | every minute | Checks that each watched strategy is Enabled and in state Realtime on the account, and that each open position has a working stop order on its exit side. |
| `PreOpen` | once before your session | Checks that every watched strategy is running, and sends one alert that lists the ones that are not. |
| `SessionEnd` | shortly before the close | Reports any position whose strategy is not running, or closes it if you have armed that. If the strategy is running, the position is left alone. |

Alerts are sent **once per change**. A strategy that is off for an hour generates one message when it goes down and one when it recovers.

### Alerts and automatic flattening

By default the watchdog only sends alerts and does not send any orders. It will send a request to flatten one instrument on the configured account
only if **both** of the following are true:

- `"onNaked": "flatten"` or `"onSessionEnd": "flatten"` is set in the config.
- There is a file named `ARMED_FLATTEN` next to the config.

Deleting the file disarms it immediately. `-NoAction` on the command line overrides both settings.

When armed, it does not act on an unknown account state. If the bridge does not answer, the account cannot be read, or the connection is not
reported as connected, it sends an alert ("NOT ACTING") and takes no action. An account that cannot be read is never treated as flat.

**Consider the risk before arming it.** An automatic flatten is a market order sent by a script without supervision. A position can also appear
unprotected for valid reasons, such as a strategy that exits by logic instead of a stop order, or a stop that is being replaced. The delay
(`nakedFlattenSeconds`) allows for the second case. Strategies that do not use a resting stop should be left on alerts only.

## Requirements

- Windows with NinjaTrader 8, and Windows PowerShell 5.1 or PowerShell 7.
- The **file-based NT8 bridge add-on by eman007** (the `cli-nt-bridge` project, MIT licensed), installed in NinjaTrader.
  It is a separate project, is not included here, and must be installed from its author. The watchdog was written for
  the file interface in v0.9.5 of the bridge.
- Optional: an alert endpoint that accepts an HTTP POST with the message as the body and a `Title` header
  (an [ntfy](https://ntfy.sh/) topic works as is).

### The bridge interface it uses

The watchdog can work with a different bridge that supports the interface below. It writes a JSON request to
`<bridgeDir>\trigger\<kind>_<id>.json` and waits for the answer in `<bridgeDir>\result\<kind>_<id>.json`.

| Request | Fields | Answer fields read |
|---|---|---|
| `strategies` | `dryRun: true` | `status`, `strategies[]`: `name`, `account`, `instrument`, `enabled`, `state` |
| `account` | `account` | `status`, `accounts[]`: `name`, `positions[]` (`instrument`, `marketPosition`, `quantity`, `avgPrice`), `workingOrders[]` (`instrument`, `type`, `action`) |
| `connections` | none | `status`, `connections[]`: `name`, `connected`, `status`, `inadvertentlyDropped` |
| `flatten` (armed only) | `account`, `instrument` | logged as returned |
| `strategies` (re-enable only) | `enable: <name>` | `status` |

It also expects the bridge to rewrite `<bridgeDir>\result\heartbeat.json` at least once a minute.

## Install

1. Copy this folder anywhere on the trading PC, for example `C:\Tools\naked-position-watchdog`.
2. Copy `watchdog.config.example.json` to `watchdog.config.json` and edit it:

   | Key | Meaning |
   |---|---|
   | `account` | The account name exactly as NinjaTrader shows it. Start with a simulation account. |
   | `strategies` | Strategy names to watch. An empty list includes every strategy the grid shows on the account. |
   | `connectionName` | The NinjaTrader connection that carries the account. If empty, the connection check is skipped. Required before arming a flatten, so that a dropped connection is treated as an unknown state. |
   | `alertUrl` | Where alerts are POSTed. If empty, alerts only go to the log. Keep this URL private. |
   | `nakedAlertSeconds` | How long a position may be without a stop before the alert (default 60). |
   | `nakedFlattenSeconds` | How long before the armed backstop acts (default 120). |
   | `onNaked`, `onSessionEnd` | `alert` (default) or `flatten`. |
   | `reenableWhenFlat` | If `true`, a watched strategy that is off is switched back on when the account is flat with no working orders. Limited to one per run, and once per strategy every 10 minutes. A file named `PAUSE_REENABLE` next to the config suspends this. |
   | `timeZone`, `watchWindow` | When `Watch` is active. Default Sunday 18:00 to Friday 17:00 Eastern (the CME Globex week). |
   | `ninjaTraderDir`, `bridgeDir`, `stateDir` | Optional path overrides. |

3. Complete a dry run with NinjaTrader and the bridge running:

   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File watchdog.ps1 -Mode PreOpen -NoAlert -NoAction
   ```

   It prints what it found and writes `watchdog.log` next to the config.

4. Schedule it from a normal PowerShell window, adjusting the path and times to your setup:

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
   `ALERT (not sent, -NoAlert): Watchdog: <name> is not running`. Run it again and confirm that there
   is no second alert. Enable the strategy and run it once more to confirm one "Realtime again" line.
3. Place a manual 1-contract market order on the simulation account with no stop. Run `-Mode Watch -NoAlert -NoAction`
   twice, more than a minute apart. **Expected:** `position with no working stop seen` on the first run and an
   `UNPROTECTED position` alert on the second. Close the position by hand.
4. Before arming it, repeat step 3 with `"onNaked": "flatten"`, the `ARMED_FLATTEN` file present and without
   `-NoAction`, on the simulation account, and confirm that the position is closed after `nakedFlattenSeconds`.

## Files it writes

`watchdog.log` and `watchdog.state.json` in `stateDir` (default: next to the config), and request files in the bridge's
`trigger` folder. No other files are written.

## Tests

```powershell
pwsh -NoProfile -File tests/Test-Watchdog.ps1
```

Includes 26 scenario checks against a fake bridge folder, covering one alert per change, no action on an unknown state, no flatten unless armed, the
armed flatten, session end, and the re-enable conditions. These run in CI on PowerShell 7 and Windows PowerShell 5.1 and do not test a real NinjaTrader or the
real bridge. The drill above was completed with both on December 30, 2026.

## Limits

- It is limited to what the bridge reports. A position at the broker that NinjaTrader does not show cannot be detected.
- "Protected" means that there is a working stop order on the exit side of the same instrument on the account. The quantity and price of the stop are
  not checked.
- The check runs once a minute and is a backup, not a primary risk control. The longest delay between a stop disappearing and an armed flatten is
  about `nakedFlattenSeconds` plus one minute.
- It does not run if the PC or Windows is down.

Released under the MIT License with no warranty. Not trading advice. Not affiliated with NinjaTrader or with the author of the bridge.
