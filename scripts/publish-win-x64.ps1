param(
    [string]$Version = "0.1.0",
    [string]$OutputRoot = "$PSScriptRoot\..\dist"
)

$ErrorActionPreference = "Stop"
$RepoRoot = Resolve-Path "$PSScriptRoot\.."
$PublishDir = Join-Path $OutputRoot "MeridianDesk-$Version-win-x64"
$ZipPath = Join-Path $OutputRoot "MeridianDesk-$Version-win-x64.zip"

if (Test-Path $PublishDir) { Remove-Item -Recurse -Force $PublishDir }
if (Test-Path $ZipPath) { Remove-Item -Force $ZipPath }
New-Item -ItemType Directory -Force -Path $OutputRoot | Out-Null

Write-Host "Running test suite..."
dotnet test "$RepoRoot\tests\MeridianDesk.Tests\MeridianDesk.Tests.csproj" -c Release
if ($LASTEXITCODE -ne 0) { throw "Tests failed." }

Write-Host "Publishing self-contained win-x64..."
dotnet publish "$RepoRoot\src\MeridianDesk.App\MeridianDesk.App.csproj" `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -o $PublishDir
if ($LASTEXITCODE -ne 0) { throw "Publish failed." }

Copy-Item "$RepoRoot\LICENSE" $PublishDir -Force
Copy-Item "$RepoRoot\THIRD-PARTY-NOTICES.txt" $PublishDir -Force

if (-not (Test-Path "$PublishDir\e_sqlcipher.dll")) {
    throw "e_sqlcipher.dll missing from published output."
}
if (-not (Test-Path "$PublishDir\MeridianDesk.exe")) {
    throw "MeridianDesk.exe missing from published output."
}

Compress-Archive -Path "$PublishDir\*" -DestinationPath $ZipPath -Force
$hash = Get-FileHash $ZipPath -Algorithm SHA256
$sizeMb = [Math]::Round((Get-Item $ZipPath).Length / 1MB, 2)

Write-Host "Package ready: $ZipPath ($sizeMb MB)"
Write-Host "SHA256: $($hash.Hash)"
