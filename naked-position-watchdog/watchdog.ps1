<#
.SYNOPSIS
  Naked-Position Watchdog for NinjaTrader 8. Part of nt8-prop-tools. MIT License. No warranty; not trading advice.

.DESCRIPTION
  A scheduled check that runs OUTSIDE NinjaTrader and looks for the states a strategy cannot protect itself from:
    * a position on the account with no working stop order (for example after a connection drop cancelled the stop,
      or the owning strategy was switched off while in a trade);
    * a strategy you expect to be running that is switched off, or enabled but not in state Realtime;
    * a position still open near the session close whose strategy is no longer running.
  It reads NinjaTrader through the file-based NT8 bridge add-on by eman007 (a separate MIT-licensed project that you
  install yourself; this script only writes request files and reads answers). It keeps the last state in a small JSON
  file and alerts once per change, so a problem that lasts an hour is one message, not sixty.

  By default it only ALERTS. It sends an order request (bridge "flatten" for one instrument on the one account named in
  the config) only when BOTH are true: "onNaked" or "onSessionEnd" is "flatten" in the config, AND a file named
  ARMED_FLATTEN exists next to the config. Delete that file to disarm at once. Run it on a simulation account first.

.PARAMETER Mode
  Watch       run every minute: strategy state watch, naked-position watch, optional flatten backstop, optional re-enable.
  PreOpen     run once before your session: every watched strategy is Enabled + Realtime on the account, or one alert.
  SessionEnd  run shortly before the close: a position whose strategy is not running is alerted (or closed, when armed).

.PARAMETER Config
  Path of the JSON config (default: watchdog.config.json next to this script). See watchdog.config.example.json.

.PARAMETER NoAlert
  Print and log only; send no alert. For a dry run.

.PARAMETER NoAction
  Never send an order request, whatever the config and the arm file say; report what would be done.

.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File watchdog.ps1 -Mode Watch -NoAlert -NoAction
#>
param(
    [ValidateSet('Watch', 'PreOpen', 'SessionEnd')][string]$Mode = 'Watch',
    [string]$Config,
    [switch]$NoAlert,
    [switch]$NoAction
)
$ErrorActionPreference = 'Stop'
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not $Config) { $Config = Join-Path $Here 'watchdog.config.json' }
if (-not (Test-Path $Config)) { Write-Error "Config not found: $Config (copy watchdog.config.example.json and edit it)"; exit 2 }
$Cfg = Get-Content $Config -Raw | ConvertFrom-Json
$CfgDir = Split-Path -Parent (Resolve-Path $Config)

function Get-Setting([string]$name, $default) { if ($null -ne $Cfg.PSObject.Properties[$name] -and $null -ne $Cfg.$name -and "$($Cfg.$name)" -ne '') { return $Cfg.$name } return $default }

$Account     = [string](Get-Setting 'account' '')
if (-not $Account) { Write-Error 'Config: "account" is required (the account name exactly as NinjaTrader shows it).'; exit 2 }
$Strategies  = @(Get-Setting 'strategies' @())           # names to watch; empty = every strategy the grid lists on the account
$Docs        = [Environment]::GetFolderPath('MyDocuments'); if (-not $Docs) { $Docs = $HOME }
$NtDir       = [string](Get-Setting 'ninjaTraderDir' (Join-Path $Docs 'NinjaTrader 8'))
$Bridge      = [string](Get-Setting 'bridgeDir' (Join-Path $NtDir 'NT8Bridge'))
$StateDir    = [string](Get-Setting 'stateDir' $CfgDir)
$Connection  = [string](Get-Setting 'connectionName' '')   # the NinjaTrader connection that carries the account's orders; '' = skip that check
$AlertUrl    = [string](Get-Setting 'alertUrl' '')         # an ntfy-style topic URL: the text is POSTed as the body
$NakedAlertSec   = [int](Get-Setting 'nakedAlertSeconds' 60)
$NakedFlattenSec = [int](Get-Setting 'nakedFlattenSeconds' 120)
$OnNaked      = [string](Get-Setting 'onNaked' 'alert')         # alert | flatten
$OnSessionEnd = [string](Get-Setting 'onSessionEnd' 'alert')    # alert | flatten
$Reenable     = [bool](Get-Setting 'reenableWhenFlat' $false)
$ReenableAfterSec = [int](Get-Setting 'reenableAfterSeconds' 180)
$TimeZoneId   = [string](Get-Setting 'timeZone' 'Eastern Standard Time')
$Window       = Get-Setting 'watchWindow' $null                  # { startDay, startHour, endDay, endHour } in $TimeZoneId; null = always

$LogFile  = Join-Path $StateDir 'watchdog.log'
$StateFile = Join-Path $StateDir 'watchdog.state.json'
$ArmFile  = Join-Path $CfgDir 'ARMED_FLATTEN'
$Tz       = [TimeZoneInfo]::FindSystemTimeZoneById($TimeZoneId)

function NowLocal { [TimeZoneInfo]::ConvertTimeFromUtc([DateTime]::UtcNow, $Tz) }
function Log([string]$m) { Add-Content -Path $LogFile -Value ("{0:yyyy-MM-dd HH:mm:ss}  [{1}] {2}" -f (NowLocal), $Mode, $m) -Encoding UTF8; Write-Host $m }   # Write-Host: Write-Output would add the line to the result of the calling function

function Send-Alert([string]$title, [string]$body) {
    if ($NoAlert) { Log "ALERT (not sent, -NoAlert): $title | $body"; return }
    if (-not $AlertUrl) { Log "ALERT (no alertUrl in the config): $title | $body"; return }
    try {
        Invoke-RestMethod -Method Post -Uri $AlertUrl -Body ([Text.Encoding]::UTF8.GetBytes($body)) -Headers @{ Title = $title; Priority = 'high'; Tags = 'warning' } -TimeoutSec 20 | Out-Null
        Log "ALERT sent: $title | $body"
    } catch { Log "ALERT FAILED ($($_.Exception.Message)): $title | $body" }
}

# ---- NT8 bridge: one request file in, one result file out. Returns $null when there is no answer in time. ----
function Invoke-Bridge([string]$kind, [hashtable]$fields = @{}, [int]$TimeoutSec = 60) {
    $id  = 'wd' + [DateTime]::UtcNow.ToString('yyyyMMddHHmmssfff') + (Get-Random -Maximum 999)
    $req = @{ id = $id; kind = $kind }
    foreach ($k in $fields.Keys) { $req[$k] = $fields[$k] }
    $tmp = Join-Path $Bridge "$id.tmp"
    $res = Join-Path (Join-Path $Bridge 'result') "${kind}_$id.json"
    Set-Content -Path $tmp -Value ($req | ConvertTo-Json -Compress) -Encoding ASCII
    Move-Item $tmp (Join-Path (Join-Path $Bridge 'trigger') "${kind}_$id.json")      # written whole, then moved: the bridge never reads half a file
    $until = (Get-Date).AddSeconds($TimeoutSec)
    while (-not (Test-Path $res)) { if ((Get-Date) -gt $until) { return $null }; Start-Sleep -Milliseconds 500 }
    Start-Sleep -Milliseconds 200
    return (Get-Content $res -Raw | ConvertFrom-Json)
}
function Get-Strategies {
    # Dry run: the bridge reads the Strategies grid and changes nothing.
    $hb = Join-Path (Join-Path $Bridge 'result') 'heartbeat.json'
    if (-not (Test-Path $hb) -or ((Get-Date) - (Get-Item $hb).LastWriteTime).TotalSeconds -gt 60) { return @{ error = 'bridge heartbeat older than 60 s (NinjaTrader down or the bridge add-on stopped)' } }
    $d = Invoke-Bridge 'strategies' @{ dryRun = $true } 60
    if (-not $d) { return @{ error = 'no bridge answer in 60 s' } }
    if ($d.status -ne 'ok' -or -not $d.strategies) { return @{ error = "bridge status '$($d.status)', strategy list empty" } }
    $list = @($d.strategies | Where-Object { $_.account -eq $Account -or $_.name -in $Strategies })
    return @{ list = $list }
}
function Get-Watched($list) { if ($Strategies.Count) { return $Strategies } return @($list | ForEach-Object { $_.name } | Select-Object -Unique) }
# The product of an instrument name without the micro prefix: MNQ MAR26 and NQ MAR26 both give NQ MAR26. A strategy that trades MNQ with an
# NQ data series can show either name in the strategy list.
function Get-Product([string]$instrument) { return $instrument -replace '^M(?=(NQ|ES|YM|GC|CL|HG)\b)', '' }
function Test-Up($s) { $s -and $s.enabled -and $s.state -eq 'Realtime' -and $s.account -eq $Account }
function Get-Account {
    # $null = could not read. An unreadable account is NEVER treated as flat.
    $r = Invoke-Bridge 'account' @{ account = $Account } 30
    if (-not $r -or $r.status -ne 'ok') { return $null }
    return ($r.accounts | Where-Object { $_.name -eq $Account } | Select-Object -First 1)
}
# Callers wrap this in @(): Windows PowerShell 5.1 gives a single returned object no .Count, so one position would read as none.
function Get-Positions($a) { @($a.positions | Where-Object { $_ -and $_.instrument }) }
function Test-Flat { $a = Get-Account; return ($null -ne $a -and @(Get-Positions $a).Count -eq 0) }
function Get-ConnState {
    # 'ok' only when the bridge answers, the named connection reads Connected and none is flagged as dropped.
    # Anything else is an unknown state: alert, never act.
    if (-not $Connection) { return 'ok' }
    $c = Invoke-Bridge 'connections' @{} 20
    if (-not $c -or $c.status -ne 'ok') { return 'connections unreadable (no bridge answer in 20 s)' }
    $mine = @($c.connections | Where-Object { $_.name -eq $Connection }) | Select-Object -First 1
    if (-not $mine -or -not $mine.connected) { return "$Connection is $(if ($mine) { $mine.status } else { 'missing' })" }
    $drop = @($c.connections | Where-Object { $_.inadvertentlyDropped } | ForEach-Object { $_.name })
    if ($drop.Count) { return "connection dropped: $($drop -join ', ')" }
    return 'ok'
}
function Test-Armed([string]$setting) { return (-not $NoAction -and $setting -eq 'flatten' -and (Test-Path $ArmFile)) }
function Invoke-Flatten([string]$instrument, [string]$why, [string]$setting) {
    # The ONLY order request in this file: bridge "flatten" for one instrument on the configured account.
    if (-not (Test-Armed $setting)) { Log "NOT ARMED: would flatten $Account $instrument ($why)"; return 'not armed' }
    Log "FLATTEN $Account $instrument ($why)"
    $r = Invoke-Bridge 'flatten' @{ account = $Account; instrument = $instrument } 60
    Log ("flatten result: " + $(if ($r) { $r | ConvertTo-Json -Depth 4 -Compress } else { 'no bridge answer in 60 s' }))
    Start-Sleep -Seconds 3
    $a = Get-Account
    if ($a -and @(Get-Positions $a | Where-Object { $_.instrument -eq $instrument }).Count -eq 0) { return 'closed' }
    return 'close FAILED'
}

# ------------------------------------------------------------------------------------------------- PreOpen
if ($Mode -eq 'PreOpen') {
    $r = Get-Strategies
    if ($r.error) { Send-Alert 'Watchdog pre-open check FAILED' "Could not read strategy states: $($r.error)."; exit 2 }
    $names = @(Get-Watched $r.list)
    $bad = @()
    foreach ($n in $names) {
        $s = $r.list | Where-Object { $_.name -eq $n } | Select-Object -First 1
        if (-not (Test-Up $s)) { $bad += if ($s) { "$n ($(if ($s.enabled) {'enabled'} else {'OFF'}), $($s.state), $($s.account))" } else { "$n (not in the grid)" } }
    }
    if ($bad.Count) { Send-Alert "Watchdog pre-open: $($names.Count - $bad.Count)/$($names.Count) running" ("Not running on ${Account}: " + ($bad -join '; ')); exit 1 }
    Log "OK: $($names.Count)/$($names.Count) strategies Enabled + Realtime on $Account"
    exit 0
}

# ---------------------------------------------------------------------------------------------- SessionEnd
if ($Mode -eq 'SessionEnd') {
    $a = Get-Account
    if ($null -eq $a) { Send-Alert 'Watchdog session-end check FAILED' "Could not read $Account positions before the close. Check by hand for a position whose strategy is off."; exit 2 }
    $pos = @(Get-Positions $a)
    if (-not $pos.Count) { Log "OK: $Account flat"; exit 0 }
    $r = Get-Strategies
    $acted = @(); $kept = @()
    foreach ($p in $pos) {
        $what = "$($p.instrument) $($p.marketPosition) $($p.quantity) @ $($p.avgPrice)"
        if ($r.error) { $off = @("strategy list unreadable: $($r.error)") }
        else {
            $names = @(Get-Watched $r.list)
            $mine = @($r.list | Where-Object { $_.name -in $names -and $_.instrument -eq $p.instrument })
            # Only without an exact match: a strategy that is listed under the related contract.
            if (-not $mine.Count) { $mine = @($r.list | Where-Object { $_.name -in $names -and (Get-Product $_.instrument) -eq (Get-Product $p.instrument) }) }
            $off  = @($mine | Where-Object { -not (Test-Up $_) } | ForEach-Object { "$($_.name) ($(if ($_.enabled) {'enabled'} else {'OFF'}) $($_.state))" })
            if (-not $mine.Count) { $off = @("no watched strategy trades $($p.instrument)") }
        }
        if (-not $off.Count) { $kept += "$what (its strategies are Enabled + Realtime: left to them)"; continue }
        $res = Invoke-Flatten $p.instrument "session end, owner may be off: $($off -join ', ')" $OnSessionEnd
        $acted += "$what -> $res, because: $($off -join ', ')"
    }
    if ($kept.Count) { Log ("kept: " + ($kept -join ' | ')) }
    if ($acted.Count) { Send-Alert "Watchdog session end: $($acted.Count) position(s) without a running strategy on $Account" ($acted -join ' | '); exit 1 }
    exit 0
}

# --------------------------------------------------------------------------------------------------- Watch
$watch = @{}
if (Test-Path $StateFile) {
    $st = Get-Content $StateFile -Raw | ConvertFrom-Json
    if ($st -and $st.watch) { $st.watch.PSObject.Properties | ForEach-Object { $watch[$_.Name] = $_.Value } }
}
function Set-Watch([string]$key, [string]$value, [string]$downTitle, [string]$downBody, [string]$upTitle) {
    # Alerts once per change: down -> one alert, back up -> one "OK again" note (when $upTitle is given).
    $prev = if ($watch.ContainsKey($key)) { [string]$watch[$key] } else { 'up' }
    if ($value -ne $prev) {
        if ($value -ne 'up') { Send-Alert $downTitle $downBody } elseif ($upTitle) { Send-Alert $upTitle "$key is back to normal (was: $prev)." }
        Log "watch $key : '$prev' -> '$value'"
    }
    $watch[$key] = $value
}
function Save-State { [pscustomobject]@{ watch = [pscustomobject]$watch } | ConvertTo-Json -Depth 6 | Set-Content $StateFile -Encoding UTF8 }

$nowUtc = [DateTime]::UtcNow
$nowLocal = NowLocal
$inWindow = $true
if ($Window) {
    # minutes since Sunday 00:00, in the configured time zone
    $m  = ([int]$nowLocal.DayOfWeek) * 1440 + $nowLocal.Hour * 60 + $nowLocal.Minute
    $s  = ([int][DayOfWeek]$Window.startDay) * 1440 + [int]$Window.startHour * 60
    $e  = ([int][DayOfWeek]$Window.endDay) * 1440 + [int]$Window.endHour * 60
    $inWindow = if ($s -le $e) { $m -ge $s -and $m -lt $e } else { $m -ge $s -or $m -lt $e }
}
if (-not $inWindow) { Save-State; exit 0 }

# 1. Strategy state watch
$r = Get-Strategies
if ($r.error) {
    Set-Watch 'bridge' "error: $($r.error)" 'Watchdog: strategy states unreadable' "Could not read the strategy grid: $($r.error)." 'Watchdog: strategy states readable again'
} else {
    Set-Watch 'bridge' 'up' '' '' 'Watchdog: strategy states readable again'
    foreach ($n in (Get-Watched $r.list)) {
        $s = $r.list | Where-Object { $_.name -eq $n } | Select-Object -First 1
        $v = if (Test-Up $s) { 'up' } elseif ($s) { "$(if ($s.enabled) {'enabled'} else {'OFF'}) $($s.state) $($s.account)" } else { 'not in grid' }
        # only the up/down flip is a change: a re-enable passing through Historical is not a second alert
        $prev = if ($watch.ContainsKey("strat:$n")) { [string]$watch["strat:$n"] } else { 'up' }
        if ($v -ne 'up' -and $prev -ne 'up') { $watch["strat:$n"] = $v; continue }
        Set-Watch "strat:$n" $v "Watchdog: $n is not running ($v)" "$n is $v (expected Enabled + Realtime on $Account)." "Watchdog: $n Realtime again"
    }
}

# 2. Naked-position watch: the account holds a position and no working stop on the exit side of that instrument.
$a = Get-Account
if ($null -eq $a) { Log 'account snapshot: no bridge answer'; Save-State; exit 0 }
$naked = @{}
foreach ($p in (Get-Positions $a)) {
    $exitSide = if ($p.marketPosition -eq 'Long') { '^Sell' } else { '^Buy' }
    $stops = @($a.workingOrders | Where-Object { $_ -and $_.instrument -eq $p.instrument -and $_.type -in 'StopMarket', 'StopLimit' -and $_.action -match $exitSide })
    if (-not $stops.Count) { $naked[$p.instrument] = "$($p.marketPosition) $($p.quantity) @ $($p.avgPrice)" }
}
$since = @{}
if ($watch.ContainsKey('nakedSince') -and $watch['nakedSince']) { $watch['nakedSince'].PSObject.Properties | ForEach-Object { $since[$_.Name] = [string]$_.Value } }
foreach ($i in @($since.Keys)) { if (-not $naked.ContainsKey($i)) { $since.Remove($i); Set-Watch "naked:$i" 'up' '' '' "Watchdog: $i position protected or flat again" } }
$conn = $null
foreach ($i in @($naked.Keys)) {
    if (-not $since.ContainsKey($i)) { $since[$i] = $nowUtc.ToString('o'); Log "position with no working stop seen: $i $($naked[$i])" }
    $age = [int]($nowUtc - ([DateTime]$since[$i]).ToUniversalTime()).TotalSeconds
    if ($age -ge $NakedAlertSec) {
        Set-Watch "naked:$i" "unprotected $($naked[$i])" "Watchdog: UNPROTECTED position $i" "$Account holds $i $($naked[$i]) with no working stop for $age s. Check the owning strategy; flatten by hand if it is orphaned." ''
    }
    if ($OnNaked -ne 'flatten' -or $age -lt $NakedFlattenSec -or $watch.ContainsKey("backstop:$i")) { continue }
    # Unknown state (bridge or connection not healthy): never act, alert once.
    if (-not $conn) { $conn = Get-ConnState }
    if ($conn -ne 'ok') {
        Set-Watch "noact:$i" "not acting: $conn" "Watchdog: unprotected $i, NOT ACTING" "$Account $i $($naked[$i]) has no stop for $age s, but NinjaTrader's state is unknown ($conn), so nothing was sent. Check by hand." ''
        continue
    }
    # Not armed: say so once, and leave the position open to the flatten if ARMED_FLATTEN is created later.
    $armed = Test-Armed $OnNaked
    if (-not $armed -and $watch.ContainsKey("unarmed:$i")) { continue }
    $res = Invoke-Flatten $i "no working stop for $age s" $OnNaked
    Send-Alert "Watchdog backstop: unprotected $i -> $res" "$Account $i $($naked[$i]) had no working stop for $age s. Flatten: $res.$(if ($res -ne 'closed') { ' Close it by hand.' })"
    $watch["$(if ($armed) { 'backstop' } else { 'unarmed' }):$i"] = $nowUtc.ToString('o')
}
foreach ($k in @($watch.Keys | Where-Object { $_ -like 'backstop:*' -or $_ -like 'unarmed:*' -or $_ -like 'noact:*' })) { if (-not $naked.ContainsKey($k.Substring($k.IndexOf(':') + 1))) { $watch.Remove($k) } }
$watch['nakedSince'] = [pscustomobject]$since

# 3. Optional: switch a watched strategy back on once the account is flat with no working orders (NinjaTrader's Flatten
#    switches off every strategy on the account). One per run, at most once per strategy per 10 minutes, never while the
#    state is unknown. A file PAUSE_REENABLE next to the config turns this off (for a deliberate switch-off).
$flatNow = @(Get-Positions $a).Count -eq 0 -and -not @($a.workingOrders | Where-Object { $_ -and $_.instrument }).Count
if ($Reenable -and -not $r.error -and $flatNow -and -not (Test-Path (Join-Path $CfgDir 'PAUSE_REENABLE'))) {
    foreach ($n in (Get-Watched $r.list)) {
        $s = $r.list | Where-Object { $_.name -eq $n } | Select-Object -First 1
        if (-not $s -or $s.account -ne $Account -or (Test-Up $s)) { $watch.Remove("down:$n"); continue }
        if ($s.enabled) { continue }                                   # enabled but not yet Realtime: loading, leave it
        if (-not $watch.ContainsKey("down:$n")) { $watch["down:$n"] = $nowUtc.ToString('o'); continue }
        if (($nowUtc - ([DateTime]$watch["down:$n"]).ToUniversalTime()).TotalSeconds -lt $ReenableAfterSec) { continue }
        if ($watch.ContainsKey("reen:$n") -and ($nowUtc - ([DateTime]$watch["reen:$n"]).ToUniversalTime()).TotalMinutes -lt 10) { continue }
        if ($NoAction) { Log "NO-ACTION: would re-enable $n (off, account flat)"; break }
        $cs = Get-ConnState
        if ($cs -ne 'ok') { Log "re-enable $n skipped: NinjaTrader state unknown ($cs)"; break }
        if (-not (Test-Flat)) { Log "re-enable $n skipped: account not flat on re-read"; break }
        $e = Invoke-Bridge 'strategies' @{ enable = $n } 60
        $watch["reen:$n"] = $nowUtc.ToString('o')
        Send-Alert "Watchdog: $n switched back on" "$n was off and $Account was flat with no working orders, so it was re-enabled ($(if ($e) { $e.status } else { 'no bridge answer' })). Put a file PAUSE_REENABLE next to the config to stop this."
        break   # one per run
    }
}
Save-State
