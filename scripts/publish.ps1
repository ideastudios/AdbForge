# 卓匠 AdbForge 发布脚本
# 用法：powershell -ExecutionPolicy Bypass -File scripts/publish.ps1 [-Version 0.6.0]
param(
    [string]$Version = "0.6.0",
    [switch]$SkipZip
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

Write-Host "==> 发布 AdbForge v$Version（自包含单文件）..." -ForegroundColor Cyan
dotnet publish src/AdbToolkit -c Release -r win-x64 --self-contained `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -p:Version=$Version
if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败" }

# 可选：代码签名（需要已安装 signtool 与证书）
# signtool sign /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 /a `
#     "src/AdbToolkit/bin/Release/net8.0-windows/win-x64/publish/AdbForge.exe"

if ($SkipZip) { Write-Host "==> 跳过打包 zip" -ForegroundColor Yellow; return }

$dist = Join-Path $root "dist"
if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }
New-Item $dist -ItemType Directory | Out-Null

$zipName = "AdbForge-$Version-portable.zip"
$zipPath = Join-Path $dist $zipName

Write-Host "==> 打包便携版 zip..." -ForegroundColor Cyan
Compress-Archive `
    -Path "src/AdbToolkit/bin/Release/net8.0-windows/win-x64/publish/*" `
    -DestinationPath $zipPath -Force

$sha = (Get-FileHash $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -Path (Join-Path $dist "SHA256SUMS.txt") -Value "$sha  $zipName" -Encoding ASCII

Write-Host "==> 完成！" -ForegroundColor Green
Write-Host "便携版：dist/$zipName"
Write-Host "SHA256：$sha"
Write-Host "安装包：iscc /DAppVersion=$Version installer/AdbToolkit.iss"
