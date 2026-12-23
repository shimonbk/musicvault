#requires -Version 7.2
param(
    [switch]$PortableOnly,
    [string]$Compiler,
    [string]$Output = (Join-Path $PSScriptRoot 'artifacts/release')
)
$ErrorActionPreference = 'Stop'
$Output = [IO.Path]::GetFullPath($Output, $PWD.Path)
Push-Location $PSScriptRoot
try {
    if (!$IsWindows -or ![Environment]::Is64BitOperatingSystem) { throw 'Build on Windows x64.' }
    if (Test-Path -LiteralPath $Output) { throw 'Choose a new -Output directory.' }
    $version = ([xml](Get-Content Directory.Build.props -Raw)).Project.PropertyGroup.Version
    if ($version -notmatch '^\d+\.\d+\.\d+(-[a-z0-9.]+)?$') { throw 'Unexpected version' }
    $prefix = "MusicVault-$version"
    $stage = (New-Item -ItemType Directory -Path "artifacts/package-$([guid]::NewGuid().ToString('N'))").FullName
    $payload = Join-Path $stage 'MusicVault'
    $bundle = Join-Path $stage 'bundle'
    New-Item -Type Directory $bundle | Out-Null
    $commit = 'source-archive'
    if (Test-Path -LiteralPath .git) {
        $status = git status --porcelain
        if ($LASTEXITCODE -or $status) { throw 'Package a clean, committed checkout.' }
        $commit = git rev-parse HEAD
        if ($LASTEXITCODE) { throw 'Cannot identify source' }
        $archive = Join-Path $bundle "$prefix-source.zip"
        git archive --format=zip --prefix=MusicVault/ -o $archive HEAD
        if ($LASTEXITCODE) { throw 'Source archive failed' }
        $z = [IO.Compression.ZipFile]::OpenRead($archive)
        try {
            foreach ($entry in $z.Entries) {
                if ($entry.FullName -match '/(Data|artifacts|bin|obj|\.env|\.git)/|\.local\.|\.(pfx|db|sqlite|log|key)$') {
                    throw "Unexpected source file $($entry.FullName)"
                }
            }
        } finally { $z.Dispose() }
    }
    dotnet restore MusicVault.sln --locked-mode
    if ($LASTEXITCODE) { throw 'Locked restore failed' }
    $desktop = 'src/MusicVault.Desktop'
    dotnet publish $desktop -c Release -r win-x64 --self-contained true --no-restore -o $payload -p:DebugType=None -p:DebugSymbols=false -p:PublishTrimmed=false
    if ($LASTEXITCODE) { throw 'Self-contained publish failed' }
    Rename-Item -LiteralPath "$payload/MusicVault.Desktop.exe" -NewName MusicVault.exe
    $licenses = Join-Path $payload 'Licenses'
    $docs = Join-Path $payload 'Documentation'
    New-Item -Type Directory $licenses,$docs | Out-Null
    Copy-Item installer/Licenses/* -Destination $licenses
    foreach ($name in @('manual','architecture','acceptance','development','release-notes','review-m10') + (1..9 | ForEach-Object {"review-m$_"})) {
        Copy-Item -LiteralPath "docs/$name.md" -Destination $docs
    }
    New-Item -Type Directory "$payload/samples" | Out-Null
    Copy-Item samples/demo_songs.csv "$payload/samples/"
    $assets = Get-Content "$desktop/obj/project.assets.json" -Raw | ConvertFrom-Json -AsHashtable
    $notices = @{
        'microsoft.netcore.app.runtime.win-x64/10.0.16' = @('LICENSE.TXT','THIRD-PARTY-NOTICES.TXT')
        'microsoft.windowsdesktop.app.runtime.win-x64/10.0.16' = @('LICENSE')
        'bouncycastle.cryptography/2.7.0' = @('LICENSE.md')
        'system.io.hashing/10.0.16' = @('THIRD-PARTY-NOTICES.TXT')
    }
    foreach ($package in $notices.Keys) {
        foreach ($file in $notices[$package]) {
            $source = $assets.packageFolders.Keys | ForEach-Object {Join-Path $_ "$package/$file"} |
                Where-Object {Test-Path -LiteralPath $_} | Select-Object -First 1
            if (!$source) { throw "Missing notice $package/$file" }
            Copy-Item -LiteralPath $source -Destination "$licenses/$($package.Replace('/','-'))-$file"
        }
    }
    foreach ($file in 'MusicVault.exe','MusicVault.Desktop.dll','coreclr.dll','hostfxr.dll','PresentationFramework.dll','e_sqlite3.dll') {
        if (!(Test-Path -LiteralPath "$payload/$file" -PathType Leaf)) { throw "Missing $file" }
    }
    if (Get-ChildItem $payload -Force -Recurse | Where-Object { $_.LinkType -or $_.Name -match '^Data$|^(?!System\.Transactions\.Local\.dll$).*\.local\.|\.(db|sqlite|pfx|pdb|log)$' }) {
        throw 'Unexpected files in publish directory'
    }
    $compilerVersion = 'portable-only'
    if (!$PortableOnly) {
        if (!$Compiler) {
            $Compiler = @("$env:ProgramFiles\Inno Setup 6\ISCC.exe","${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe","$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe") |
                Where-Object {Test-Path -LiteralPath $_} | Select-Object -First 1
        }
        if (!$Compiler) { throw 'Supply -Compiler with the path to Inno Setup 6 ISCC.exe.' }
        $Compiler = (Resolve-Path -LiteralPath $Compiler).Path
        # ISCC.exe can report 0.0.0.0 in its Windows file metadata.
        # Query the actual compiler engine via a no-output setup script.
        $probe = Join-Path $stage 'version.iss'
        @('[Setup]','AppName=MusicVault','AppVersion=1','DefaultDirName={localappdata}\MusicVault','Output=no') |
            Set-Content -Encoding ascii $probe
        $banner = & $Compiler $probe | Out-String
        if ($LASTEXITCODE -or $banner -notmatch 'Compiler engine version:[^\r\n]*?(\d+\.\d+\.\d+)') {
            throw "Unable to identify Inno Setup engine. $banner"
        }
        $compilerVersion = $Matches[1]
    }
    "MusicVault $version | $commit | SDK $(dotnet --version) | PowerShell $($PSVersionTable.PSVersion) | ISCC $compilerVersion" |
        Tee-Object -FilePath "$payload/Build.txt"
    [IO.Compression.ZipFile]::CreateFromDirectory($payload, "$bundle/$prefix-win-x64-Portable.zip", 'Optimal', $true)
    if (!$PortableOnly) {
        & $Compiler /Q "/DPayload=$payload" "/DDestination=$bundle" "/DReleaseVersion=$version" installer/MusicVault.iss
        if ($LASTEXITCODE -or !(Test-Path "$bundle/$prefix-win-x64-Setup.exe")) { throw 'Setup compilation failed' }
    }
    Get-ChildItem $bundle -File | Sort-Object Name | ForEach-Object {
        "$( (Get-FileHash $_.FullName).Hash.ToLowerInvariant() )  $($_.Name)"
    } | Set-Content -Encoding ascii "$bundle/SHA256SUMS.txt"
    New-Item -ItemType Directory -Path $Output | Out-Null
    Copy-Item "$bundle/*" -Destination $Output
    Get-Content "$Output/SHA256SUMS.txt"
} finally { Pop-Location }
