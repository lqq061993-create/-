<#
.SYNOPSIS
    Publish UndoLastAction to Paradox Mods.

.DESCRIPTION
    Stages a clean content folder (the same layout Mod.targets deploys to
    CSII_LOCALMODSPATH\<ModName>) and invokes the official ModPublisher.exe.

    The toolchain reads Properties\PublishConfiguration.xml for everything that
    ends up on the mod page: name, descriptions, thumbnail, tags, version.

    Three publish modes (mirrors the VS/Rider publish profiles):
      -Mode Publish     first upload, prints the ModId you must copy back
      -Mode NewVersion  ship an updated build under a new version number
      -Mode Update      only refresh the page metadata, no new files

.PARAMETER Mode
    Publish | NewVersion | Update

.PARAMETER Email
    PDX account email. Omit to let ModPublisher reuse the in-game login.

.PARAMETER DryRun
    Stage the content folder and record its hashes without uploading.

.EXAMPLE
    .\publish.ps1 -Mode Publish
    .\publish.ps1 -Mode NewVersion
    .\publish.ps1 -Mode Update
#>
[CmdletBinding()]
param(
    [ValidateSet('Publish', 'NewVersion', 'Update')]
    [string]$Mode = 'Publish',

    [string]$Email,
    [switch]$DryRun,
    [string]$GameInstallDir,
    [string]$StagePath,
    [string]$UiStagePath,
    [switch]$UseStaged
)

$ErrorActionPreference = 'Stop'
$name = 'UndoLastAction'
$root = $PSScriptRoot

# ---------------------------------------------------------------- toolchain
$install = $GameInstallDir
if (-not $install) {
    $install = 'D:\steam\steamapps\common\Cities Skylines II'
    if (-not (Test-Path -LiteralPath $install)) {
        $install = $env:CSII_INSTALLATIONPATH
        if (-not $install) {
            $install = [Environment]::GetEnvironmentVariable('CSII_INSTALLATIONPATH', 'User')
        }
    }
}
if (-not $install -or -not (Test-Path -LiteralPath $install)) {
    throw "Game installation not found. Set CSII_INSTALLATIONPATH or edit `$install in publish.ps1."
}

$publisher = Join-Path $install 'Cities2_Data\Content\Game\.ModdingToolchain\ModPublisher\ModPublisher.exe'
if (-not (Test-Path -LiteralPath $publisher)) {
    throw "ModPublisher.exe not found: $publisher`nInstall the Modding Toolchain from the in-game Options > Modding page."
}

if ($UseStaged -and ([string]::IsNullOrWhiteSpace($StagePath) -or $DryRun)) {
    throw "-UseStaged requires -StagePath and cannot be combined with -DryRun."
}
if (-not $StagePath) { $StagePath = Join-Path $root "publish\$name" }
if (-not $UiStagePath) { $UiStagePath = Join-Path $root "dist\_ui_stage" }
$stage = [IO.Path]::GetFullPath($StagePath)
$manifest = "$stage.sha256.json"
$sourceConfig = Join-Path $root 'Properties\PublishConfiguration.xml'
$metadata = "$stage.metadata"
$configPath = Join-Path $metadata 'Properties\PublishConfiguration.xml'

function Get-StageManifest {
    $hashes = [ordered]@{}
    foreach ($folder in @(@{ Name = 'content'; Path = $stage }, @{ Name = 'metadata'; Path = $metadata })) {
        foreach ($file in (Get-ChildItem -LiteralPath $folder.Path -Recurse -File -Force | Sort-Object FullName)) {
            $key = $folder.Name + '/' + [IO.Path]::GetRelativePath($folder.Path, $file.FullName).Replace('\', '/')
            $hashes[$key] = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
        }
    }
    return ($hashes | ConvertTo-Json -Compress)
}

if (-not $UseStaged) {
    # ------------------------------------------------------- preflight: build
    $dll = Join-Path $root "dist\$name.dll"
    $uiContent = Join-Path $UiStagePath "Mods\$name"
    $uiBundle = Join-Path $uiContent "$name.mjs"
    if (-not (Test-Path -LiteralPath $dll)) { throw "Missing $dll - run .\build.ps1 first." }
    if (-not (Test-Path -LiteralPath $uiBundle)) { throw "Missing UI bundle $uiBundle - run 'npm run build' in ui\ with CSII_USERDATAPATH set to dist\_ui_stage." }

    $versionSync = Join-Path $root 'tests\verify_version_sync.ps1'
    if (Test-Path -LiteralPath $versionSync) {
        $pwshCmd = Get-Command pwsh -ErrorAction SilentlyContinue
        $psExe = if ($null -ne $pwshCmd) { $pwshCmd.Source } else { (Get-Process -Id $PID).Path }
        & $psExe -NoProfile -ExecutionPolicy Bypass -File $versionSync
        if ($LASTEXITCODE -ne 0) { throw "Version mismatch across Mod.cs / mod.json / ui/mod.json / PublishConfiguration.xml." }
    }

    $dllItem = Get-Item -LiteralPath $dll
    $newerCs = Get-ChildItem -LiteralPath @('Core', 'Recording', 'Replay', 'Systems', 'Interop').ForEach({ Join-Path $root $_ }) -Recurse -Filter '*.cs' -File | Where-Object { $_.LastWriteTime -gt $dllItem.LastWriteTime }
    if ($newerCs) {
        throw "dist\$name.dll is older than C# source files ($($newerCs[0].Name)). Re-run .\build.ps1 first."
    }

    $uiBundleItem = Get-Item -LiteralPath $uiBundle
    $uiInputs = @()
    if (Test-Path -LiteralPath (Join-Path $root 'ui\mod.json')) { $uiInputs += Get-Item -LiteralPath (Join-Path $root 'ui\mod.json') }
    if (Test-Path -LiteralPath (Join-Path $root 'ui\src')) { $uiInputs += Get-ChildItem -LiteralPath (Join-Path $root 'ui\src') -Recurse -File }
    $newerUi = $uiInputs | Where-Object { $_.LastWriteTime -gt $uiBundleItem.LastWriteTime }
    if ($newerUi) {
        throw "UI bundle $uiBundle is older than UI sources ($($newerUi[0].Name)). Re-run 'npm run build' in ui\ with CSII_USERDATAPATH=$root\dist\_ui_stage."
    }

    if (-not (Test-Path -LiteralPath $sourceConfig)) { throw "Missing $sourceConfig" }

    [xml]$cfg = Get-Content -LiteralPath $sourceConfig -Raw -Encoding UTF8
    $modId = [string]$cfg.Publish.ModId.Value
    if ($Mode -ne 'Publish' -and [string]::IsNullOrWhiteSpace($modId)) {
        throw "Mode '$Mode' requires <ModId Value=`"...`"/> in PublishConfiguration.xml. Run -Mode Publish first and copy the printed Id back."
    }

    $mediaPaths = @($cfg.Publish.Thumbnail) + @($cfg.Publish.Screenshot) | Where-Object { $_ }
    foreach ($media in $mediaPaths) {
        $relative = [string]$media.Value
        if ([string]::IsNullOrWhiteSpace($relative) -or [IO.Path]::IsPathRooted($relative) -or
            ($relative -split '[/\\]') -contains '..') {
            throw "Publish media must use a path relative to the project: $relative"
        }
        if (-not (Test-Path -LiteralPath (Join-Path $root $relative) -PathType Leaf)) {
            throw "Publish media not found: $relative"
        }
    }

    # --------------------------------------------------- preflight: validations
    # ModPublisher hard-fails on any of these being empty; fail fast and clearly.
    $required = [ordered]@{
        DisplayName      = [string]$cfg.Publish.DisplayName.Value
        ShortDescription = [string]$cfg.Publish.ShortDescription.Value
        LongDescription  = ([string]$cfg.Publish.LongDescription).Trim()
        ModVersion       = [string]$cfg.Publish.ModVersion.Value
        GameVersion      = [string]$cfg.Publish.GameVersion.Value
    }
    $tags = @($cfg.Publish.Tag | ForEach-Object { [string]$_.Value } | Where-Object { $_ })
    if ($tags.Count -eq 0) { $required['Tag'] = '' }

    foreach ($k in $required.Keys) {
        if ([string]::IsNullOrWhiteSpace($required[$k])) {
            throw "PublishConfiguration.xml: <$k> must be set (ModPublisher requires it)."
        }
    }

}

if (-not $UseStaged) {
    foreach ($directory in $stage, $metadata) {
        if (Test-Path -LiteralPath $directory) {
            if ($PSBoundParameters.ContainsKey('StagePath')) { throw "Stage already exists: $directory" }
            Remove-Item -LiteralPath $directory -Recurse -Force
        }
    }
    if (-not (Test-Path -LiteralPath (Join-Path $uiContent "$name.css") -PathType Leaf)) {
        throw "Missing UI stylesheet in $uiContent"
    }
    New-Item -ItemType Directory -Force -Path $stage | Out-Null
    Copy-Item -LiteralPath $dll -Destination $stage
    $pdb = Join-Path $root "dist\$name.pdb"
    if (Test-Path -LiteralPath $pdb) { Copy-Item -LiteralPath $pdb -Destination $stage }
    Get-ChildItem -LiteralPath $uiContent -Force | Copy-Item -Destination $stage -Recurse
    Copy-Item -LiteralPath (Join-Path $root 'mod.json') -Destination $stage
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $configPath) | Out-Null
    Copy-Item -LiteralPath $sourceConfig -Destination $configPath
    foreach ($media in $mediaPaths) {
        $relative = [string]$media.Value
        $destination = Join-Path $metadata $relative
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destination) | Out-Null
        Copy-Item -LiteralPath (Join-Path $root $relative) -Destination $destination
    }
    $verification = Join-Path $root 'verification.json'
    if (Test-Path -LiteralPath $verification -PathType Leaf) {
        Copy-Item -LiteralPath $verification -Destination $metadata
    }

    Set-Content -LiteralPath $manifest -Value (Get-StageManifest) -Encoding UTF8
}

if ((Get-Content -LiteralPath $manifest -Raw).Trim() -cne (Get-StageManifest)) {
    throw "Staged content or publish configuration changed after validation: $stage"
}

$files = Get-ChildItem -LiteralPath $stage -Recurse -File
Write-Host ""
Write-Host "Content folder: $stage" -ForegroundColor Cyan
$files | ForEach-Object {
    Write-Host ("  {0,-44} {1,8:N0}" -f $_.FullName.Substring($stage.Length + 1), $_.Length)
}
Write-Host ("  {0,-44} {1,8:N0}" -f 'TOTAL', ($files | Measure-Object Length -Sum).Sum) -ForegroundColor Cyan

# -------------------------------------------------------------------- publish
$pubArgs = @($Mode, $configPath, '-c', $stage, '-v')
if ($Email)    { $pubArgs += @('-e', $Email) }

Write-Host ""
Write-Host "Mode: $Mode" -ForegroundColor Yellow
if ($DryRun) {
    Write-Host "Staged without uploading. Hash manifest: $manifest" -ForegroundColor Yellow
    exit 0
}

Write-Host "Launching ModPublisher..." -ForegroundColor Yellow
Push-Location -LiteralPath $metadata
try {
    & $publisher @pubArgs
    $code = $LASTEXITCODE
} finally {
    Pop-Location
}

Write-Host ""
if ($code -eq 0) {
    Write-Host "Publish finished (exit 0)." -ForegroundColor Green
    if ($Mode -eq 'Publish') {
        Write-Host ""
        Write-Host "Look for 'Mod published with Id=<number>' in the output above." -ForegroundColor Yellow
        Write-Host "Copy that number into Properties\PublishConfiguration.xml:" -ForegroundColor Yellow
        Write-Host '    <ModId Value="123456" />' -ForegroundColor Yellow
        Write-Host "It is required for 'NewVersion' and 'Update'." -ForegroundColor Yellow
    }
    Write-Host "Review and enable the mod at https://mods.paradoxplaza.com/ -> My mods" -ForegroundColor Green
} else {
    Write-Host "Publish FAILED (exit $code). See the ModPublisher output above." -ForegroundColor Red
}
exit $code
