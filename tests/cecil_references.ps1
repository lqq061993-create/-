function New-UndoAssemblyResolver {
    param(
        [Parameter(Mandatory)][type]$Reader,
        [Parameter(Mandatory)][string]$ManagedDirectory
    )

    $resolverType = $Reader.Assembly.GetType("$($Reader.Namespace).DefaultAssemblyResolver", $true)
    $parameterType = $Reader.Assembly.GetType("$($Reader.Namespace).ReaderParameters", $true)
    $resolver = [Activator]::CreateInstance($resolverType)
    foreach ($directory in $resolver.GetSearchDirectories()) {
        $resolver.RemoveSearchDirectory($directory)
    }
    $resolver.AddSearchDirectory($ManagedDirectory)
    $parameters = [Activator]::CreateInstance($parameterType)
    $parameters.AssemblyResolver = $resolver
    [pscustomobject]@{ Resolver = $resolver; Parameters = $parameters }
}

function Test-UndoAssemblyReferences {
    param([Parameter(Mandatory)]$Module)

    $failures = [Collections.Generic.List[object]]::new()
    $counts = [ordered]@{ Member = 0; Type = 0 }
    foreach ($kind in 'Member', 'Type') {
        $references = if ($kind -ceq 'Member') { $Module.GetMemberReferences() } else { $Module.GetTypeReferences() }
        foreach ($reference in $references) {
            try {
                $definition = $reference.Resolve()
                if ($null -eq $definition) { throw '目标程序集缺少匹配的签名。' }
                $counts[$kind]++
            } catch {
                $failures.Add([pscustomobject]@{
                    Kind = $kind
                    Signature = $reference.FullName
                    Reason = $_.Exception.Message
                })
            }
        }
    }
    [pscustomobject]@{
        ResolvedMembers = $counts.Member
        ResolvedTypes = $counts.Type
        Failures = $failures.ToArray()
    }
}
