param([string]$UserDataPath = $env:CSII_USERDATAPATH)

$ErrorActionPreference = 'Stop'
if (Get-Process -Name Cities2 -ErrorAction SilentlyContinue) { throw '请先退出游戏。' }
if (-not $UserDataPath -and $env:USERPROFILE) {
    $UserDataPath = Join-Path $env:USERPROFILE 'AppData/LocalLow/Colossal Order/Cities Skylines II'
}
if (-not $UserDataPath) { throw '请用 -UserDataPath 指定实际的游戏用户数据目录。' }
$dist = Join-Path $PSScriptRoot 'dist'
$dll = Join-Path $dist 'UndoLastAction.dll'
$ui = Join-Path $dist '_ui_stage/Mods/UndoLastAction'
foreach ($required in $dll, (Join-Path $ui 'UndoLastAction.mjs'), (Join-Path $ui 'UndoLastAction.css')) {
    if (-not (Test-Path -LiteralPath $required -PathType Leaf)) { throw "请先构建：缺少 $required" }
}
$target = Join-Path $UserDataPath 'Mods/UndoLastAction'
$marker = Join-Path $target '.undolastaction-owned'
if ((Test-Path -LiteralPath $target) -and -not (Test-Path -LiteralPath $marker)) {
    throw "目录已存在且由其他方式管理：$target"
}
$hash = (Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash
$evidence = Join-Path $PSScriptRoot 'verification.json'
if (Test-Path -LiteralPath $evidence) {
    if ((Get-Content -LiteralPath $evidence -Raw | ConvertFrom-Json).ModHash -cne $hash) {
        throw '兼容校验报告对应其他构建，请重新校验。'
    }
}
New-Item -ItemType Directory -Force -Path $target | Out-Null
Set-Content -LiteralPath $marker -Value $hash -NoNewline
Copy-Item -LiteralPath $dll, (Join-Path $PSScriptRoot 'mod.json') -Destination $target -Force
Get-ChildItem -LiteralPath $ui | Copy-Item -Destination $target -Recurse -Force
if (Test-Path -LiteralPath $evidence) {
    Copy-Item -LiteralPath $evidence -Destination $target -Force
}
$target
