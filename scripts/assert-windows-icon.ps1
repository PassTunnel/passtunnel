# Fails if a program has no icon of its own in all sizes Windows asks for: ./scripts/assert-windows-icon.ps1 -Path PROGRAM
#
# The taskbar, the Start menu and "Installed apps" take the icon from the program. Without one they show the general one of Windows (issue #411). An
# icon that only a window sets is not in the program.
[CmdletBinding()]
param([Parameter(Mandatory)] [string]$Path)
$ErrorActionPreference = 'Stop'
$wanted = 16, 20, 24, 32, 40, 48, 64, 256

$bytes = [IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $Path).Path)
function Get-Word([int]$At) { [BitConverter]::ToUInt16($bytes, $At) }
function Get-Number([int]$At) { [BitConverter]::ToUInt32($bytes, $At) }

if ($bytes.Length -lt 64 -or (Get-Word 0) -ne 0x5A4D) { throw "$Path is no program." }
$header = [int](Get-Number 60)
$optional = $header + 24
if ((Get-Word $optional) -ne 0x20B) { throw "$Path is no 64-bit program." }

# Where in the file the program has what it has at this address in memory.
function Get-Position([uint32]$Address) {
    $section = $optional + (Get-Word ($header + 20))
    for ($i = 0; $i -lt (Get-Word ($header + 6)); $i++) {
        $size, $start, $rawSize, $raw = (Get-Number ($section + 8)), (Get-Number ($section + 12)), (Get-Number ($section + 16)), (Get-Number ($section + 20))
        if ($Address -ge $start -and $Address -lt $start + [Math]::Max($size, $rawSize)) { return [int]($raw + $Address - $start) }
        $section += 40
    }
    throw "$Path has nothing at the address $Address."
}

# Entry 2 of the directories: the resources
$address = Get-Number ($optional + 112 + 2 * 8)
if (!$address) { throw "$Path has no icon." }
$resources = Get-Position $address

# The resources are folders in three levels: the kind, the name, the language. A folder has 16 bytes, and then 8 for each entry: its number, and where
# it is from the start of the resources. The highest bit of that says that it is a folder too.
function Get-Entry([int]$Folder) {
    $count = (Get-Word ($Folder + 12)) + (Get-Word ($Folder + 14))
    for ($i = 0; $i -lt $count; $i++) {
        $at = $Folder + 16 + 8 * $i
        [pscustomobject]@{ Number = Get-Number $at; Position = $resources + [int]((Get-Number ($at + 4)) -band 0x7FFFFFFF) }
    }
}

# 14: a group of icons, which lists the sizes of one icon. Windows shows the first group of a program.
$kind = Get-Entry $resources | Where-Object Number -eq 14
if (!$kind) { throw "$Path has no icon." }
$name = @(Get-Entry $kind.Position)[0]
$language = @(Get-Entry $name.Position)[0]
$group = Get-Position (Get-Number $language.Position)
# After 6 bytes, 14 for each picture. The first is its width, where 0 means 256.
$sizes = @(for ($i = 0; $i -lt (Get-Word ($group + 4)); $i++) { $width = [int]$bytes[$group + 6 + 14 * $i]; if ($width) { $width } else { 256 } })

$missing = @($wanted | Where-Object { $_ -notin $sizes })
if ($missing.Count) { throw "The icon of $Path has the sizes $($sizes -join ', '). Missing: $($missing -join ', ')." }
Write-Host "$([IO.Path]::GetFileName($Path)) has an icon in the sizes $($sizes -join ', ')"
