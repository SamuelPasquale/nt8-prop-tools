<#
  Tests for watchdog.ps1 against a FAKE bridge (a background job that answers request files from a scenario).
  No NinjaTrader, no orders. Run: pwsh -NoProfile -File tests/Test-Watchdog.ps1   (PowerShell 7; exit code 1 on any failure)
  The test itself needs PowerShell 7. -Shell powershell runs watchdog.ps1 under Windows PowerShell 5.1, which Task Scheduler uses.
#>
param([ValidateSet('pwsh', 'powershell')][string]$Shell = 'pwsh')
$ErrorActionPreference = 'Stop'
$Script = Join-Path (Split-Path -Parent $PSScriptRoot) 'watchdog.ps1'
$Root   = Join-Path ([IO.Path]::GetTempPath()) ('wdtest_' + [Guid]::NewGuid().ToString('N'))
$Bridge = Join-Path $Root 'NT8Bridge'
New-Item -ItemType Directory -Force -Path (Join-Path $Bridge 'trigger'), (Join-Path $Bridge 'result') | Out-Null
$ScenarioFile = Join-Path $Root 'scenario.json'
$Requests = Join-Path $Root 'requests.log'
$script:fails = 0; $script:checks = 0
function Check([bool]$ok, [string]$what) { $script:checks++; if (-not $ok) { $script:fails++; Write-Host "FAIL $what" } }

# The fake bridge: answers every request from scenario.json; a flatten empties the positions when flattenWorks is true.
$job = Start-ThreadJob -ArgumentList $Bridge, $ScenarioFile, $Requests -ScriptBlock {
    param($Bridge, $Scenario, $Requests)
    while ($true) {
        Set-Content (Join-Path $Bridge 'result/heartbeat.json') '{}'
        foreach ($f in Get-ChildItem (Join-Path $Bridge 'trigger') -Filter '*.json') {
            $req = Get-Content $f.FullName -Raw | ConvertFrom-Json
            Remove-Item $f.FullName
            Add-Content $Requests ($req | ConvertTo-Json -Compress)
            $sc = Get-Content $Scenario -Raw | ConvertFrom-Json
            $ans = switch ($req.kind) {
                'strategies'  { if ($req.enable) { @{ status = 'ok'; enabled = $req.enable } } else { @{ status = 'ok'; strategies = @($sc.strategies) } } }
                'account'     { @{ status = 'ok'; accounts = @(@{ name = $sc.account; positions = @($sc.positions); workingOrders = @($sc.workingOrders) }) } }
                'connections' { @{ status = 'ok'; connections = @($sc.connections) } }
                'flatten'     { if ($sc.flattenWorks) { $sc.positions = @(); $sc | ConvertTo-Json -Depth 6 | Set-Content $Scenario }; @{ status = 'ok' } }
            }
            $ans | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $Bridge "result/$($req.kind)_$($req.id).json")
        }
        Start-Sleep -Milliseconds 100
    }
}

function New-Case([hashtable]$cfg, [hashtable]$sc) {
    $dir = Join-Path $Root ('case_' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    $base = @{ account = 'Sim101'; strategies = @('Alpha', 'Beta'); bridgeDir = $Bridge; timeZone = 'UTC'; nakedAlertSeconds = 60; nakedFlattenSeconds = 120 }
    foreach ($k in $cfg.Keys) { $base[$k] = $cfg[$k] }
    $base | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $dir 'watchdog.config.json')
    Set-Scenario $sc
    if (Test-Path $Requests) { Remove-Item $Requests }
    return $dir
}
function Set-Scenario([hashtable]$s) {
    $up = @(@{ name = 'Alpha'; enabled = $true; state = 'Realtime'; account = 'Sim101'; instrument = 'MNQ MAR26' }, @{ name = 'Beta'; enabled = $true; state = 'Realtime'; account = 'Sim101'; instrument = 'MES MAR26' })
    $base = @{ account = 'Sim101'; strategies = $up; positions = @(); workingOrders = @(); connections = @(@{ name = 'Sim'; connected = $true; status = 'Connected'; inadvertentlyDropped = $false }); flattenWorks = $true }
    foreach ($k in $s.Keys) { $base[$k] = $s[$k] }
    $base | ConvertTo-Json -Depth 6 | Set-Content $ScenarioFile
}
function Run([string]$dir, [string]$mode, [switch]$NoAction) {
    $a = @('-NoProfile') + $(if ($Shell -eq 'powershell') { @('-ExecutionPolicy', 'Bypass') } else { @() }) + @('-File', $Script, '-Mode', $mode, '-Config', (Join-Path $dir 'watchdog.config.json'), '-NoAlert')
    if ($NoAction) { $a += '-NoAction' }
    $out = & $Shell @a 2>&1 | Out-String
    return @{ code = $LASTEXITCODE; out = $out }
}
function LogOf([string]$dir) { $p = Join-Path $dir 'watchdog.log'; if (Test-Path $p) { Get-Content $p -Raw } else { '' } }
function Age-Naked([string]$dir, [string]$instrument, [int]$sec) {
    $p = Join-Path $dir 'watchdog.state.json'; $st = Get-Content $p -Raw | ConvertFrom-Json
    $st.watch.nakedSince.$instrument = [DateTime]::UtcNow.AddSeconds(-$sec).ToString('o'); $st | ConvertTo-Json -Depth 6 | Set-Content $p
}
function Sent([string]$kind) { (Test-Path $Requests) -and [bool](Select-String -Path $Requests -Pattern ('"kind":"' + $kind + '"') -Quiet) }
$long = @(@{ instrument = 'MNQ MAR26'; marketPosition = 'Long'; quantity = 2; avgPrice = 21000.25 })
$stop = @(@{ instrument = 'MNQ MAR26'; type = 'StopMarket'; action = 'Sell'; state = 'Working'; name = 'Stop loss' })

try {
    # 1. all quiet
    $d = New-Case @{} @{}
    $r = Run $d 'Watch'
    Check ($r.code -eq 0 -and (LogOf $d) -notmatch 'ALERT') 'flat account, strategies running: no alert'

    # 2. protected position: no alert
    $d = New-Case @{} @{ positions = $long; workingOrders = $stop }
    $null = Run $d 'Watch'
    Check ((LogOf $d) -notmatch 'no working stop') 'a position with a working stop on the exit side is not flagged'

    # 3. a stop on the WRONG side does not count as protection
    $d = New-Case @{} @{ positions = $long; workingOrders = @(@{ instrument = 'MNQ MAR26'; type = 'StopMarket'; action = 'Buy'; state = 'Working'; name = 'Entry' }) }
    $null = Run $d 'Watch'
    Check ((LogOf $d) -match 'position with no working stop seen: MNQ MAR26') 'a buy stop does not protect a long position'

    # 4. naked position: seen at once, alerted after nakedAlertSeconds, once; alert-only never sends a flatten
    $d = New-Case @{ onNaked = 'alert' } @{ positions = $long }
    $null = Run $d 'Watch'
    Check ((LogOf $d) -match 'no working stop seen' -and (LogOf $d) -notmatch 'UNPROTECTED') 'first sighting is recorded, not alerted'
    Age-Naked $d 'MNQ MAR26' 200
    $null = Run $d 'Watch'; $null = Run $d 'Watch'
    Check (([regex]::Matches((LogOf $d), 'ALERT .*UNPROTECTED position MNQ MAR26')).Count -eq 1) 'one alert after 60 s, not repeated on the next run'
    Check (-not (Sent 'flatten')) 'onNaked = alert: no flatten request, however old'
    Set-Scenario @{ positions = $long; workingOrders = $stop }
    $null = Run $d 'Watch'
    Check ((LogOf $d) -match 'MNQ MAR26 position protected or flat again') 'one note when the stop is back'

    # 5. onNaked = flatten but NOT armed: nothing is sent
    $d = New-Case @{ onNaked = 'flatten' } @{ positions = $long }
    $null = Run $d 'Watch'; Age-Naked $d 'MNQ MAR26' 200; $null = Run $d 'Watch'
    Check ((LogOf $d) -match 'NOT ARMED: would flatten Sim101 MNQ MAR26' -and -not (Sent 'flatten')) 'flatten configured but no ARMED_FLATTEN file: no order request'
    $null = Run $d 'Watch'
    Check (([regex]::Matches((LogOf $d), 'ALERT .*backstop: unprotected MNQ MAR26 -> not armed')).Count -eq 1) 'not armed: one alert, not repeated'
    Set-Content (Join-Path $d 'ARMED_FLATTEN') 'armed later'
    $null = Run $d 'Watch'
    Check ((Sent 'flatten') -and (LogOf $d) -match 'ALERT .*backstop: unprotected MNQ MAR26 -> closed \|') 'armed while the position is already past the limit: flattened on the next run'
    $last = @((LogOf $d) -split "`n" | Where-Object { $_ -match 'ALERT .*backstop' })[-1]
    Check ($last -match 'closed' -and $last -notmatch 'by hand') 'a flatten that worked does not ask for a close by hand'

    # 6. armed: one flatten request for that instrument and account, then not again
    $d = New-Case @{ onNaked = 'flatten' } @{ positions = $long; flattenWorks = $false }
    Set-Content (Join-Path $d 'ARMED_FLATTEN') 'armed for the test'
    $null = Run $d 'Watch'; Age-Naked $d 'MNQ MAR26' 100; $null = Run $d 'Watch'
    Check (-not (Sent 'flatten')) 'armed, but younger than nakedFlattenSeconds: not yet'
    Age-Naked $d 'MNQ MAR26' 200; $null = Run $d 'Watch'; $null = Run $d 'Watch'
    $fl = @(Get-Content $Requests | Where-Object { $_ -match '"kind":"flatten"' })
    Check ($fl.Count -eq 1 -and $fl[0] -match '"account":"Sim101"' -and $fl[0] -match '"instrument":"MNQ MAR26"') 'armed and old enough: exactly one flatten request, for that account and instrument'
    Check ((LogOf $d) -match 'close FAILED') 'a flatten that leaves the position open is reported as failed'

    # 7. armed + -NoAction: nothing is sent
    $d = New-Case @{ onNaked = 'flatten' } @{ positions = $long }
    Set-Content (Join-Path $d 'ARMED_FLATTEN') 'armed'
    $null = Run $d 'Watch' -NoAction; Age-Naked $d 'MNQ MAR26' 200; $null = Run $d 'Watch' -NoAction
    Check (-not (Sent 'flatten')) '-NoAction wins over the arm file'

    # 8. unknown connection state: never act
    $d = New-Case @{ onNaked = 'flatten'; connectionName = 'Sim' } @{ positions = $long; connections = @(@{ name = 'Sim'; connected = $false; status = 'ConnectionLost'; inadvertentlyDropped = $true }) }
    Set-Content (Join-Path $d 'ARMED_FLATTEN') 'armed'
    $null = Run $d 'Watch'; Age-Naked $d 'MNQ MAR26' 200; $null = Run $d 'Watch'
    Check ((LogOf $d) -match 'NOT ACTING' -and -not (Sent 'flatten')) 'connection not healthy: alert, no order request'

    # 9. strategy down: one alert per flip
    $down = @(@{ name = 'Alpha'; enabled = $false; state = 'Terminated'; account = 'Sim101'; instrument = 'MNQ MAR26' }, @{ name = 'Beta'; enabled = $true; state = 'Realtime'; account = 'Sim101'; instrument = 'MES MAR26' })
    $d = New-Case @{} @{ strategies = $down }
    $null = Run $d 'Watch'; $null = Run $d 'Watch'
    Check (([regex]::Matches((LogOf $d), 'ALERT .*Alpha is not running')).Count -eq 1 -and (LogOf $d) -notmatch 'Beta is not running') 'a strategy that is off: one alert, not repeated'
    Set-Scenario @{}
    $null = Run $d 'Watch'
    Check ((LogOf $d) -match 'Alpha Realtime again') 'one note when it is back'

    # 10. PreOpen and SessionEnd exit codes
    $d = New-Case @{} @{ strategies = $down }
    Check ((Run $d 'PreOpen').code -eq 1 -and (LogOf $d) -match 'pre-open: 1/2 running') 'PreOpen: exit 1 and one alert when a strategy is off'
    $d = New-Case @{} @{}
    Check ((Run $d 'PreOpen').code -eq 0) 'PreOpen: exit 0 when all are Enabled + Realtime'
    $d = New-Case @{} @{ strategies = $down; positions = $long; workingOrders = $stop }
    $r = Run $d 'SessionEnd'
    Check ($r.code -eq 1 -and (LogOf $d) -match 'NOT ARMED: would flatten Sim101 MNQ MAR26 \(session end' -and -not (Sent 'flatten')) 'SessionEnd: a position whose strategy is off is alerted, not closed, by default'
    $d = New-Case @{} @{ positions = $long; workingOrders = $stop }
    Check ((Run $d 'SessionEnd').code -eq 0 -and (LogOf $d) -match 'left to them') 'SessionEnd: a position whose strategy is running is left alone'

    $nq = @(@{ name = 'Alpha'; enabled = $true; state = 'Realtime'; account = 'Sim101'; instrument = 'NQ MAR26' }, @{ name = 'Beta'; enabled = $true; state = 'Realtime'; account = 'Sim101'; instrument = 'MES MAR26' })
    $d = New-Case @{ onSessionEnd = 'flatten' } @{ strategies = $nq; positions = $long; workingOrders = $stop }
    Set-Content (Join-Path $d 'ARMED_FLATTEN') 'armed'
    Check ((Run $d 'SessionEnd').code -eq 0 -and -not (Sent 'flatten')) 'SessionEnd: the owner is found when the strategy list shows NQ for an MNQ strategy'

    $two = @(@{ name = 'Alpha'; enabled = $true; state = 'Realtime'; account = 'Sim101'; instrument = 'NQ MAR26' }, @{ name = 'Beta'; enabled = $false; state = 'Terminated'; account = 'Sim101'; instrument = 'MNQ MAR26' })
    $nqLong = @(@{ instrument = 'NQ MAR26'; marketPosition = 'Long'; quantity = 1; avgPrice = 21000.25 })
    $d = New-Case @{ onSessionEnd = 'flatten' } @{ strategies = $two; positions = $nqLong }
    Set-Content (Join-Path $d 'ARMED_FLATTEN') 'armed'
    Check ((Run $d 'SessionEnd').code -eq 0 -and -not (Sent 'flatten')) 'SessionEnd: a stopped MNQ strategy does not close the NQ position of a running NQ strategy'

    # 11. re-enable when flat (opt-in): off for long enough, account flat -> one enable request
    $d = New-Case @{ reenableWhenFlat = $true; reenableAfterSeconds = 0 } @{ strategies = $down }
    $null = Run $d 'Watch'; $null = Run $d 'Watch'
    Check ((Get-Content $Requests | Where-Object { $_ -match '"enable":"Alpha"' }).Count -eq 1) 'reenableWhenFlat: one enable request for the strategy that is off'
    $d = New-Case @{ reenableWhenFlat = $true; reenableAfterSeconds = 0 } @{ strategies = $down; positions = $long; workingOrders = $stop }
    $null = Run $d 'Watch'; $null = Run $d 'Watch'
    Check (-not (Test-Path $Requests) -or -not (Select-String -Path $Requests -Pattern '"enable"' -Quiet)) 'never re-enabled while the account holds a position'
}
finally {
    Stop-Job $job; Remove-Job $job -Force
    try { Remove-Item $Root -Recurse -Force } catch { }
}
Write-Host ("{0} {1}/{2} watchdog checks ($Shell)" -f $(if ($script:fails) { 'FAIL' } else { 'PASS' }), ($script:checks - $script:fails), $script:checks)
exit $(if ($script:fails) { 1 } else { 0 })
