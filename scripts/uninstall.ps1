#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Unregisters Vimeu TSF IME profile and stops VimeuHost.exe.
#>
param(
    [string]$InstallDir = "$env:ProgramFiles\Vimeu"
)

$ErrorActionPreference = "Stop"

$regExe = Join-Path $InstallDir "vimeu-reg.exe"
if (Test-Path $regExe) {
    Write-Host "==> Unregistering TSF IME profile..."
    & $regExe unregister
} else {
    Write-Warning "$regExe not found. Attempting unregister via local build..."
    $repoRoot = Split-Path $PSScriptRoot -Parent
    dotnet run -c Release --project "$repoRoot\src\Tools\vimeu-reg" -- unregister
}

Write-Host "==> Stopping VimeuHost.exe..."
Get-Process -Name "VimeuHost" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 300

if (Test-Path $InstallDir) {
    Write-Host "==> Removing $InstallDir (locked DLLs, if any, will be cleaned up after sign-out)..."
    Remove-Item $InstallDir -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host "Uninstallation complete."
