# Rebuilds the MCP server and puts the new exe where .mcp.json / ~/.claude.json point.
#
# A running server locks its exe, so the script stops any running TiaOpennessMcp.exe first. Claude Code starts the
# server again from the new exe on its next tool call, so no restart of Claude is needed for code changes.
# The tool schemas a session already loaded are not refreshed, so new or re-described parameters need a new session.
# After the build it runs register-allowlist.ps1, so TIA doesn't show its Openness firewall prompt for the new exe.
#
# Usage (from the repo root):  powershell -ExecutionPolicy Bypass -File scripts\deploy-local.ps1

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'TiaOpennessMcp.csproj'
$exe = Join-Path $root 'bin\Release\net48\TiaOpennessMcp.exe'

$running = Get-Process -Name 'TiaOpennessMcp' -ErrorAction SilentlyContinue
if ($running) {
    Write-Host "Stopping $($running.Count) running TiaOpennessMcp process(es) so the exe can be replaced..."
    $running | Stop-Process -Force
    Start-Sleep -Seconds 2
}

Write-Host 'Building Release...'
dotnet build $project -c Release
if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE; the previous exe is unchanged." }

if (-not (Test-Path $exe)) { throw "Expected $exe after the build; check the output path." }
$built = Get-Item $exe
Write-Host "Deployed $($built.FullName) (written $($built.LastWriteTime))."

# Register the new build in TIA's Openness AllowList so connecting doesn't show the TIA firewall prompt.
try {
    & (Join-Path $PSScriptRoot 'register-allowlist.ps1') -ExePath $exe
} catch {
    Write-Warning "AllowList not updated, so TIA will prompt on the next connect: $($_.Exception.Message)"
}
Write-Host 'Next tool call from Claude Code starts the new server. Start a new session to see changed tool schemas.'
