# Stands for GitHub in the installer's proof (installer-proof-update.ps1). Only a test build asks here. -Folder has:
#   releases.json    the answer to the question for the releases, read again for each request
#   files.json       { "NUMBER": "PATH" }, the files of the releases
#   requests.log     what was asked, with all headers
[CmdletBinding()]
param([Parameter(Mandatory)] [int]$Port, [Parameter(Mandatory)] [string]$Folder)
$ErrorActionPreference = 'Stop'
$listener = [Net.HttpListener]::new()
$listener.Prefixes.Add("http://127.0.0.1:$Port/")
$listener.Start()
while ($true) {
    $context = $listener.GetContext()
    $request, $response = $context.Request, $context.Response
    try {
        $headers = foreach ($name in $request.Headers.AllKeys) { "${name}: $($request.Headers[$name])" }
        Add-Content -LiteralPath "$Folder/requests.log" -Value "$($request.HttpMethod) $($request.RawUrl) | $($headers -join ' | ')"
        $files = Get-Content -LiteralPath "$Folder/files.json" -Raw | ConvertFrom-Json -AsHashtable
        if ($request.RawUrl -cmatch '^/repos/PassTunnel/passtunnel/releases\?per_page=100&page=([1-5])$') {
            $response.ContentType = 'application/json'
            [byte[]]$list = if ($Matches[1] -eq 1) { [IO.File]::ReadAllBytes("$Folder/releases.json") } else { 91, 93 }
            $response.OutputStream.Write($list)
        } elseif ($request.RawUrl -cmatch '^/repos/PassTunnel/passtunnel/releases/assets/([0-9]+)$' -and $files[$Matches[1]]) {
            # As GitHub does it.
            $response.StatusCode = 302
            $response.RedirectLocation = "http://127.0.0.1:$Port/files/$($Matches[1])"
        } elseif ($request.RawUrl -cmatch '^/files/([0-9]+)$' -and $files[$Matches[1]]) {
            $file = [IO.File]::OpenRead($files[$Matches[1]])
            try {
                $response.ContentLength64 = $file.Length
                $file.CopyTo($response.OutputStream)
            } finally { $file.Dispose() }
        } else { $response.StatusCode = 404 }
    } catch { Add-Content -LiteralPath "$Folder/requests.log" -Value "FAILED: $($_.Exception.Message)" }
    finally { try { $response.Close() } catch { } }
}
