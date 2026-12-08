$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$mod = Get-Content -LiteralPath (Join-Path $root 'mod.json') -Raw | ConvertFrom-Json
$ui = Get-Content -LiteralPath (Join-Path $root 'ui/mod.json') -Raw | ConvertFrom-Json
[xml]$project = Get-Content -LiteralPath (Join-Path $root 'UndoLastAction.csproj') -Raw
[xml]$publish = Get-Content -LiteralPath (Join-Path $root 'Properties/PublishConfiguration.xml') -Raw
$code = Get-Content -LiteralPath (Join-Path $root 'Core/Mod.cs') -Raw
$version = [regex]::Match($code, 'ModVersion\s*=\s*"([^"]+)"').Groups[1].Value
$name = [regex]::Match($code, 'DisplayName\s*=\s*"([^"]+)"').Groups[1].Value
if (-not $version -or $version -cne $mod.version -or $version -cne $ui.version -or
    $version -cne $project.Project.PropertyGroup.Version -or $version -cne $publish.Publish.ModVersion.Value) {
    throw '模组版本不一致。'
}
if (-not $name -or $name -cne $mod.displayName -or $name -cne $ui.displayName -or
    $name -cne $publish.Publish.DisplayName.Value -or $mod.id -cne $ui.id -or $mod.id -cne 'UndoLastAction') {
    throw '模组名称不一致。'
}
Write-Output "OK $name $version"
