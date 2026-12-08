param([string]$GameInstallDir = $env:CSII_INSTALLATIONPATH)

$ErrorActionPreference = 'Stop'
if (-not $GameInstallDir) { throw '请用 -GameInstallDir 指定游戏安装目录或托管程序集目录。' }
$managed = $GameInstallDir
if (-not (Test-Path -LiteralPath (Join-Path $managed 'Game.dll') -PathType Leaf)) {
    $managed = Join-Path $GameInstallDir 'Cities2_Data/Managed'
}
if (-not (Test-Path -LiteralPath (Join-Path $managed 'Game.dll') -PathType Leaf)) {
    throw "没有找到游戏程序集 Game.dll：$managed"
}
$managed = (Resolve-Path -LiteralPath $managed).Path
$dist = Join-Path $PSScriptRoot 'dist'
$project = Join-Path $PSScriptRoot 'UndoLastAction.csproj'
$runtimeStage = Join-Path $dist '_runtime_stage'
& dotnet build $project -c Release --nologo -o $runtimeStage "-p:GameManagedDir=$managed"
if ($LASTEXITCODE -ne 0) { throw 'C# 编译失败。' }
foreach ($extension in 'dll', 'pdb') {
    Copy-Item -LiteralPath (Join-Path $runtimeStage "UndoLastAction.$extension") -Destination $dist -Force
}
Get-FileHash (Join-Path $dist 'UndoLastAction.dll') -Algorithm SHA256
