# Naked-Position Watchdog

This is a PowerShell script that runs on a schedule **outside** of NinjaTrader. It checks for problems that a strategy can't catch on
its own, like a position that no longer has a stop.

## The problem

A stop order only protects your position while the strategy is running and the order is working. There are three fairly common ways
for that to go wrong:

1. **The connection drops.** NinjaTrader can cancel a strategy's working orders or disable the strategy when it loses the connection,
   while the position stays open at the broker. This is what people call a "naked" position, because it has no stop and there is
   no strategy managing it.
2. **The strategy is off.** Someone may have pressed Flatten (which switches off every strategy on the account), the strategy may have
   hit an error, or NinjaTrader may have restarted without turning it back on. Nothing tells you when this happens, so all you
   see is a day without trades.
3. **A position is still open going into the close,** because the strategy that was supposed to exit it is no longer running.

You can't fix any of this with code inside of the strategy, because in each case the strategy is the part that stopped working. That
is why this check runs separately.

## What it does

| Mode | Schedule | Check |
|---|---|---|
| `Watch` | every minute | Checks that each watched strategy is Enabled and in state Realtime on the account, and that each open position has a working stop order on its exit side. |
| `PreOpen` | once before your session | Checks that every watched strategy is running, and sends one alert that lists the ones that are not. |
| `SessionEnd` | shortly before the close | Reports any position whose strategy is not running, or closes it if you have armed that. If the strategy is running, the position is left alone. |

It only alerts you **once per change**. If a strategy is off for an hour, you get one message when it goes down and one when it comes
back, instead of sixty.

### Alerts and automatic flattening

By default the watchdog only sends alerts, and it will not send an order of any kind. It can send a request to flatten one instrument on
the one account you configured, but only if **both** of these are true:

- `"onNaked": "flatten"` or `"onSessionEnd": "flatten"` is set in the config.
- There is a file named `ARMED_FLATTEN` next to the config.

You can delete the file at any time to disarm it immediately. `-NoAction` on the command line overrides both settings.

Even when it is armed, it won't do anything if it isn't sure what state the account is in. If the bridge does not answer, the account
can't be read, or the connection is not reported as connected, it sends an alert that says "NOT ACTING" and leaves everything alone.
It never assumes that an account it can't read is flat.

**Please think about the risk before you arm it.** An automatic flatten is a market order that a script sends while you are not
watching. There are also good reasons why a position might look unprotected for a moment. Your strategy may exit by its own logic
instead of using a stop order, or it may be in the middle of replacing a stop. That is what the delay (`nakedFlattenSeconds`) is for.
If your strategies don't keep a resting stop in the market, you should leave this on alerts only.

## Requirements

- Windows with NinjaTrader 8, and Windows PowerShell 5.1 or PowerShell 7.
- The **file-based NT8 bridge add-on by eman007** (the `cli-nt-bridge` project, MIT licensed), installed in NinjaTrader.
  It is a separate project and I don't include it here, so you will need to get it from its author. I wrote the
  watchdog for the file interface in v0.9.5 of the bridge.
- Optionally, an alert endpoint that accepts an HTTP POST with the message as the body and a `Title` header
  (an [ntfy](https://ntfy.sh/) topic works as is).

### The bridge interface it uses

If you want to use a different bridge, this is everything the watchdog needs from it. The watchdog writes a JSON request to
`<bridgeDir>\trigger\<kind>_<id>.json` and then waits for the answer in `<bridgeDir>\result\<kind>_<id>.json`.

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
   | `strategies` | Strategy names to watch. An empty list means every strategy that the grid shows on the account. |
   | `connectionName` | The NinjaTrader connection that carries the account. If this is empty, the connection check is skipped. That is fine if you only want alerts, but you should always set it before arming a flatten, so that a dropped connection is treated as an unknown state. |
   | `alertUrl` | Where alerts are POSTed. If this is empty, alerts only go to the log. Keep this URL private. |
   | `nakedAlertSeconds` | How long a position may be without a stop before the alert (default 60). |
   | `nakedFlattenSeconds` | How long before the armed backstop acts (default 120). |
   | `onNaked`, `onSessionEnd` | `alert` (default) or `flatten`. |
   | `reenableWhenFlat` | If this is `true`, a watched strategy that is off gets switched back on, as long as the account is flat with no working orders. It does one per run, and each strategy at most once per 10 minutes. You can pause this by putting a file named `PAUSE_REENABLE` next to the config. |
   | `timeZone`, `watchWindow` | When `Watch` is active. Default Sunday 18:00 to Friday 17:00 Eastern (the CME Globex week). |
   | `ninjaTraderDir`, `bridgeDir`, `stateDir` | Optional path overrides. |

3. Do a dry run while NinjaTrader and the bridge are running:

   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File watchdog.ps1 -Mode PreOpen -NoAlert -NoAction
   ```

   It prints what it found and writes `watchdog.log` next to the config.

4. Schedule it from a normal PowerShell window. You will need to change the path and the times to match your setup:

   ```powershell
   $dir = 'C:\Tools\naked-position-watchdog'
   schtasks /Create /TN "NT8 Watchdog Watch"      /SC MINUTE /MO 1        /TR "wscript.exe `"$dir\run_hidden.vbs`" Watch"
   schtasks /Create /TN "NT8 Watchdog PreOpen"    /SC WEEKLY /D MON,TUE,WED,THU,FRI /ST 09:15 /TR "wscript.exe `"$dir\run_hidden.vbs`" PreOpen"
   schtasks /Create /TN "NT8 Watchdog SessionEnd" /SC WEEKLY /D MON,TUE,WED,THU,FRI /ST 16:40 /TR "wscript.exe `"$dir\run_hidden.vbs`" SessionEnd"
   ```

   `run_hidden.vbs` starts the script without a console window. The task times are in the PC's local time.

## Test drill (simulation account)

1. With a watched strategy enabled, run `-Mode PreOpen -NoAlert`. **Expected:** `OK: 1/1 strategies Enabled + Realtime`.
2. Disable the strategy in NinjaTrader and run `-Mode Watch -NoAlert`. **Expected:** one line
   `ALERT (not sent, -NoAlert): Watchdog: <name> is not running`. If you run it again, there should not be a second
   alert. Then enable the strategy and run it once more, and you should get one "Realtime again" line.
3. Place a manual 1-contract market order on the simulation account with no stop. Run `-Mode Watch -NoAlert -NoAction`
   twice, more than a minute apart. **Expected:** `position with no working stop seen` on the first run and an
   `UNPROTECTED position` alert on the second. Close the position by hand.
4. If you plan to arm it, repeat step 3 with `"onNaked": "flatten"`, the `ARMED_FLATTEN` file present and without
   `-NoAction`, on the simulation account, and confirm that the position is closed after `nakedFlattenSeconds`.

## Files it writes

`watchdog.log` and `watchdog.state.json` in `stateDir` (default: next to the config), and request files in the bridge's
`trigger` folder. It doesn't write anything else.

## Tests

```powershell
pwsh -NoProfile -File tests/Test-Watchdog.ps1
```

There are 21 scenario checks that run against a fake bridge folder. They cover alerting once per change, doing nothing when the state is
unknown, never flattening unless it is armed, the armed flatten itself, the session end, and the re-enable rules. They run in CI on
PowerShell 7 under Linux, so they don't test a real NinjaTrader or the real bridge. You need to run the drill above for that.

## Limits

- It only knows what the bridge reports. If there is a position at the broker that NinjaTrader doesn't show, the watchdog can't see it.
- "Protected" means that there is a working stop order on the exit side of the same instrument on the account. It does not check whether
  the quantity or the price of that stop makes sense.
- It only checks once a minute, so you should treat it as a backup and not as your main risk control. In the worst case, the time between
  a stop disappearing and an armed flatten is about `nakedFlattenSeconds` plus one minute.
- If the PC or Windows itself goes down, the watchdog goes down with it.

This is released under the MIT License with no warranty, and it is not trading advice. I am not affiliated with NinjaTrader or with the
author of the bridge.
