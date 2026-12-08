param([Parameter(Mandatory)][string]$GameInstallDir)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'compatibility_metadata.ps1')
$root = Split-Path -Parent $PSScriptRoot
$metadata = Get-UndoCompatibilityMetadata -GameInstallDir $GameInstallDir
$record = Get-Content -LiteralPath (Join-Path $root 'verification.json') -Raw | ConvertFrom-Json
$hash = (Get-FileHash -LiteralPath (Join-Path $root 'dist/UndoLastAction.dll') -Algorithm SHA256).Hash
$gameHash = (Get-FileHash -LiteralPath (Join-Path $metadata.ManagedDirectory 'Game.dll') -Algorithm SHA256).Hash
if (-not $metadata.Verified -or $record.GameMvid -cne $metadata.GameMvid -or
    $record.GameVersion -cne $metadata.GameVersion -or $record.ModHash -cne $hash -or $record.GameHash -cne $gameHash) {
    throw '校验报告与当前游戏和构建不匹配。'
}
if ($record.ResolvedMemberReferences -le 0 -or $record.ResolvedTypeReferences -le 0 -or
    $null -eq $record.UnresolvedReferences -or $record.UnresolvedReferences -ne 0) {
    throw '校验报告缺少完整的 Cecil 成员与类型签名检查。请重新运行 verify_cecil.ps1。'
}
foreach ($group in $metadata.Groups.Keys) {
    if ($record.Groups.$group.Tier -cne 'Verified') { throw "$group 尚未通过验证。" }
}
Write-Output 'OK 构建哈希与目标游戏一致'
