param([string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root 'artifacts/RoomLink-win-x64'
$zip = Join-Path $root 'artifacts/RoomLink-win-x64.zip'
Push-Location $root
try {
    dotnet test tests/RoomLink.Tests/RoomLink.Tests.csproj -c $Configuration --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed.' }
    if (Test-Path $out) { Remove-Item $out -Recurse -Force }
    dotnet publish src/RoomLink.Desktop/RoomLink.Desktop.csproj -c $Configuration -r win-x64 --self-contained true -p:PublishSingleFile=false -o $out --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
    Copy-Item (Join-Path $root 'docs/README-WINDOWS.txt') $out
    Copy-Item (Join-Path $root 'docs/WINDOWS-VALIDATION.md') $out
    Copy-Item (Join-Path $root 'docs/settings.example.json') $out
    Copy-Item (Join-Path $root 'docs/licenses') $out -Recurse
    Copy-Item (Join-Path $root 'docs/THIRD-PARTY-NOTICES.txt') $out
    Get-ChildItem $out -Filter '*.pdb' | Remove-Item
    if (Test-Path $zip) { Remove-Item $zip }
    Compress-Archive -Path "$out/*" -DestinationPath $zip
    Get-FileHash $zip -Algorithm SHA256
    Write-Host "Package: $zip"
} finally { Pop-Location }
