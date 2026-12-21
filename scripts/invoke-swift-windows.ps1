[CmdletBinding()]
param(
  [int]$TimeoutSeconds = 900,
  [string]$LogPath,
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
# Swift 6.4.1's clang is older than the version expected by the runner's MSVC STL.
# SwiftPM does not consume CFLAGS/CXXFLAGS from the Actions environment, so pass
# this define to both C and C++ compiler invocations explicitly. It turns off only
# the version check. Drop it when Swift's clang catches up.
$arguments.Add('-Xcc')
$arguments.Add('-D_ALLOW_COMPILER_AND_STL_VERSION_MISMATCH')
$arguments.Add('-Xcxx')
$arguments.Add('-D_ALLOW_COMPILER_AND_STL_VERSION_MISMATCH')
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
try {
  $log = $null
  if ($LogPath) {
    $log = [System.IO.StreamWriter]::new($LogPath, $false)
    $log.AutoFlush = $true
  }
  if (-not $process.Start()) {
    throw "Unable to start $swift."
  }

  # Keep one read pending per pipe. Write on this thread so the two streams
  # share a single log safely, including output without a trailing newline.
  $timer = [System.Diagnostics.Stopwatch]::StartNew()
  $timedOut = $false
  $streams = @(
    @{ Reader = $process.StandardOutput; Writer = [Console]::Out }
    @{ Reader = $process.StandardError; Writer = [Console]::Error }
  )
  foreach ($stream in $streams) {
    $stream.Buffer = [char[]]::new(4096)
    $stream.Read = $stream.Reader.ReadAsync($stream.Buffer, 0, $stream.Buffer.Length)
  }

  while ($streams.Count -or -not $process.HasExited) {
    if (-not $timedOut -and $timer.Elapsed.TotalSeconds -ge $TimeoutSeconds) {
      $timedOut = $true
      try {
        $process.Kill($true)
      } catch {
        if (-not $process.HasExited) { throw }
      }
      $timer.Restart()
    }
    # A descendant may still hold a pipe open after the tree was killed.
    if ($timedOut -and $timer.Elapsed.TotalSeconds -ge 5) { break }

    if (-not $streams.Count) {
      [void]$process.WaitForExit(100)
      continue
    }
    [void][System.Threading.Tasks.Task]::WaitAny([System.Threading.Tasks.Task[]]$streams.Read, 100)
    foreach ($stream in $streams) {
      if (-not $stream.Read.IsCompleted) { continue }
      $count = $stream.Read.GetAwaiter().GetResult()
      if ($count -eq 0) {
        $streams = @($streams | Where-Object { $_ -ne $stream })
        continue
      }
      $stream.Writer.Write($stream.Buffer, 0, $count)
      if ($log) { $log.Write($stream.Buffer, 0, $count) }
      $stream.Read = $stream.Reader.ReadAsync($stream.Buffer, 0, $stream.Buffer.Length)
    }
  }

  if ($timedOut) {
    $message = "swift $SwiftCommand exceeded the $TimeoutSeconds second Windows CI timeout."
    [Console]::Error.WriteLine($message)
    if ($log) { $log.WriteLine($message) }
    exit 124
  }
  exit $process.ExitCode
} finally {
  if ($log) { $log.Dispose() }
  $process.Dispose()
}
