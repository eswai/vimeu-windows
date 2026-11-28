<#
.SYNOPSIS
    Builds dist\, compresses it into payload.zip, and publishes a single-file VimeuSetup.exe installer.
#>
$ErrorActionPreference = "Stop"
$repoRoot = Split-Path $PSScriptRoot -Parent
$distDir = Join-Path $repoRoot "dist"
$setupProjDir = Join-Path $repoRoot "src\Tools\Vimeu.Setup"
$payloadZip = Join-Path $setupProjDir "payload.zip"
$outDir = Join-Path $repoRoot "installer"

Write-Host "==> Step 1: Building dist\ ..."
& "$PSScriptRoot\build-dist.ps1"

Write-Host "==> Step 2: Packing dist\ into payload.zip ..."
if (Test-Path $payloadZip) { Remove-Item $payloadZip -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($distDir, $payloadZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)

Write-Host "==> Step 3: Publishing single-file VimeuSetup.exe ..."
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
try {
    dotnet publish "$setupProjDir\Vimeu.Setup.csproj" `
        -c Release -r win-x64 `
        --no-self-contained `
        /p:PublishSingleFile=true `
        /p:IncludeNativeLibrariesForSelfExtract=true `
        /p:DebugType=None `
        -o $outDir `
        --verbosity minimal
    if ($LASTEXITCODE -ne 0) { throw "VimeuSetup publish failed" }
} finally {
    if (Test-Path $payloadZip) { Remove-Item $payloadZip -Force }
}

Write-Host "==> Installer ready:"
Get-Item "$outDir\VimeuSetup.exe" | Select-Object FullName, Length | Format-Table -AutoSize
