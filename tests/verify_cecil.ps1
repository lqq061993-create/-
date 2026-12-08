param([Parameter(Mandatory)][string]$GameInstallDir)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'compatibility_metadata.ps1')
$root = Split-Path -Parent $PSScriptRoot
$dll = Join-Path $root 'dist/UndoLastAction.dll'
if (-not (Test-Path -LiteralPath $dll -PathType Leaf)) { throw '请先构建 UndoLastAction.dll。' }

$metadata = Get-UndoCompatibilityMetadata -GameInstallDir $GameInstallDir
$reader = $metadata.Reader
$module = $reader::ReadAssembly((Resolve-Path -LiteralPath $dll).Path)
try {
    $forbiddenRefs = @($module.MainModule.AssemblyReferences | Where-Object { $_.Name -in 'BulkDelete', 'MarqueeDelete' })
    if ($module.Name.Name -cne 'UndoLastAction' -or $forbiddenRefs.Count -ne 0) { throw '程序集标识或独立依赖校验失败。' }
    foreach ($type in 'UndoPreApplySystem', 'UndoPostApplySystem', 'UndoReplaySystem', 'UndoUISystem') {
        if (-not $module.MainModule.GetType("UndoLastAction.$type")) { throw "缺少游戏系统 $type" }
    }
} finally {
    $module.Dispose()
}
$metadata.Groups | ConvertTo-Json -Depth 5
if (-not $metadata.Verified) { throw "游戏兼容校验失败，MVID 为 $($metadata.GameMvid)。" }

[ordered]@{
    ModHash = (Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash
    GameMvid = $metadata.GameMvid
    GameVersion = $metadata.GameVersion
    Groups = $metadata.Groups
} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $root 'verification.json') -Encoding utf8
