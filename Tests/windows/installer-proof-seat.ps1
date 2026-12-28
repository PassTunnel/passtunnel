# Users in front of a screen, for the parts of run-installer-proof.ps1 that have to see what a user sees. The runner has one desktop, which belongs to an
# administrator. So a standard user comes by Remote Desktop from the runner's own Linux, and "PassTunnel.App.Start seat" does things in that Windows session.

$seats = [System.Collections.Generic.List[object]]::new()
$remoteDesktop = $null

function Get-WindowsSession($User) {
    # It ends with 1 when it finds nobody, and sometimes when it does.
    $lines = @(& "$system32\query.exe" user $User.Name 2>$null)
    @($lines | ForEach-Object { if ($_ -match '^[ >]?\S+\s+(?:\S+\s+)?(\d+)\s+(?:Active|Disc)') { [int]$Matches[1] } })
}

function Open-RemoteDesktop {
    $terminalServer = 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server'
    $script:remoteDesktop = @{ Denied = (Get-ItemProperty $terminalServer).fDenyTSConnections; Rule = 'PassTunnelProofRemoteDesktop' }
    Set-ItemProperty $terminalServer fDenyTSConnections 0
    $null = New-NetFirewallRule -Name $remoteDesktop.Rule -DisplayName $remoteDesktop.Rule -Direction Inbound -Protocol TCP -LocalPort 3389 -RemoteAddress $serverAddress -Action Allow
    # Otherwise Windows can ask a new user for such choices, over the whole screen.
    $first = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\OOBE'
    $null = New-Item -Path $first -Force
    Set-ItemProperty $first DisablePrivacyExperience 1 -Type DWord
}

# Its folder: the proof writes, and the user may read, and write the answers.
function New-SeatFolder([string]$Name, [string]$Who) {
    $folder = Join-Path $toolDir "seat-$Name"
    $null = New-Item -ItemType Directory -Force -Path $folder
    & "$system32\icacls.exe" $folder /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' "${Who}:(OI)(CI)M" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'icacls failed.' }
    $folder
}

function Wait-Seat($Seat) {
    for ($i = 0; $i -lt 60; $i++) {
        if (Test-Path -LiteralPath (Join-Path $Seat.Folder 'ready')) {
            Start-Sleep 1
            $Seat.Session = [int](Get-Content -LiteralPath (Join-Path $Seat.Folder 'ready') -Raw)
            return
        }
        Start-Sleep 1
    }
    throw "The seat of $($Seat.Name) did not get ready."
}

# One user at a time: with the runner's own desktop that makes two, and Windows Server lets no third one in without a licence.
# The user must be in the groups already that the sign-in is to have.
function Open-Seat($User, [string]$Name) {
    if (!$remoteDesktop) { $null = Open-RemoteDesktop }
    $members = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-555').Translate([Security.Principal.NTAccount]).Value.Split('\')[-1]
    # Such a call has a result of its own, which would be one of this function.
    $null = ([ADSI]"WinNT://$env:COMPUTERNAME/$members,group").Add("WinNT://$env:COMPUTERNAME/$($User.Name),user")
    $seat = [pscustomobject]@{ Name = $Name; User = $User; Folder = (New-SeatFolder $Name $User.Name); Session = $null; Task = "PassTunnelProofSeat-$Name"; Viewer = $null; Process = $null; Number = 0 }
    $seats.Add($seat)
    $here = @(Get-NetIPAddress -InterfaceIndex @(Find-NetRoute -RemoteIPAddress $serverAddress)[0].InterfaceIndex -AddressFamily IPv4)[0].IPAddress
    # The password goes in by standard input, not on a command line or into a file. Without Kerberos, for which there is no server: to look for one takes half a minute.
    $lines = "/v:$here", "/u:$($User.Name)", "/d:$env:COMPUTERNAME", "/p:$([Net.NetworkCredential]::new('', $User.Password).Password)", '/cert:ignore', '/size:1280x900', '/auth-pkg-list:!kerberos,!u2u'
    # No double quotes: wsl.exe has rules of its own for them. The session stays when the line breaks, and the next sign-in gets the same one.
    $view = "IFS=`$'\n'; words=`$(tr -d '\r'); until [ `$SECONDS -gt 5400 ]; do printf '%s\n' `$words | timeout -k 5 5400 xvfb-run -a xfreerdp3 /args-from:stdin; sleep 3; done > $linuxRoot/remote-desktop-$Name.log 2>&1"
    $info = [Diagnostics.ProcessStartInfo]::new("$system32\wsl.exe")
    foreach ($argument in '-d', $distro, '-u', 'root', '--exec', '/bin/bash', '-c', $view) { $info.ArgumentList.Add($argument) }
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $info.RedirectStandardInput = $true
    $seat.Viewer = [Diagnostics.Process]::Start($info)
    foreach ($line in $lines) { $seat.Viewer.StandardInput.Write("$line`n") }
    $seat.Viewer.StandardInput.Close()
    $place = $null
    for ($i = 0; $i -lt 120 -and $null -eq $place; $i++) {
        Start-Sleep 1
        $place = Get-WindowsSession $User | Select-Object -First 1
    }
    if ($null -eq $place) { throw "Nobody could sign in by Remote Desktop: $((Invoke-Linux tail -n 5 "$linuxRoot/remote-desktop-$Name.log") -replace '/p:\S*', '/p:***' -join ' ')" }
    # The desktop of a new user takes a while.
    for ($i = 0; $i -lt 90 -and !@(Get-Process -Name explorer -ErrorAction SilentlyContinue | Where-Object SessionId -eq $place).Count; $i++) { Start-Sleep 1 }
    $action = New-ScheduledTaskAction -Execute $appStart -Argument "seat `"$($seat.Folder)`""
    $settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -AllowStartIfOnBatteries
    $null = Register-ScheduledTask -TaskName $seat.Task -Action $action -Settings $settings -Principal (New-ScheduledTaskPrincipal -UserId "$env:COMPUTERNAME\$($User.Name)" -LogonType Interactive)
    Start-ScheduledTask -TaskName $seat.Task
    $null = Wait-Seat $seat
    if ($seat.Session -ne $place) { throw "The seat of $Name is in session $($seat.Session), not $place." }
    # Windows shows a new user this and that. After that, what comes up is news.
    Start-Sleep 20
    Write-Evidence "$Name is signed in, in session $place"
    $seat
}

# The desktop of the runner itself, for its administrator.
function Open-OwnSeat {
    $seat = [pscustomobject]@{ Name = 'administrator'; User = $null; Folder = (New-SeatFolder 'administrator' $env:USERNAME); Session = $null; Task = $null; Viewer = $null; Process = $null; Number = 0 }
    $seats.Add($seat)
    $seat.Process = Start-Process -FilePath $appStart -ArgumentList 'seat', "`"$($seat.Folder)`"" -PassThru -WindowStyle Hidden
    $null = Wait-Seat $seat
    $seat
}

# Hands it over and does not wait. `Get-Said` gets the answer.
function Send-Seat($Seat, [string]$Verb, [string]$File, [string[]]$Words = @(), [int]$Seconds = 60, [string[]]$Lines = @(), [switch]$Stays) {
    $Seat.Number++
    $path = Join-Path $Seat.Folder "$($Seat.Number)"
    ConvertTo-Json -Compress -InputObject @{ verb = $Verb; file = $File; words = $Words; seconds = $Seconds; lines = $Lines; stays = [bool]$Stays } | Set-Content -LiteralPath "$path.new"
    Move-Item -LiteralPath "$path.new" -Destination "$path.json"
    @{ Path = $path; What = "$Verb $([IO.Path]::GetFileName($File)) $Words"; Seconds = $Seconds; Seat = $Seat.Name }
}
function Get-Said($Sent) {
    for ($clock = [Diagnostics.Stopwatch]::StartNew(); !(Test-Path -LiteralPath "$($Sent.Path).reply"); Start-Sleep -Milliseconds 100) {
        if ($clock.Elapsed.TotalSeconds -gt $Sent.Seconds + 30) { throw "The seat of $($Sent.Seat) does not answer to: $($Sent.What)" }
    }
    Get-Content -LiteralPath "$($Sent.Path).reply" -Raw | ConvertFrom-Json
}
function Invoke-Seat($Seat, [string]$Verb, [string]$File, [string[]]$Words = @(), [int]$Expected = 0, [int]$Seconds = 60) {
    $sent = Send-Seat $Seat $Verb $File $Words $Seconds
    $reply = Get-Said $sent
    if ($reply.code -ne $Expected) { throw "$($Seat.Name), $($sent.What): $($reply.code), expected ${Expected}: $($reply.said)" }
    $reply
}

function Invoke-Window($Seat, [string[]]$Words) { $null = Invoke-Seat $Seat 'run' $appStart (@('window') + $Words) 0 120 }

# With what the installed client says, as `Invoke-Client`.
function Invoke-SeatClient($Seat, [string[]]$Words) {
    $reply = Get-Said (Send-Seat $Seat 'run' $client $Words 90)
    $line = $reply.said -split '\r?\n' | Where-Object { $_.StartsWith('{') } | Select-Object -Last 1
    if (!$line) { throw "The client of $($Seat.Name) said nothing for '$Words': $($reply.said)" }
    ConvertFrom-Json $line
}

# A watch from here on, until Stop-Watch.
function Start-Watch($Seat) { $null = Invoke-Seat $Seat 'watch' }
# Windows and questions that a user saw, but the taskbar and the like. A notification of Windows counts when it is about us.
function Stop-Watch($Seat, [string]$Title) {
    $all = @((Invoke-Seat $Seat 'seen').seen)
    $file = Join-Path $results "windows-$($Seat.Name).log"
    "[$([DateTime]::UtcNow.ToString('HH:mm:ss'))] $Title", @($all | ForEach-Object { "  $(ConvertTo-Json -Compress -InputObject $_)" }) | Add-Content -LiteralPath $file
    @($all | Where-Object { !$_.isWindows -or "$($_.title) $($_.text)" -match 'PassTunnel' })
}
function Assert-NothingSeen($Seat, [string]$Title) {
    $seen = @(Stop-Watch $Seat $Title)
    $words = $seen | ForEach-Object { "$($_.at) $($_.program) '$($_.title)' $($_.class) $($_.size) $($_.text)" }
    if ($seen.Count) { throw "$($Seat.Name) saw: $($words -join '; ')" }
    "$($Seat.Name) saw no window and no question"
}

function Close-Seats {
    foreach ($seat in $seats) {
        foreach ($action in @(
                { Set-Content -LiteralPath (Join-Path $seat.Folder 'end') -Value '' }
                { if ($seat.Process -and !$seat.Process.WaitForExit(5000)) { $seat.Process.Kill($true) } }
                { if ($seat.Viewer -and !$seat.Viewer.HasExited) { $seat.Viewer.Kill($true) } }
                { if ($seat.User) { & wsl.exe -d $distro -u root --exec sed 's#/p:[^ ]*#/p:***#g' "$linuxRoot/remote-desktop-$($seat.Name).log" | Set-Content -LiteralPath (Join-Path $results "remote-desktop-$($seat.Name).log") } }
                { if ($seat.User) { foreach ($place in Get-WindowsSession $seat.User) { & "$system32\logoff.exe" $place | Out-Null } } }
                { if ($seat.Task) { Unregister-ScheduledTask -TaskName $seat.Task -Confirm:$false } })) {
            try { $null = & $action } catch { Write-Evidence "Closing the seat of $($seat.Name): $($_.Exception.Message)" }
        }
    }
    for ($i = 0; $i -lt 30 -and @(Get-Process -Name PassTunnel.App.Start -ErrorAction SilentlyContinue).Count; $i++) { Start-Sleep 1 }
    $seats.Clear()
    if (!$remoteDesktop) { return }
    Set-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server' fDenyTSConnections $remoteDesktop.Denied
    Get-NetFirewallRule -Name $remoteDesktop.Rule -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    $script:remoteDesktop = $null
}
