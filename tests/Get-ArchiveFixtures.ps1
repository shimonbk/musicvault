param([Parameter(Mandatory)][string]$Destination)
$ErrorActionPreference = 'Stop'
# Upstream parser test data, only read as bytes. Never launch or unpack fixture programs.
$base = 'https://raw.githubusercontent.com/adamhathcock/sharpcompress/e371252f3d312a6925d96bd20899a3b9ab98e7a5/tests/TestArchives/Archives'
$files = @('Rar4.rar','Rar5.rar','Rar.solid.rar','Rar.encrypted_filesAndHeader.rar','Rar5.encrypted_filesAndHeader.rar','Zip.zip64.zip')
foreach ($number in 1..6) { $files += "Rar.multi.solid.part0$number.rar" }
foreach ($number in 1..7) { $files += "Rar4.multi.part0$number.rar" }
New-Item -ItemType Directory -Force -Path $Destination | Out-Null
foreach ($file in $files) {
    $target = Join-Path $Destination $file
    if (-not (Test-Path -LiteralPath $target)) {
        Invoke-WebRequest "$base/$file" -OutFile $target -MaximumRetryCount 3
    }
}
$env:MV_TEST_ARCHIVES = (Resolve-Path $Destination).Path
