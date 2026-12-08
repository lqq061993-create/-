param([Parameter(Mandatory)][string]$GameInstallDir)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'compatibility_metadata.ps1')
. (Join-Path $PSScriptRoot 'cecil_references.ps1')
$root = Split-Path -Parent $PSScriptRoot
$dll = Join-Path $root 'dist/UndoLastAction.dll'
if (-not (Test-Path -LiteralPath $dll -PathType Leaf)) { throw '请先构建 UndoLastAction.dll。' }

$metadata = Get-UndoCompatibilityMetadata -GameInstallDir $GameInstallDir
$reader = $metadata.Reader
$assemblyLoader = New-UndoAssemblyResolver -Reader $reader -ManagedDirectory $metadata.ManagedDirectory
$assembly = $null
try {
    $assembly = $reader::ReadAssembly((Resolve-Path -LiteralPath $dll).Path, $assemblyLoader.Parameters)
    $module = $assembly.MainModule
    $forbiddenRefs = @($module.AssemblyReferences | Where-Object { $_.Name -in 'BulkDelete', 'MarqueeDelete' })
    if ($assembly.Name.Name -cne 'UndoLastAction' -or $forbiddenRefs.Count -ne 0) { throw '程序集标识或独立依赖校验失败。' }
    foreach ($type in 'UndoPreApplySystem', 'UndoPostApplySystem', 'UndoReplaySystem', 'UndoUISystem') {
        if (-not $module.GetType("UndoLastAction.$type")) { throw "缺少游戏系统 $type" }
    }

    $target = $module.GetType('UndoLastAction.Compatibility')
    $compiledVersion = ($target.Fields | Where-Object { $_.Name -ceq 'VerifiedGameVersion' -and $_.IsLiteral }).Constant
    $compiledMvid = ($target.Fields | Where-Object { $_.Name -ceq 'VerifiedGameMvid' -and $_.IsLiteral }).Constant
    if ($compiledVersion -cne $metadata.TargetVersion -or $compiledMvid -cne $metadata.TargetMvid) {
        throw '模组程序集中的兼容目标与源码不一致。请重新构建。'
    }

    $references = Test-UndoAssemblyReferences -Module $module
} finally {
    if ($null -ne $assembly) { $assembly.Dispose() }
    $assemblyLoader.Resolver.Dispose()
}

$metadata.Groups | ConvertTo-Json -Depth 5
Write-Output "Cecil 已解析 $($references.ResolvedMembers) 个成员引用与 $($references.ResolvedTypes) 个类型引用。"
if ($references.Failures.Count -ne 0) {
    $details = $references.Failures | ForEach-Object { "[$($_.Kind)] $($_.Signature) — $($_.Reason)" }
    throw ("无法解析 $($references.Failures.Count) 个程序集引用：" + [Environment]::NewLine + ($details -join [Environment]::NewLine))
}
if ($references.ResolvedMembers -le 0 -or $references.ResolvedTypes -le 0) {
    throw 'Cecil 未读取到可校验的引用。'
}
if (-not $metadata.Verified) { throw "游戏兼容校验失败，MVID 为 $($metadata.GameMvid)。" }

[ordered]@{
    ModHash = (Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash
    GameHash = (Get-FileHash -LiteralPath (Join-Path $metadata.ManagedDirectory 'Game.dll') -Algorithm SHA256).Hash
    GameMvid = $metadata.GameMvid
    GameVersion = $metadata.GameVersion
    ResolvedMemberReferences = $references.ResolvedMembers
    ResolvedTypeReferences = $references.ResolvedTypes
    UnresolvedReferences = $references.Failures.Count
    Groups = $metadata.Groups
} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $root 'verification.json') -Encoding utf8
