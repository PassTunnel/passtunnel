# Dot-sourced by run-installer-proof.ps1: many connects, with everything both sides say.
$driver = $env:PROOF_DRIVER
$serviceLog = Join-Path $installDir 'state\service.log'
$openvpnLog = Join-Path $installDir 'state\openvpn.log'
if ($driver -eq 'older') { & "$PSScriptRoot/../install-openvpn.ps1" -Release 2.6.19 | Out-Host; Start-Sleep 10 }
Invoke-Installer $OldVersion 0 @("/USER=$($alice.Name)")
Write-Evidence "driver $((Get-Item "$system32\drivers\ovpn-dco.sys").VersionInfo.FileVersion) $((Get-FileHash "$system32\drivers\ovpn-dco.sys").Hash)"

[IO.File]::WriteAllText((Join-Path $proofRoot 'late_relay.py'), [IO.File]::ReadAllText("$PSScriptRoot/late_relay.py").Replace("`r`n", "`n"))
$relay = Start-Process wsl.exe -WorkingDirectory $proofRoot -ArgumentList "-d $distro -u root --exec python3 ./late_relay.py 11950 11940 2.5" -PassThru -RedirectStandardOutput (Join-Path $results 'relay.log') -RedirectStandardError (Join-Path $results 'relay.err')
$lateProfile = Join-Path $shareDir 'late.ovpn'
[IO.File]::WriteAllText($lateProfile, $text.Replace(' 11940', ' 11950'))

$offset = [double](Invoke-Linux date +%s.%N) - [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() / 1000
Write-Evidence "the server's clock is $($offset.ToString('0.000')) s ahead"
function Wait-Second([double]$Second) {
    $now = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() / 1000 + $offset
    $wait = ($Second - $now) % 30; if ($wait -lt 0) { $wait += 30 }
    Start-Sleep -Milliseconds ([int]($wait * 1000))
}
$tally = [ordered]@{}
function Try-Once([string]$Name, [string]$Path) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $reply = Invoke-Client $alice @('connect', $Path)
    $took = $clock.Elapsed.TotalSeconds
    $lines = @(Get-Content -LiteralPath $openvpnLog)
    "==== $Name $([DateTime]::UtcNow.ToString('HH:mm:ss.fff')) $($reply.code) $($reply.reason)" , $lines | Add-Content -LiteralPath (Join-Path $results 'client.log')
    $ids = @($lines | Select-String 'Initial packet from .*sid=(.*)$' | ForEach-Object { $_.Matches[0].Groups[1].Value })
    $lost = @($lines | Select-String 'Unroutable').Count
    if (!$tally.Contains($Name)) { $tally[$Name] = [ordered]@{ tries = 0; connected = 0; twoIds = 0; unroutable = 0; over2s = 0 } }
    $t = $tally[$Name]; $t.tries++
    if ($reply.code -eq 'connected') { $t.connected++ }
    if (@($ids | Select-Object -Unique).Count -gt 1) { $t.twoIds++ }
    if ($lost) { $t.unroutable++ }
    if ($took -gt 2.5) { $t.over2s++ }
    Write-Evidence "${Name}: $($reply.code) $($reply.reason) in $($took.ToString('0.0')) s, ids $($ids -join ' / '), $lost unroutable"
    if ($reply.code -eq 'connected') { $null = Invoke-Client $alice @('disconnect') }
}
function Try-All([string]$Service, [int]$Quick, [int]$Each) {
    foreach ($i in 1..$Quick) { Try-Once "$Service, gap $($i % 4) s" $profilePath; Start-Sleep ($i % 4) }
    foreach ($i in 1..$Each) { $null = & $client adapter PassTunnel deny; Start-Sleep 5; Wait-Second 27.2; Try-Once "$Service, after an adapter restart, at the boundary" $profilePath }
    foreach ($i in 1..$Each) { $null = & $client adapter PassTunnel deny; Start-Sleep 5; Wait-Second 10; Try-Once "$Service, after an adapter restart, mid slot" $profilePath }
    foreach ($i in 1..$Each) { Start-Sleep 5; Wait-Second 27.8; Try-Once "$Service, late answers, at the boundary" $lateProfile }
    foreach ($i in 1..$Each) { Start-Sleep 5; Wait-Second 10; Try-Once "$Service, late answers, mid slot" $lateProfile }
}
try {
    Try-All 'before' 60 6
    & dotnet publish "$PSScriptRoot/../../../windows/PassTunnel.Service/PassTunnel.Service.csproj" -c Release -p:RuntimeIdentifier=win-x64 -p:PassTunnelFramework=net10.0-windows --self-contained false --artifacts-path (Join-Path $proofRoot 'fixed') -o (Join-Path $proofRoot 'fixed-out') --nologo | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'The service was not built.' }
    Stop-Service PassTunnel
    foreach ($name in 'PassTunnel.Service.dll', 'PassTunnel.ServiceClient.dll') { [IO.File]::WriteAllBytes((Join-Path $installDir $name), [IO.File]::ReadAllBytes((Join-Path $proofRoot "fixed-out\$name"))) }
    Start-Service PassTunnel
    Try-All 'after' 60 6
} finally {
    foreach ($name in $tally.Keys) { Write-Evidence "SUM ${name}: $(($tally[$name].GetEnumerator() | ForEach-Object { "$($_.Key) $($_.Value)" }) -join ', ')" }
    Copy-Item -LiteralPath $serviceLog -Destination (Join-Path $results 'service.log')
    foreach ($file in 'openvpn.log', 'links') { & wsl.exe -d $distro -u root --exec cat "$linuxRoot/$file" | Set-Content -LiteralPath (Join-Path $results "full-$file.txt") }
    & wsl.exe -d $distro -u root --exec grep -E '\.119[45]0[ :]' "$linuxRoot/packets.log" | Set-Content -LiteralPath (Join-Path $results 'packets.txt')
    Remove-Item -LiteralPath $lateProfile -ErrorAction SilentlyContinue
    if (!$relay.HasExited) { $relay.Kill($true) }
}
