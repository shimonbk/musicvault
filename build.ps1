param([switch]$Run)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        throw 'Install the Windows x64 .NET 10 SDK or add it to PATH.'
    }
    dotnet restore MusicVault.sln --locked-mode
    if ($LASTEXITCODE) { throw 'Restore failed' }
    dotnet build MusicVault.sln -c Release --no-restore
    if ($LASTEXITCODE) { throw 'Build failed' }
    dotnet test MusicVault.sln -c Release --no-build
    if ($LASTEXITCODE) { throw 'Tests failed' }
    if ($Run) {
        dotnet run --project src/MusicVault.Desktop -c Release --no-build
        if ($LASTEXITCODE) { throw 'Desktop preview failed' }
    }
} finally {
    Pop-Location
}
