<#
.SYNOPSIS
  Reflects over the TIA Portal Openness DLLs to show what the API really exposes.

.DESCRIPTION
  The DLLs are the ground truth: if a method isn't here, it doesn't exist in this
  TIA version. Must run in Windows PowerShell 5.1 (powershell.exe), because the
  DLLs target .NET Framework 4.8.

.EXAMPLE
  # Every public member of a type (full or short name)
  powershell -NoProfile -File Inspect-Openness.ps1 -Type PlcTagComposition

.EXAMPLE
  # Find types and members whose name matches a regex, across all Openness DLLs
  powershell -NoProfile -File Inspect-Openness.ps1 -Search 'Move|Relocate'

.EXAMPLE
  # Limit a search to members of types in one namespace
  powershell -NoProfile -File Inspect-Openness.ps1 -Search 'Import' -Namespace 'Siemens.Engineering.SW.Tags'
#>
param(
    [string[]]$Type,
    [string]$Search,
    [string]$Namespace,
    [string]$ApiDir,
    [switch]$IncludeInherited
)

$ErrorActionPreference = 'Stop'

if (-not $ApiDir) { $ApiDir = $env:TIA_OPENNESS_API_DIR }
if (-not $ApiDir) {
    # V21+: ...\PublicAPI\V*\net48 ; V19: DLLs directly in ...\PublicAPI\V* (skip the *.AddIn folders)
    $ApiDir = @(Get-ChildItem 'C:\Program Files\Siemens\Automation\Portal V*\PublicAPI\V*' -Directory -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -notmatch 'AddIn' }) +
        @(Get-ChildItem 'C:\Program Files\Siemens\Automation\Portal V*\PublicAPI\V*\net48' -Directory -ErrorAction SilentlyContinue) |
        Where-Object { Test-Path (Join-Path $_.FullName 'Siemens.Engineering*.dll') } |
        # This repo targets V19: prefer it even when a newer TIA Portal is installed side by side.
        Sort-Object { $_.FullName -like '*Portal V19\PublicAPI\V19*' }, { [int]($_.FullName -replace '.*PublicAPI\\V(\d+).*', '$1') } -Descending |
        Select-Object -First 1 -ExpandProperty FullName
}
if (-not $ApiDir -or -not (Test-Path $ApiDir)) { throw "Openness API folder not found. Pass -ApiDir or set TIA_OPENNESS_API_DIR." }
Write-Output "API folder: $ApiDir"

$script:dir = $ApiDir
[AppDomain]::CurrentDomain.add_AssemblyResolve([ResolveEventHandler]{
    param($s, $e)
    $n = (New-Object Reflection.AssemblyName($e.Name)).Name
    $p = Join-Path $script:dir "$n.dll"
    if (Test-Path $p) { [Reflection.Assembly]::LoadFrom($p) } else { $null }
})

$types = foreach ($dll in Get-ChildItem $ApiDir -Filter 'Siemens.Engineering*.dll') {
    try {
        $asm = [Reflection.Assembly]::LoadFrom($dll.FullName)
        try { $asm.GetExportedTypes() } catch [Reflection.ReflectionTypeLoadException] { $_.Exception.Types | Where-Object { $_ } }
    } catch { Write-Warning "Could not load $($dll.Name): $($_.Exception.Message)" }
}

function Format-TypeName([Type]$t) {
    if (-not $t) { return '' }
    if ($t.IsGenericType) {
        $base = $t.Name -replace '`\d+$', ''
        return "$base<" + (($t.GetGenericArguments() | ForEach-Object { Format-TypeName $_ }) -join ', ') + '>'
    }
    return $t.Name
}

function Format-Member($m) {
    switch ($m.MemberType) {
        'Method' {
            $ps = ($m.GetParameters() | ForEach-Object { "$(Format-TypeName $_.ParameterType) $($_.Name)" }) -join ', '
            $gen = if ($m.IsGenericMethodDefinition) { '<' + (($m.GetGenericArguments() | ForEach-Object Name) -join ', ') + '>' } else { '' }
            $st = if ($m.IsStatic) { 'static ' } else { '' }
            "  M  $st$(Format-TypeName $m.ReturnType) $($m.Name)$gen($ps)"
        }
        'Property' {
            $acc = @(); if ($m.CanRead) { $acc += 'get' }; if ($m.CanWrite -and $m.GetSetMethod()) { $acc += 'set' }
            "  P  $(Format-TypeName $m.PropertyType) $($m.Name) { $($acc -join '; ') }"
        }
        'Field' { if ($m.DeclaringType.IsEnum) { "  F  $($m.Name) = $($m.GetRawConstantValue())" } else { "  F  $(Format-TypeName $m.FieldType) $($m.Name)" } }
        'Event' { "  E  $(Format-TypeName $m.EventHandlerType) $($m.Name)" }
        'Constructor' { "  C  .ctor(" + (($m.GetParameters() | ForEach-Object { "$(Format-TypeName $_.ParameterType) $($_.Name)" }) -join ', ') + ')' }
    }
}

$flags = [Reflection.BindingFlags]'Public,Instance,Static'
if (-not $IncludeInherited) { $flags = $flags -bor [Reflection.BindingFlags]::DeclaredOnly }
$skip = 'Equals', 'GetHashCode', 'ToString', 'GetType'

if ($Type) {
  # powershell -File passes "A,B" as one string, so split on commas too.
  foreach ($tn in ($Type -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })) {
    $found = @($types | Where-Object { $_.FullName -eq $tn -or $_.Name -eq $tn })
    if (-not $found) { $found = @($types | Where-Object { $_.FullName -like "*$tn*" }) }
    if (-not $found) { Write-Output ""; Write-Output "No public type matches '$tn'."; continue }
    if ($found.Count -gt 8) {
        Write-Output ""
        Write-Output "$($found.Count) types match '$tn'; be more specific:"
        $found | ForEach-Object { "  $($_.FullName)" }; continue
    }
    foreach ($t in $found) {
        $kind = if ($t.IsEnum) { 'enum' } elseif ($t.IsInterface) { 'interface' } elseif ($t.IsValueType) { 'struct' } else { 'class' }
        Write-Output ""
        Write-Output "$kind $($t.FullName)   [$($t.Assembly.GetName().Name)]"
        if ($t.BaseType -and $t.BaseType.FullName -ne 'System.Object') { Write-Output "  base: $($t.BaseType.FullName)" }
        $ifs = $t.GetInterfaces() | Where-Object { $_.FullName -like 'Siemens*' } | ForEach-Object Name
        if ($ifs) { Write-Output "  implements: $($ifs -join ', ')" }
        $t.GetMembers($flags) |
            Where-Object { $_.Name -notin $skip -and -not ($_.MemberType -eq 'Method' -and $_.IsSpecialName) } |
            Sort-Object MemberType, Name |
            ForEach-Object { Format-Member $_ }
    }
  }
  return
}

if ($Search) {
    $pool = if ($Namespace) { $types | Where-Object { $_.Namespace -like "$Namespace*" } } else { $types }
    $typeHits = $pool | Where-Object { $_.Name -match $Search }
    Write-Output ""
    Write-Output "## Types matching /$Search/: $(@($typeHits).Count)"
    $typeHits | Sort-Object FullName | ForEach-Object { "  $($_.FullName)" }

    Write-Output ""
    Write-Output "## Members matching /$Search/"
    $n = 0
    foreach ($t in ($pool | Sort-Object FullName)) {
        $ms = $t.GetMembers($flags -bor [Reflection.BindingFlags]::DeclaredOnly) |
            Where-Object { $_.Name -match $Search -and $_.Name -notin $skip -and -not ($_.MemberType -eq 'Method' -and $_.IsSpecialName) }
        if ($ms) {
            Write-Output "$($t.FullName)"
            $ms | Sort-Object Name | ForEach-Object { Format-Member $_ }
            $n += @($ms).Count
        }
    }
    Write-Output "($n members)"
    return
}

Write-Output "Give -Type <name> or -Search <regex>. See Get-Help $PSCommandPath -Examples."
