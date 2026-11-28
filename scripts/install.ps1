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
Get-Process -Name "VimeuHost" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 300

Write-Host "==> Copying files to $InstallDir ..."
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null

# Clean up any previously renamed .old* DLLs that are no longer locked.
Get-ChildItem $InstallDir -Filter "*.old*" -ErrorAction SilentlyContinue | ForEach-Object {
    Remove-Item $_.FullName -Force -ErrorAction SilentlyContinue
}

# If VimeuTip64.dll / VimeuTip32.dll is currently loaded by running apps, Windows allows
# renaming it to a unique filename so the new DLL can be copied in place immediately.
$stamp = Get-Date -Format "yyyyMMdd_HHmmss_fff"
foreach ($dll in @("VimeuTip64.dll", "VimeuTip32.dll")) {
    $target = Join-Path $InstallDir $dll
    if (Test-Path $target) {
        $old = "$target.old.$stamp"
        Move-Item $target $old -Force
    }
}

Copy-Item "$DistDir\*" $InstallDir -Recurse -Force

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
