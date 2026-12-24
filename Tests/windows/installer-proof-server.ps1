# What stands for GitHub in the parts of run-installer-proof.ps1 that update, and how an update went. $mine is the app's folder of the user it is about,
# and $download the one in it for updates.

$updateDir = "$installDir.update"
$serverDir = (New-Item -ItemType Directory -Force -Path (Join-Path $proofRoot 'update-server')).FullName
$requests = Join-Path $serverDir 'requests.log'
$otherKey = Join-Path $Installers 'other-key'
$tampered = Join-Path $serverDir 'tampered.exe'

function Get-Statement([string]$Version, [string]$Folder = $Installers) { Join-Path $Folder "PassTunnel-$Version-Windows-x64.update" }

# What the server says there is. First always a release for the Mac alone, the newest of all. What the app has seen before is forgotten.
function Set-Releases([object[]]$Releases) {
    Remove-Item -LiteralPath (Join-Path $mine 'updates.json') -ErrorAction SilentlyContinue
    $files = @{}
    $number = 100
    $list = @(@{ tag_name = 'v0.98.0'; draft = $false; prerelease = $false; assets = @(@{ id = 1; name = 'PassTunnel-0.98.0.dmg' }) })
    foreach ($release in $Releases) {
        $assets = foreach ($pair in @("PassTunnel-$($release.Version)-Windows-x64.exe", $release.Installer), @("PassTunnel-$($release.Version)-Windows-x64.update", $release.Statement)) {
            $files["$((++$number))"] = $pair[1]
            @{ id = $number; name = $pair[0] }
        }
        $list += @{ tag_name = "v$($release.Version)"; draft = $false; prerelease = $release.Version -like '*-*'; assets = @($assets) }
    }
    ConvertTo-Json -Depth 5 -InputObject $files | Set-Content -LiteralPath (Join-Path $serverDir 'files.json')
    ConvertTo-Json -Depth 5 -InputObject $list | Set-Content -LiteralPath (Join-Path $serverDir 'releases.json')
}
function New-Release([string]$Version, [string]$Installer = (Get-Installer $Version), [string]$Statement = (Get-Statement $Version)) {
    @{ Version = $Version; Installer = $Installer; Statement = $Statement }
}

function Get-LastUpdate { "$((Get-ItemProperty 'HKLM:\SOFTWARE\PassTunnel').LastUpdate)" }

# After the command has ended: until the installer has, too.
function Wait-Update([string]$Version, [int]$Expected) {
    for ($i = 0; $i -lt 300; $i++) {
        $last = Get-LastUpdate
        if ($last -like "$Version *" -and $last -notlike "$Version - *" -and !(Test-Path -LiteralPath $updateDir)) { break }
        Start-Sleep 1
    }
    if ($last -notlike "$Version $Expected *") { throw "The last update is `"$last`", expected $Version with $Expected. $(Get-SetupLogEnd)" }
    if (Test-Path -LiteralPath $updateDir) { throw "$updateDir is left." }
    "written down: $last"
}

# Who has asked for the last one that was begun to this version: the service for a user, or the person at the desktop through Windows' question.
function Get-Beginning([string]$Version) { "$(@(Get-Content -LiteralPath $setupLog) -like "*Updating PassTunnel * to $Version*" | Select-Object -Last 1)" }
function Assert-ByService([string]$Version) { if ((Get-Beginning $Version) -notmatch ', which S-1-5-21-[0-9-]+ has asked the service for$') { throw "The service did not do it: $(Get-Beginning $Version)" } }
function Assert-NotByService([string]$Version) { if ((Get-Beginning $Version) -notmatch " to $([regex]::Escape($Version))$") { throw "Windows was not asked: $(Get-Beginning $Version)" } }

function Assert-NothingLeft {
    foreach ($left in $updateDir, $download) { if (Test-Path -LiteralPath $left) { throw "$left is left: $((Get-ChildItem -LiteralPath $left).Name)" } }
}

# The profiles, by their hashes, and what the user has chosen.
function Get-Mine {
    Get-ChildItem -LiteralPath (Join-Path $mine 'profiles') -Recurse -File | ForEach-Object { "$($_.Name) $((Get-FileHash -LiteralPath $_.FullName).Hash)" }
    Get-Content -LiteralPath (Join-Path $mine 'settings.json') -Raw -ErrorAction SilentlyContinue
}

$bytes = [IO.File]::ReadAllBytes((Get-Installer $NewVersion))
# One bit, far from the beginning, and the same size.
$bytes[$bytes.Length - 100000] = $bytes[$bytes.Length - 100000] -bxor 1
[IO.File]::WriteAllBytes($tampered, $bytes)
Set-Releases @()

function Start-UpdateServer {
    $script:server = Start-Process -FilePath (Get-Process -Id $PID).Path -PassThru -WindowStyle Hidden -ArgumentList @('-NoProfile', '-NonInteractive', '-File', "`"$PSScriptRoot/update-server.ps1`"", '-Port', $UpdatePort, '-Folder', "`"$serverDir`"")
    $answers = $false
    for ($i = 0; $i -lt 60 -and !$answers; $i++) {
        try { $null = Invoke-WebRequest "http://127.0.0.1:$UpdatePort/repos/PassTunnel/passtunnel/releases?per_page=100&page=1" -TimeoutSec 5; $answers = $true } catch { Start-Sleep 1 }
    }
    if (!$answers) { throw 'The server for updates does not answer.' }
    Clear-Content -LiteralPath $requests
}
function Stop-UpdateServer {
    if ($server -and !$server.HasExited) { $server.Kill() }
    if (Test-Path -LiteralPath $requests) { Copy-Item -LiteralPath $requests -Destination (Join-Path $results 'update-requests.log') }
}
