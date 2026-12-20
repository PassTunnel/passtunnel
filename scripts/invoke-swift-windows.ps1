[CmdletBinding()]
param(
  [int]$TimeoutSeconds = 900,
  [Parameter(Mandatory = $true, Position = 0)]
  [ValidateSet('build', 'test', 'package')]
  [string]$SwiftCommand,
  [Parameter(Position = 1, ValueFromRemainingArguments = $true)]
  [string[]]$SwiftArguments
)

$ErrorActionPreference = 'Stop'
if ($TimeoutSeconds -lt 1) {
  throw 'TimeoutSeconds must be at least one second.'
}

$swift = (Get-Command swift.exe -ErrorAction Stop).Source
$arguments = [System.Collections.Generic.List[string]]::new()
$arguments.Add($SwiftCommand)
# SwiftPM does not consume CFLAGS/CXXFLAGS from the Actions environment. Pass the
# MSVC STL compatibility define to both C and C++ compiler invocations explicitly.
$arguments.Add('-Xcc')
$arguments.Add('/D_ALLOW_COMPILER_AND_STL_VERSION_MISMATCH')
$arguments.Add('-Xcxx')
$arguments.Add('/D_ALLOW_COMPILER_AND_STL_VERSION_MISMATCH')
foreach ($argument in $SwiftArguments) {
  $arguments.Add($argument)
}

$startInfo = [System.Diagnostics.ProcessStartInfo]::new()
$startInfo.FileName = $swift
$startInfo.UseShellExecute = $false
$startInfo.RedirectStandardOutput = $true
$startInfo.RedirectStandardError = $true
foreach ($argument in $arguments) {
  $startInfo.ArgumentList.Add($argument)
}

$process = [System.Diagnostics.Process]::new()
$process.StartInfo = $startInfo
if (-not $process.Start()) {
  throw "Unable to start $swift."
}
$stdout = $process.StandardOutput.ReadToEndAsync()
$stderr = $process.StandardError.ReadToEndAsync()

if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
  try {
    $process.Kill($true)
  } catch {
    # The process may have exited between the timeout check and Kill.
  }
  $process.WaitForExit()
  $timedOutMessage = "swift $SwiftCommand exceeded the $TimeoutSeconds second Windows CI timeout."
  [Console]::Out.Write($stdout.GetAwaiter().GetResult())
  [Console]::Error.Write($stderr.GetAwaiter().GetResult())
  [Console]::Error.WriteLine($timedOutMessage)
  exit 124
}

[Console]::Out.Write($stdout.GetAwaiter().GetResult())
[Console]::Error.Write($stderr.GetAwaiter().GetResult())
exit $process.ExitCode
