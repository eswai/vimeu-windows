#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Installs Vimeu for Windows to Program Files, registers the TSF IME profile, and starts VimeuHost.exe.
#>
param(
    [string]$InstallDir = "$env:ProgramFiles\Vimeu",
    [string]$DistDir = (Join-Path (Split-Path $PSScriptRoot -Parent) "dist")
)

$ErrorActionPreference = "Stop"

if (-not (Test-Path "$DistDir\VimeuTip64.dll")) {
    throw "Missing $DistDir\VimeuTip64.dll. Run scripts\build-dist.ps1 first."
}
if (-not (Test-Path "$DistDir\VimeuHost.exe")) {
    throw "Missing $DistDir\VimeuHost.exe. Run scripts\build-dist.ps1 first."
}
if (-not (Test-Path "$DistDir\vimeu.dic")) {
    Write-Warning "vimeu.dic not found in $DistDir. Conversion will fall back to kana until vimeu.dic is copied into $InstallDir."
}

Write-Host "==> Stopping existing VimeuHost process (if running)..."
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
$stamp = Get-Date -Format "yyyyMMdd_HHmmss_fff"

# Rename VimeuHost.exe before stopping running processes so loaded VimeuTip.dll instances
# cannot auto-respawn VimeuHost.exe mid-copy and re-lock vimeu.dic / DLLs.
$existingHost = Join-Path $InstallDir "VimeuHost.exe"
$hostBackup = $null
if (Test-Path $existingHost) {
    $hostBackup = "$existingHost.old.$stamp"
    Move-Item $existingHost $hostBackup -Force
}

Get-Process -Name "VimeuHost" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 300

# Clean up any previously renamed .old* files that are no longer locked.
Get-ChildItem $InstallDir -Filter "*.old*" -ErrorAction SilentlyContinue | Where-Object { $_.FullName -ne $hostBackup } | ForEach-Object {
    Remove-Item $_.FullName -Force -ErrorAction SilentlyContinue
}
foreach ($legacy in @("VimeuTip.dll", "VimeuTip.pdb")) {
    $legacyPath = Join-Path $InstallDir $legacy
    if (Test-Path $legacyPath) { Remove-Item $legacyPath -Force -ErrorAction SilentlyContinue }
}

Write-Host "==> Copying files to $InstallDir ..."
$files = Get-ChildItem $DistDir -File | Sort-Object { $_.Name -ieq "VimeuHost.exe" }
foreach ($f in $files) {
    $target = Join-Path $InstallDir $f.Name
    $copied = $false
    for ($i = 0; $i -lt 4; $i++) {
        try {
            Copy-Item $f.FullName $target -Force
            $copied = $true
            break
        } catch {
            Get-Process -Name "VimeuHost" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
            Start-Sleep -Milliseconds 150
        }
    }
    if (-not $copied) {
        $backup = "$target.old.$stamp"
        Move-Item $target $backup -Force
        try {
            Copy-Item $f.FullName $target -Force
        } catch {
            if ((-not (Test-Path $target)) -and (Test-Path $backup)) {
                Move-Item $backup $target -Force
            }
            throw
        }
    }
}

if ($hostBackup -and (Test-Path $hostBackup)) {
    Remove-Item $hostBackup -Force -ErrorAction SilentlyContinue
}

Write-Host "==> Granting ALL APPLICATION PACKAGES (AppContainer) Read & Execute permissions..."
& icacls $InstallDir /grant "*S-1-15-2-1:(OI)(CI)(RX)" /T /Q | Out-Null

$regExe  = Join-Path $InstallDir "vimeu-reg.exe"
$dll64   = Join-Path $InstallDir "VimeuTip64.dll"
$dll32   = Join-Path $InstallDir "VimeuTip32.dll"
$iconIco = Join-Path $InstallDir "vimeu.ico"
$hostExe = Join-Path $InstallDir "VimeuHost.exe"

$regArgs = @("register", "--dll64", $dll64, "--host", $hostExe)
if (Test-Path $dll32) {
    $regArgs += @("--dll32", $dll32)
}
if (Test-Path $iconIco) {
    $regArgs += @("--icon", $iconIco)
}

Write-Host "==> Registering TSF IME profile..."
& $regExe @regArgs
if ($LASTEXITCODE -ne 0) {
    throw "vimeu-reg register failed with exit code $LASTEXITCODE"
}

Write-Host "==> Starting VimeuHost.exe..."
Start-Process -FilePath $hostExe

Write-Host ""
Write-Host "Installation complete!"
Write-Host "Select 'Vimeu' from the Windows language switcher (Win + Space) to start typing."
