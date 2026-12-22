# Fails if a program or library in the given files and folders is not for x64: ./scripts/assert-windows-x64.ps1 -Path FILE_OR_FOLDER, ...
#
# The first installer had 32-bit parts of NSIS, and crashed on a computer where 64-bit programs start (issue #408). So nothing that is shipped may
# run as a 32-bit process. .NET libraries without native code can have a 32-bit header, and run as whatever loads them. They pass, unless they ask
# for 32 bits.
[CmdletBinding()]
param([Parameter(Mandatory)] [string[]]$Path)
$ErrorActionPreference = 'Stop'

# Nothing if it is no program, "x64", ".NET", or what is wrong with it.
function Get-Kind([string]$File) {
    # Others may have it open, as the service has its log.
    $stream = [IO.File]::Open($File, 'Open', 'Read', 'ReadWrite, Delete')
    try {
        $reader = [IO.BinaryReader]::new($stream)
        if ($stream.Length -lt 64 -or $reader.ReadUInt16() -ne 0x5A4D) { return }
        $stream.Position = 60
        $header = $reader.ReadUInt32()
        if ($header + 264 -gt $stream.Length) { return 'has an incomplete header' }
        $stream.Position = $header
        if ($reader.ReadUInt32() -ne 0x4550) { return 'is a program for DOS or 16-bit Windows' }
        $machine = $reader.ReadUInt16()
        if ($machine -eq 0x8664) { return 'x64' }
        $sections = $reader.ReadUInt16()
        $stream.Position = $header + 20
        $sizeOfOptional = $reader.ReadUInt16()
        $optional = $header + 24
        $stream.Position = $optional
        if ($machine -ne 0x14C -or $reader.ReadUInt16() -ne 0x10B) { return "is for another processor (0x$($machine.ToString('x')))" }
        # Entry 14 of the directories: the header of .NET
        $stream.Position = $optional + 96 + 14 * 8
        $address = $reader.ReadUInt32()
        if (!$address) { return 'is a 32-bit program' }
        for ($i = 0; $i -lt $sections; $i++) {
            $stream.Position = $optional + $sizeOfOptional + 40 * $i + 8
            $size, $start, $rawSize, $raw = $reader.ReadUInt32(), $reader.ReadUInt32(), $reader.ReadUInt32(), $reader.ReadUInt32()
            if ($address -lt $start -or $address -ge $start + [Math]::Max($size, $rawSize)) { continue }
            $stream.Position = $raw + $address - $start + 16
            $flags = $reader.ReadUInt32()
            # 1: only .NET code. 2: needs, or with 0x20000 prefers, a 32-bit process.
            if (!($flags -band 1)) { return 'has 32-bit native code' }
            if ($flags -band 0x20002) { return 'asks for a 32-bit process' }
            return '.NET'
        }
        'has a broken .NET header'
    } finally { $stream.Dispose() }
}

$counts = @{ 'x64' = 0; '.NET' = 0 }
$wrong = [Collections.Generic.List[string]]::new()
# By what is in them, not by their names.
foreach ($file in Get-ChildItem -LiteralPath $Path -Recurse -File -Force) {
    $kind = Get-Kind $file.FullName
    if (!$kind) { continue }
    if ($counts.ContainsKey($kind)) { $counts[$kind]++ } else { $wrong.Add("$($file.FullName) $kind.") }
}
if ($wrong.Count) { throw "Not only for x64:`n$($wrong -join "`n")" }
if (!($counts['x64'] + $counts['.NET'])) { throw "There is no program in $Path." }
Write-Host "$($counts['x64']) programs and libraries for x64, $($counts['.NET']) of .NET alone with a 32-bit header, none that runs as a 32-bit process"
