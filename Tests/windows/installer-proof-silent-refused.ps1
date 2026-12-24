# The part "silent-refused" (installer-proof-silent.ps1): what the service does not do, whoever asks. No app and no screen: the users' programs ask it.

$carol = New-ProofUser 'ptcarol'
& "$system32\icacls.exe" $shareDir /grant:r "$($carol.Name):(OI)(CI)RX" | Out-Null
$null = Invoke-Installer $OldVersion 0 @("/USER=$($alice.Name)")
Add-LocalGroupMember -Name $groupName -Member $carol.Name
foreach ($version in $OldVersion, $BetaVersion, $NewVersion) { Publish-Update $version }
$changed, $wrongKey = (Join-Path $shareDir 'changed.exe'), (Join-Path $shareDir 'other-key.update')
Copy-Item -LiteralPath $tampered -Destination $changed
Copy-Item -LiteralPath (Get-Statement $NewVersion $otherKey) -Destination $wrongKey
$statement, $installer = Get-Shared $NewVersion
$service = Get-ServiceId

function Assert-Untouched([string]$Version) {
    if ((Get-ServiceId) -ne $service) { throw 'The service was stopped.' }
    foreach ($left in $staged, $updateDir) { if (Test-Path -LiteralPath $left) { throw "$left is left." } }
    if (Get-LastUpdate) { throw "An update was written down: $(Get-LastUpdate)" }
    $null = Assert-Installed $Version
}

Step 'an ordinary user cannot send the service the codes of the setup' {
    # Bob is no member, and alice is one.
    Assert-ServiceClosed $bob
    Assert-ServiceClosed $alice
}
Step 'who may not ask, and a signature that is not ours' {
    "no member: $(Assert-Said (Invoke-Ask $bob @('update', $statement, $installer)) 'not_a_member*')"
    "with fewer rights than its user: $(Assert-Said (Invoke-Ask $alice @('update', $statement, $installer, '--restricted')) 'restricted_client*')"
    "another key: $(Assert-Said (Invoke-Ask $alice @('update', $wrongKey, $installer)) 'update_not_genuine')"
    "the installed version: $(Assert-Said (Invoke-Ask $alice (@('update') + (Get-Shared $OldVersion))) 'update_not_newer')"
    Assert-Untouched $OldVersion
}
Step 'other bytes than the signed ones, and two at once' {
    # Each of these is one of the five in an hour. A pipe that has too much in it can be gone before the answer is read.
    "one bit: $(Assert-Said (Invoke-Ask $alice @('update', $statement, $changed)) 'send_installer, update_not_genuine')"
    Assert-Untouched $OldVersion
    "something before it, so that the end is too much: $(Assert-Said (Invoke-Ask $alice @('update', $statement, $installer, '--before', 'x')) 'send_installer, update_not_genuine', 'send_installer, gone')"
    Assert-Untouched $OldVersion
    "too few, and left: $(Assert-Said (Invoke-Ask $alice @('update', $statement, $installer, '--bytes', '1000000')) 'send_installer, left')"
    Start-Sleep 2
    Assert-Untouched $OldVersion
    $said = Assert-Said (Invoke-Ask $alice @('update', $statement, $installer, '--bytes', '1000000', '--linger')) 'send_installer, gone, after *'
    if ($said -notmatch 'after (\d+) s' -or [int]$Matches[1] -lt 10 -or [int]$Matches[1] -gt 30) { throw "Too few, and silence: $said" }
    "too few, and silence: $said"
    Assert-Untouched $OldVersion
    $half = Join-Path $shareDir 'half'
    # She may not write there.
    & "$system32\icacls.exe" $shareDir /grant:r "$($alice.Name):(OI)(CI)M" | Out-Null
    $first = Start-As $alice $appStart @('ask', 'update', $statement, $changed, '--half', $half)
    for ($i = 0; $i -lt 300 -and !(Test-Path -LiteralPath "$half.half"); $i++) { Start-Sleep -Milliseconds 100 }
    if (!(Test-Path -LiteralPath "$half.half")) { throw 'The first one did not get to the middle.' }
    "while another one sends: $(Assert-Said (Invoke-Ask $carol @('update', $statement, $installer)) 'update_in_progress')"
    $null = New-Item -ItemType File -Path $half
    "that one: $(Assert-Said (Wait-Output $first) 'send_installer, update_not_genuine')"
    Assert-Untouched $OldVersion
}
Step 'more than five in an hour, for one user' {
    Assert-Said (Invoke-Ask $alice @('update', $statement, $installer)) 'update_later'
    Assert-Untouched $OldVersion
}
Step 'an older version' {
    # Carol still may. What comes after the signed bytes is not read, and never started.
    $said = Invoke-Ask $carol (@('update') + (Get-Shared $BetaVersion) + '--after', 'x')
    "something after it: $(Assert-Said $said 'send_installer, update_started', 'send_installer, gone')"
    Wait-Update $BetaVersion 0
    Assert-Installed $BetaVersion
    "older: $(Assert-Said (Invoke-Ask $carol (@('update') + (Get-Shared $OldVersion))) 'update_not_newer')"
    "the same: $(Assert-Said (Invoke-Ask $carol (@('update') + (Get-Shared $BetaVersion))) 'update_not_newer')"
    Assert-Installed $BetaVersion
}
Step 'the codes from an administrator: a connection keeps the service from stopping' {
    Connect-User $alice
    $tunnel, $id = (Get-Tunnel), (Get-ServiceId)
    # ERROR_BUSY
    $said = & $appStart ask code 128
    if ($said -ne '170') { throw "With a connection the service says $said." }
    Start-Sleep 3
    if ((Get-Tunnel) -ne $tunnel -or (Get-ServiceId) -ne $id) { throw 'The connection or the service has ended.' }
    "while somebody is connected: $(Assert-Said (Invoke-Ask $carol @('update', $statement, $installer)) 'in_use*')"
    "for the one who is: $(Assert-Said (Invoke-Ask $alice @('update', $statement, $installer)) 'already_connected*')"
    $null = Invoke-Client $alice @('disconnect')
    for ($i = 0; $i -lt 30 -and @(Get-Process -Name openvpn -ErrorAction SilentlyContinue).Count; $i++) { Start-Sleep 1 }
    $said = & $appStart ask code 128
    if ($said -ne '0') { throw "Without a connection the service says $said." }
    (Get-Service PassTunnel).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    'without one it stops'
}
Step 'a service that the setup has started connects nobody until it is told, or for two minutes' {
    foreach ($isTold in $true, $false) {
        & "$system32\sc.exe" start PassTunnel --wait-for-setup | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "The service did not start ($LASTEXITCODE)." }
        (Get-Service PassTunnel).WaitForStatus('Running', [TimeSpan]::FromSeconds(60))
        $clock = [Diagnostics.Stopwatch]::StartNew()
        Start-Sleep 3
        Assert-Reply (Invoke-Client $alice @('connect', $profilePath)) 'updating'
        if ($isTold) {
            $said = & $appStart ask code 129
            if ($said -ne '0') { throw "The code 129: $said." }
            Start-Sleep 1
            Connect-User $alice
        } else {
            do { Start-Sleep 5; $reply = Invoke-Client $alice @('connect', $profilePath) } while ($reply.code -ceq 'updating' -and $clock.Elapsed.TotalSeconds -lt 200)
            Assert-Reply $reply 'connected' '10.77.0.2/24, *'
            if ($clock.Elapsed.TotalSeconds -lt 100) { throw "It connected after $($clock.Elapsed.TotalSeconds.ToString('0')) s already." }
            "not told: connected after $($clock.Elapsed.TotalSeconds.ToString('0')) s"
        }
        $null = Invoke-Client $alice @('disconnect')
        Stop-ServiceAndWait PassTunnel
    }
    # As Windows does it, without a word.
    Start-Service PassTunnel
    Start-Sleep 3
    Connect-User $alice
    $null = Invoke-Client $alice @('disconnect')
    'started by Windows: connected at once'
}
