param([switch]$SkipBuild, [switch]$FetchFixtures)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    if ($FetchFixtures) { ./tests/Get-ArchiveFixtures.ps1 (Join-Path $PSScriptRoot 'artifacts/fixtures') }
    if (!$SkipBuild) {
        dotnet restore MusicVault.sln --locked-mode
        if ($LASTEXITCODE) { throw 'Locked restore failed' }
        dotnet build MusicVault.sln -c Release --no-restore
        if ($LASTEXITCODE) { throw 'Release build failed' }
    }
    dotnet test MusicVault.sln -c Release --no-build
    if ($LASTEXITCODE) { throw 'Tests failed' }
} finally { Pop-Location }
