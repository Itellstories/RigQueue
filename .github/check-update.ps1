# Updating RigQueue replaces rigq.exe while AI apps still have the old one running. This does the same to a published
# rigq.exe before its first request, and fails if it can't answer any more. It is meant for the build on GitHub: on a PC,
# an antivirus may well object to a running program being replaced.
param([Parameter(Mandatory)][string]$Program)
$ErrorActionPreference = 'Stop'
$folder = Join-Path ([IO.Path]::GetTempPath()) ('rigqueue-update-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $folder | Out-Null
$exe = Join-Path $folder 'rigq.exe'
Copy-Item $Program $exe

$start = New-Object Diagnostics.ProcessStartInfo $exe, "mcp --data `"$folder`""
$start.UseShellExecute = $false
$start.RedirectStandardInput = $start.RedirectStandardOutput = $true
$app = [Diagnostics.Process]::Start($start)
try {
    function Ask($json) {
        $app.StandardInput.WriteLine($json); $app.StandardInput.Flush()
        $line = $app.StandardOutput.ReadLineAsync()
        if (-not $line.Wait(20000)) { throw 'No answer.' }
        $line.Result
    }
    Ask '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"check","version":"1"}}}' | Out-Null
    Move-Item $exe "$exe.old"
    [IO.File]::WriteAllText($exe, 'a different file')
    $answer = Ask '{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"list_devices","arguments":{}}}'
    # No RigQueue uses this folder, so this is the right answer.
    if ($answer -notmatch 't open\. Open it') { throw "It stopped working: $answer" }
    'It still answers after the file was replaced.'
}
finally {
    $app.StandardInput.Close()
    if (-not $app.WaitForExit(5000)) { $app.Kill(); $app.WaitForExit() }
    Remove-Item $folder -Recurse -Force
}
