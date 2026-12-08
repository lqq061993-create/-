param([Parameter(Mandatory)][string]$GameInstallDir)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'compatibility_metadata.ps1')
$metadata = Get-UndoCompatibilityMetadata -GameInstallDir $GameInstallDir
$missing = @($metadata.Groups.Values | ForEach-Object { $_.Missing })
if ($missing.Count -gt 0) { throw ('缺少符号：' + ($missing -join '、')) }
Write-Output 'OK 四组符号'
