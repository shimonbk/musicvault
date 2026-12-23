#requires -Version 7.2
param(
    [string]$Bundle = (Join-Path $PSScriptRoot '../artifacts/release'),
    [switch]$Installer
)
$ErrorActionPreference = 'Stop'
$Bundle = (Resolve-Path -LiteralPath $Bundle).Path
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$work = (New-Item -Type Directory -Path "$root/artifacts/check-$([guid]::NewGuid().ToString('N'))").FullName
$files = @{}
foreach ($line in Get-Content -LiteralPath "$Bundle/SHA256SUMS.txt") {
    if ($line -notmatch '^([0-9a-f]{64})  (MusicVault-[a-z0-9.-]+\.(?:exe|zip))$') { throw 'Invalid checksum record' }
    $name = $Matches[2]
    if ((Get-FileHash -LiteralPath "$Bundle/$name").Hash -ne $Matches[1]) { throw "Wrong digest for $name" }
    $files[$name] = $true
}
function Get-DeliveryFile([string]$Pattern) {
    $items = @($files.Keys | Where-Object { $_ -like $Pattern })
    if ($items.Count -ne 1) { throw "Expected one checked $Pattern" }
    Join-Path $Bundle $items[0]
}
function Invoke-TestProcess([string]$Exe, [string[]]$Arguments, [int]$Expected = 0) {
    $child = Start-Process -FilePath $Exe -WorkingDirectory (Split-Path $Exe) -ArgumentList $Arguments -WindowStyle Hidden -PassThru
    try {
        if (!$child.WaitForExit(120000)) { $child.Kill(); throw "Timeout running $Exe" }
        if ($child.ExitCode -ne $Expected) { throw "Exit $($child.ExitCode) from $Exe, expected $Expected" }
    } finally { $child.Dispose() }
}
function Test-Application([string]$Directory) {
    $exe = Join-Path $Directory 'MusicVault.exe'
    foreach ($required in 'coreclr.dll','hostfxr.dll','e_sqlite3.dll','PresentationFramework.dll','Documentation/manual.md','Licenses/Apache-2.0.txt','samples/demo_songs.csv') {
        if (!(Test-Path -LiteralPath "$Directory/$required")) { throw "Missing $required" }
    }
    $launch = [Diagnostics.ProcessStartInfo]::new($exe)
    $launch.UseShellExecute = $false
    $launch.WindowStyle = 'Hidden'
    $launch.WorkingDirectory = $work
    $launch.Environment['PATH'] = "$env:SystemRoot\System32;$env:SystemRoot"
    $launch.Environment['DOTNET_ROOT'] = "$work/no-dotnet"
    $launch.Environment['DOTNET_ROOT_X64'] = "$work/no-dotnet"
    $app = [Diagnostics.Process]::Start($launch)
    try {
        $clock = [Diagnostics.Stopwatch]::StartNew()
        while (!$app.HasExited -and $clock.Elapsed.TotalSeconds -lt 60) {
            $app.Refresh()
            if ($app.MainWindowTitle -eq 'MusicVault' -and $app.Responding) { break }
            Start-Sleep -Milliseconds 200
        }
        if ($app.HasExited -or $app.MainWindowTitle -ne 'MusicVault' -or !$app.Responding) { throw "Startup failed in $Directory" }
        $runtime = $app.Modules | Where-Object ModuleName -eq 'coreclr.dll'
        if ($runtime.FileName -ne (Join-Path $Directory 'coreclr.dll')) { throw "Unexpected runtime $($runtime.FileName)" }
        if (!(Test-Path "$Directory/Data/musicvault.db")) { throw 'Portable Data missing' }
        Invoke-TestProcess $exe @('profiles','list') 4
        if (!$app.CloseMainWindow() -or !$app.WaitForExit(30000) -or $app.ExitCode) { throw 'Shutdown failed' }
    } finally {
        if (!$app.HasExited) { $app.Kill(); $app.WaitForExit() }
        $app.Dispose()
    }
    Invoke-TestProcess $exe @('profiles','list')
    Write-Output "Packaged WPF startup, bundled CLR, lock, shutdown and CLI reopen passed in $Directory"
}
$portable = Get-DeliveryFile '*-Portable.zip'
[IO.Compression.ZipFile]::ExtractToDirectory($portable, $work)
$appDir = Join-Path $work 'MusicVault'
if (Test-Path "$appDir/Data") { throw 'Unexpected user data in ZIP' }
if ($Installer) {
    # Run exclusively on an ephemeral hosted Windows runner, never on a user's installation.
    if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'Installer test requires a hosted runner' }
    $setup = Get-DeliveryFile '*-Setup.exe'
    $target = Join-Path $work 'Upgrade Test'
    $compiler = @("$env:ProgramFiles\Inno Setup 6\ISCC.exe","${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe") |
        Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    # Build an earlier version label from the same payload before any application run creates Data.
    & $compiler /Q "/DPayload=$appDir" "/DDestination=$work" /DReleaseVersion=0.10.0-preview.0 "$root/installer/MusicVault.iss"
    if ($LASTEXITCODE) { throw 'Baseline setup compilation failed' }
    $silent = @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/SP-','/NOICONS',('/DIR="' + $target + '"'))
    Invoke-TestProcess "$work/MusicVault-0.10.0-preview.0-win-x64-Setup.exe" $silent
    if (Test-Path "$target/Data") { throw 'Unexpected Data in setup' }
    $rule = 'MusicVault-Test-' + [guid]::NewGuid().ToString('N')
    New-NetFirewallRule -Name $rule -DisplayName $rule -Program "$target\MusicVault.exe" -Direction Outbound -Action Block -Profile Any | Out-Null
    try {
        Test-Application $target
        $data = Join-Path $target 'Data'
        $token = [guid]::NewGuid().ToString('N')
        Set-Content "$data/DbBackups/keep.txt" $token
        $before = (Get-FileHash "$data/musicvault.db").Hash
        # Prove the upgrade really replaces an earlier program file.
        Set-Content "$target/Build.txt" 'Test baseline'
        Invoke-TestProcess $setup $silent
        if ((Get-FileHash "$target/Build.txt").Hash -ne (Get-FileHash "$appDir/Build.txt").Hash) { throw 'Upgrade did not refresh program files' }
        if ((Get-FileHash "$data/musicvault.db").Hash -ne $before -or (Get-Content "$data/DbBackups/keep.txt") -ne $token) { throw 'Upgrade changed Data' }
        if ((Get-FileHash "$target/MusicVault.exe").Hash -ne (Get-FileHash "$appDir/MusicVault.exe").Hash) { throw 'Installed binary mismatch' }
        Test-Application $target
        $before = (Get-FileHash "$data/musicvault.db").Hash
        Invoke-TestProcess "$target/unins000.exe" @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART')
        for ($i = 0; $i -lt 60 -and (Test-Path "$target/MusicVault.exe"); $i++) { Start-Sleep -Milliseconds 500 }
        if ((Test-Path "$target/MusicVault.exe") -or (Get-FileHash "$data/musicvault.db").Hash -ne $before -or (Get-Content "$data/DbBackups/keep.txt") -ne $token) { throw 'Uninstall failure or lost Data' }
        Write-Output 'Installed launch with outbound block, version upgrade and uninstall retained Data.'
    } finally { Remove-NetFirewallRule -Name $rule }
}
Test-Application $appDir
