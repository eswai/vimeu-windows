<#
.SYNOPSIS
    Builds all Vimeu for Windows release binaries and assembles them into dist\
#>
$ErrorActionPreference = "Stop"
$repoRoot = Split-Path $PSScriptRoot -Parent
$distDir = Join-Path $repoRoot "dist"

New-Item -ItemType Directory -Force -Path $distDir | Out-Null

Write-Host "==> Publishing VimeuTip64.dll (win-x64 NativeAOT)..."
dotnet publish "$repoRoot\src\Vimeu.Tsf\Vimeu.Tsf.csproj" -c Release -r win-x64 /p:PublishAot=true --verbosity minimal
if ($LASTEXITCODE -ne 0) { throw "win-x64 NativeAOT publish failed" }
Copy-Item "$repoRoot\src\Vimeu.Tsf\bin\Release\net10.0-windows\win-x64\publish\VimeuTip.dll" "$distDir\VimeuTip64.dll" -Force

Write-Host "==> Attempting VimeuTip32.dll (win-x86 NativeAOT)..."
dotnet publish "$repoRoot\src\Vimeu.Tsf\Vimeu.Tsf.csproj" -c Release -r win-x86 /p:PublishAot=true --verbosity minimal
if ($LASTEXITCODE -eq 0 -and (Test-Path "$repoRoot\src\Vimeu.Tsf\bin\Release\net10.0-windows\win-x86\publish\VimeuTip.dll")) {
    Copy-Item "$repoRoot\src\Vimeu.Tsf\bin\Release\net10.0-windows\win-x86\publish\VimeuTip.dll" "$distDir\VimeuTip32.dll" -Force
} else {
    Write-Warning "win-x86 NativeAOT skipped (32-bit C++ build tools may not be installed)."
}

Write-Host "==> Publishing VimeuHost.exe (win-x64)..."
dotnet publish "$repoRoot\src\Vimeu.Host\Vimeu.Host.csproj" -c Release -r win-x64 --no-self-contained --verbosity minimal
if ($LASTEXITCODE -ne 0) { throw "VimeuHost publish failed" }
Copy-Item "$repoRoot\src\Vimeu.Host\bin\Release\net10.0-windows\win-x64\publish\*" $distDir -Recurse -Force

Write-Host "==> Publishing vimeu-reg.exe (win-x64)..."
dotnet publish "$repoRoot\src\Tools\vimeu-reg\vimeu-reg.csproj" -c Release -r win-x64 --no-self-contained --verbosity minimal
if ($LASTEXITCODE -ne 0) { throw "vimeu-reg publish failed" }
Copy-Item "$repoRoot\src\Tools\vimeu-reg\bin\Release\net10.0-windows\win-x64\publish\*" $distDir -Recurse -Force

# Remove any stale managed VimeuTip.dll/pdb from dist\ (only NativeAOT VimeuTip64/32.dll belong in dist\)
foreach ($stale in @("VimeuTip.dll", "VimeuTip.pdb")) {
    $stalePath = Join-Path $distDir $stale
    if (Test-Path $stalePath) { Remove-Item $stalePath -Force }
}

if (Test-Path "$repoRoot\dict\vimeu.dic") {
    Copy-Item "$repoRoot\dict\vimeu.dic" "$distDir\vimeu.dic" -Force
}
if (Test-Path "$repoRoot\Resources\vimeu.ico") {
    Copy-Item "$repoRoot\Resources\vimeu.ico" "$distDir\vimeu.ico" -Force
}
Copy-Item "$repoRoot\LICENSE" "$distDir\LICENSE" -Force
Copy-Item "$repoRoot\THIRD_PARTY_NOTICES.md" "$distDir\THIRD_PARTY_NOTICES.md" -Force

Write-Host "==> dist\ assembled successfully:"
Get-ChildItem $distDir | Select-Object Name, Length | Format-Table -AutoSize
