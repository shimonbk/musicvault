param(
    [switch]$Scale,
    [switch]$Keep,
    [switch]$SkipBuild,
    [switch]$SkipUi
)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    if (-not $SkipBuild) {
        dotnet restore MusicVault.sln --locked-mode
        if ($LASTEXITCODE) { throw 'Restore failed' }
        dotnet build src/MusicVault.Benchmarks -c Release --no-restore
        if ($LASTEXITCODE) { throw 'Benchmark build failed' }
    }
    $exe = (Resolve-Path 'src/MusicVault.Benchmarks/bin/Release/net10.0-windows/MusicVault.Benchmarks.dll').Path
    $expected, $indexed = if ($Scale) { 5000000, 20000000 } else { 3000, 6000 }
    $base = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'artifacts'))
    $name = 'bench-' + [guid]::NewGuid().ToString('N')
    $work = Join-Path $base $name
    $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($work))
    if ($Scale -and $drive.AvailableFreeSpace -lt 40GB) { throw 'Use a local drive with 40 GiB free for the full run.' }
    New-Item -ItemType Directory -Path $work | Out-Null
    $log = Join-Path $base "$name.log"
    $os = Get-CimInstance Win32_OperatingSystem
    $cpu = (Get-CimInstance Win32_Processor | Select-Object -First 1).Name
    $disk = try { Get-Partition -DriveLetter $drive.Name[0] -ErrorAction SilentlyContinue | Get-Disk -ErrorAction SilentlyContinue } catch { $null }
    "$($os.Caption) $($os.Version) • $cpu • $([math]::Round($os.TotalVisibleMemorySize/1MB,1)) GiB • $($disk.FriendlyName) $($disk.BusType)" |
        Tee-Object -FilePath $log
    $data = Join-Path $work 'Scale'
    $phases = @('files','crashes','seed','match','pages')
    if (-not $SkipUi) { $phases += 'ui' }
    foreach ($phase in $phases) {
        $arguments = @($phase)
        if ($phase -eq 'files') { $arguments += @((Join-Path $work 'Small'),$expected,$indexed) }
        elseif ($phase -ne 'crashes') { $arguments += @($data,$expected,$indexed) }
        dotnet $exe @arguments | Tee-Object -FilePath $log -Append
        if ($LASTEXITCODE) { throw "Failed during $phase. Inspect $log and $work." }
    }
    if (-not $Keep) {
        $target = Get-Item -LiteralPath $work
        if ($target.FullName -ne (Join-Path $base $name) -or $target.Parent.FullName -ne $base -or
            $target.LinkType -or $target.Parent.LinkType -or $target.Name -notmatch '^bench-[a-f0-9]{32}$') {
            throw 'Refusing to remove an unexpected benchmark path.'
        }
        Remove-Item -LiteralPath $target.FullName -Recurse -Force
    }
    Write-Output "Metrics saved to $log"
} finally {
    Pop-Location
}
