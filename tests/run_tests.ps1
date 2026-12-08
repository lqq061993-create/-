param([switch]$Offline, [string]$GameInstallDir = $env:CSII_INSTALLATIONPATH)

$ErrorActionPreference = 'Stop'
& dotnet run --project (Join-Path $PSScriptRoot 'UndoLastAction.Tests.csproj') -c Release --disable-build-servers
if ($LASTEXITCODE -ne 0) { throw '离线单元测试失败。' }
& (Join-Path $PSScriptRoot 'verify_version_sync.ps1')
if ($Offline) { return }
if (-not $GameInstallDir) { throw '请用 -GameInstallDir 指定游戏目录，或用 -Offline 运行离线测试。' }
$managed = $GameInstallDir
if (-not (Test-Path -LiteralPath (Join-Path $managed 'Game.dll') -PathType Leaf)) {
    $managed = Join-Path $GameInstallDir 'Cities2_Data/Managed'
}
foreach ($file in 'Game.dll', 'Unity.Mathematics.dll', 'Colossal.Mathematics.dll') {
    if (-not (Test-Path -LiteralPath (Join-Path $managed $file) -PathType Leaf)) {
        throw "游戏程序集缺失：$file"
    }
}
& dotnet run --project (Join-Path $PSScriptRoot 'UndoHarness.csproj') -c Release --disable-build-servers "-p:GameManagedDir=$managed"
if ($LASTEXITCODE -ne 0) { throw '回放仿真测试失败。' }
& (Join-Path $PSScriptRoot 'verify_compat_typenames.ps1') -GameInstallDir $managed
& (Join-Path $PSScriptRoot 'check_verification.ps1') -GameInstallDir $managed
