param(
    [string]$OutDir = "release-v0.5"
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$releaseDir = Join-Path $root $OutDir

if (Test-Path $releaseDir) {
    Remove-Item -LiteralPath $releaseDir -Recurse -Force
}
New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null

Write-Host "=== 1. Running Release tests ==="
dotnet test (Join-Path $root "tests\Synapse.Tests\Synapse.Tests.csproj") -c Release
if ($LASTEXITCODE -ne 0) { throw "Tests failed!" }

Write-Host "=== 2. Publishing Synapse.Desktop (win-x64 self-contained single-file) ==="
dotnet publish (Join-Path $root "src\Synapse.Desktop\Synapse.Desktop.csproj") `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=None -p:DebugSymbols=false `
    -o $releaseDir
if ($LASTEXITCODE -ne 0) { throw "Desktop publish failed!" }

Write-Host "=== 3. Publishing Synapse.Bridge (win-x64 self-contained single-file) ==="
dotnet publish (Join-Path $root "src\Synapse.Bridge\Synapse.Bridge.csproj") `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=None -p:DebugSymbols=false `
    -o $releaseDir
if ($LASTEXITCODE -ne 0) { throw "Bridge publish failed!" }

Write-Host "=== 4. Generating SHA256SUMS.txt ==="
$sums = @()
foreach ($exe in @("Synapse.exe", "Synapse.Bridge.exe")) {
    $p = Join-Path $releaseDir $exe
    if (Test-Path $p) {
        $h = (Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash.ToLowerInvariant()
        $sz = (Get-Item -LiteralPath $p).Length
        $sums += "$h  $exe  ($sz bytes)"
    }
}
Set-Content -Path (Join-Path $releaseDir "SHA256SUMS.txt") -Value $sums -Encoding UTF8
Write-Host "=== RELEASE READY ==="
$sums | ForEach-Object { Write-Host $_ }
