# Run on an interactive Windows desktop after a successful Release build.
$ErrorActionPreference = 'Stop'
$release = (Resolve-Path "$PSScriptRoot/../src/MusicVault.Desktop/bin/Release/net10.0-windows").Path
$base = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../artifacts'))
$name = 'portable-' + [guid]::NewGuid().ToString('N')
$work = Join-Path $base $name
New-Item -ItemType Directory -Path $work | Out-Null
Get-ChildItem -LiteralPath $release -File | Where-Object Extension -in '.dll','.json','.exe' |
    Copy-Item -Destination $work
Copy-Item -LiteralPath (Join-Path $release 'runtimes') -Destination $work -Recurse
$os = Get-CimInstance Win32_OperatingSystem
Write-Output "$($os.Caption) $($os.Version) revision $((Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion').UBR)"
Push-Location $work
try {
    $app = Start-Process dotnet -ArgumentList 'MusicVault.Desktop.dll' -WorkingDirectory $work -WindowStyle Hidden -PassThru
    try {
        $clock = [Diagnostics.Stopwatch]::StartNew()
        while (!$app.HasExited -and $clock.Elapsed.TotalSeconds -lt 45) {
            $app.Refresh()
            if ($app.MainWindowTitle -eq 'MusicVault' -and $app.Responding) { break }
            Start-Sleep -Milliseconds 200
        }
        if ($app.HasExited -or $app.MainWindowTitle -ne 'MusicVault' -or !$app.Responding) { throw 'Startup failed' }
        if (!(Test-Path 'Data/musicvault.db')) { throw 'Missing portable database' }
        dotnet MusicVault.Desktop.dll profiles list
        if ($LASTEXITCODE -ne 4) { throw 'Concurrent session was not refused' }
        if (!$app.CloseMainWindow() -or !$app.WaitForExit(30000) -or $app.ExitCode -ne 0) { throw 'Shutdown failed' }
    } finally {
        if (!$app.HasExited) { $app.Kill(); $app.WaitForExit() }
        $app.Dispose()
    }
    dotnet MusicVault.Desktop.dll profiles list
    if ($LASTEXITCODE) { throw 'Failed to reopen portable data' }
    Write-Output 'Portable startup, session exclusion, shutdown and reopen passed.'
} finally {
    Pop-Location
}
$target = Get-Item -LiteralPath $work
if ($target.FullName -ne (Join-Path $base $name) -or $target.Parent.FullName -ne $base -or
    $target.LinkType -or $target.Parent.LinkType -or $target.Name -notmatch '^portable-[a-f0-9]{32}$') {
    throw 'Unexpected portable test directory.'
}
Remove-Item -LiteralPath $target.FullName -Recurse -Force
