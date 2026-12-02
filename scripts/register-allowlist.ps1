# Adds the built MCP exe to the TIA Portal Openness AllowList, so TIA does not show the firewall prompt on connect.
#
# TIA matches an AllowList entry on path + modification date + SHA-256 hash, so every rebuild needs a new entry.
# This script overwrites the values in 19.0\Whitelist\TiaOpennessMcp.exe\Entry for the current exe and deletes any other
# entries (Entry (1), Entry (2), ... that TIA adds on "Yes to all"). Format per the Openness manual, section
# "TIA Portal Openness firewall".
#
# Runs without elevation: the TiaOpennessMcp.exe key has an explicit FullControl grant for BUILTIN\Brugere (Users).
# The script never deletes that key itself, because the grant lives on it and would be lost.
#
# Usage (from the repo root):  powershell -ExecutionPolicy Bypass -File scripts\register-allowlist.ps1

param([string]$ExePath)

$ErrorActionPreference = 'Stop'
if (-not $ExePath) { $ExePath = Join-Path (Split-Path -Parent $PSScriptRoot) 'bin\Release\net48\TiaOpennessMcp.exe' }
$exe = Get-Item $ExePath
# V19 layout (per the V19 manual, "TIA Portal Openness firewall"): a version-specific key and "Whitelist", not "AllowList".
$key = "HKLM:\SOFTWARE\Siemens\Automation\Openness\19.0\Whitelist\$($exe.Name)"

if (-not (Test-Path $key)) {
    throw "$key does not exist. Create it once as admin and give your user write access to it, then run this again."
}

$sha = [Security.Cryptography.SHA256]::Create()
try {
    $stream = $exe.OpenRead()
    try { $hash = [Convert]::ToBase64String($sha.ComputeHash($stream)) } finally { $stream.Dispose() }
} finally { $sha.Dispose() }
$date = $exe.LastWriteTimeUtc.ToString('yyyy/MM/dd HH:mm:ss.fff', [Globalization.CultureInfo]::InvariantCulture)

try {
    Get-ChildItem $key | Where-Object { $_.PSChildName -ne 'Entry' } | Remove-Item -Recurse -Force
    if (-not (Test-Path "$key\Entry")) { New-Item "$key\Entry" | Out-Null }
    Set-ItemProperty "$key\Entry" -Name Path -Value $exe.FullName -Type String
    Set-ItemProperty "$key\Entry" -Name DateModified -Value $date -Type String
    Set-ItemProperty "$key\Entry" -Name FileHash -Value $hash -Type String
} catch [System.Security.SecurityException], [System.UnauthorizedAccessException] {
    throw "No write access to $key. Give your user FullControl on that key (once, as admin). $($_.Exception.Message)"
}

$e = Get-ItemProperty "$key\Entry"
Write-Host "AllowList entry for $($exe.Name) updated ($((Get-ChildItem $key).Count) entry):"
Write-Host "  Path         $($e.Path)"
Write-Host "  DateModified $($e.DateModified)"
Write-Host "  FileHash     $($e.FileHash)"
