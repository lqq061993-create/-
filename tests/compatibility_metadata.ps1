function Get-UndoCompatibilityMetadata {
    param([Parameter(Mandatory)][string]$GameInstallDir)
    $managed = $GameInstallDir
    if (-not (Test-Path -LiteralPath (Join-Path $managed 'Game.dll') -PathType Leaf)) {
        $managed = Join-Path $GameInstallDir 'Cities2_Data/Managed'
    }
    $cecil = Join-Path $managed 'Colossal.Mono.Cecil.dll'
    if (-not (Test-Path -LiteralPath $cecil -PathType Leaf)) {
        throw "缺少游戏附带的程序集校验工具：$cecil"
    }
    $library = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $cecil).Path)
    $reader = $library.GetTypes() | Where-Object Name -CEQ 'AssemblyDefinition' | Select-Object -First 1
    if (-not $reader) { throw '无法加载 Cecil 元数据读取器。' }

    $code = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot '../Core/Compatibility.cs')
    $version = [regex]::Match($code, 'VerifiedGameVersion\s*=\s*"([^"]+)"').Groups[1].Value
    $mvid = [regex]::Match($code, 'VerifiedGameMvid\s*=\s*"([A-F0-9]{32})"').Groups[1].Value
    $table = [regex]::Match($code, '(?s)s_RequiredTypes\s*=\s*\{(.*?)\n        \};').Groups[1].Value
    $groups = [regex]::Matches($table, '(?s)new\[\]\s*\{(.*?)\}')
    $groupNames = 'ActionCapture', 'ReverseDelete', 'UndoRebuild', 'UIAccess'
    if ($groups.Count -ne $groupNames.Count -or !$version -or !$mvid) { throw '兼容边界定义缺失。' }
    $required = [ordered]@{}
    $types = @{}
    for ($index = 0; $index -lt $groupNames.Count; $index++) {
        $required[$groupNames[$index]] = @(
            [regex]::Matches($groups[$index].Groups[1].Value, '"([^"]+)"') | ForEach-Object { $_.Groups[1].Value }
        )
    }

    $game = $reader::ReadAssembly((Resolve-Path -LiteralPath (Join-Path $managed 'Game.dll')).Path)
    try {
        $actualMvid = $game.MainModule.Mvid.ToString('N').ToUpperInvariant()
        $attribute = $game.CustomAttributes | Where-Object { $_.AttributeType.FullName -ceq 'Colossal.VersionInternalAttribute' } | Select-Object -First 1
        $actualVersion = if ($attribute) { [regex]::Match([string]$attribute.ConstructorArguments[0].Value, '^\d+\.\d+\.\d+f\d+').Value }
    } finally {
        $game.Dispose()
    }

    foreach ($name in 'Game', 'Unity.Entities', 'Colossal.Localization', 'Colossal.UI.Binding') {
        $assembly = $reader::ReadAssembly((Resolve-Path -LiteralPath (Join-Path $managed "$name.dll")).Path)
        try {
            foreach ($type in $assembly.MainModule.GetTypes()) {
                $types[$type.FullName] = @($type.Fields | ForEach-Object Name) + @($type.Methods | ForEach-Object Name)
            }
        } finally {
            $assembly.Dispose()
        }
    }

    $members = @{
        ActionCapture = @{ 'Game.SystemUpdatePhase' = 'ApplyTool', 'PostTool'; 'Game.Tools.Temp' = 'm_Original', 'm_Flags'; 'Game.Zones.Cell' = 'm_Zone' }
        ReverseDelete = @{ 'Unity.Entities.EntityCommandBuffer' = 'AddComponent', 'RemoveComponent'; 'Game.Net.ConnectedEdge' = 'm_Edge' }
        UndoRebuild = @{ 'Game.Tools.CreationDefinition' = 'm_Prefab', 'm_Flags'; 'Game.Tools.NetCourse' = 'm_Curve'; 'Game.Tools.ObjectDefinition' = 'm_Position'; 'Game.Net.SubNet' = 'm_SubNet' }
        UIAccess = @{ 'Game.Input.InputManager' = 'get_hasInputFieldFocus'; 'Colossal.UI.Binding.ValueBinding`1' = 'Update' }
    }
    $results = [ordered]@{}
    $targetMatches = $actualMvid -ceq $mvid -and $actualVersion -ceq $version
    foreach ($group in $groupNames) {
        $missing = @($required[$group] | Where-Object { -not $types.ContainsKey($_) })
        foreach ($type in $members[$group].Keys) {
            foreach ($member in $members[$group][$type]) {
                if ($types[$type] -cnotcontains $member) { $missing += "$type.$member" }
            }
        }
        $tier = if ($missing.Count) { 'Unavailable' } elseif ($targetMatches) { 'Verified' } else { 'PreviewOnly' }
        $results[$group] = [ordered]@{ Tier = $tier; Missing = $missing }
    }
    [pscustomobject]@{
        Reader = $reader
        ManagedDirectory = (Resolve-Path -LiteralPath $managed).Path
        GameMvid = $actualMvid
        GameVersion = $actualVersion
        TargetMvid = $mvid
        TargetVersion = $version
        Groups = $results
        Verified = $targetMatches -and @($results.Values | Where-Object { $_.Tier -ne 'Verified' }).Count -eq 0
    }
}
