# 编译设备端 helper（AppInfoHelper.java）→ dex jar，输出到 src/AdbToolkit/assets/appinfo-helper.jar
# 用法：powershell -ExecutionPolicy Bypass -File tools/device-helper/build.ps1 [-Sdk <Android SDK 目录>]
#
# helper 内容有变更时，同步递增 DeviceAppHelper.DeviceJar 里的版本号（v1 → v2），设备上的旧文件才会被替换。
param(
    [string]$Sdk = $(if ($env:ANDROID_HOME) { $env:ANDROID_HOME } else { $env:ANDROID_SDK_ROOT })
)

$ErrorActionPreference = "Stop"
if (-not $Sdk -or -not (Test-Path $Sdk)) { throw "找不到 Android SDK，请用 -Sdk 指定目录（或设置 ANDROID_HOME）" }

$javac = (Get-Command javac -ErrorAction SilentlyContinue).Source
if (-not $javac) { throw "找不到 javac，请确认 JDK 在 PATH 上" }

# 取最高的 build-tools 版本里的 d8
$buildTools = Get-ChildItem (Join-Path $Sdk "build-tools") -Directory |
    Where-Object { $_.Name -match '^\d+\.\d+\.\d+$' } |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
if (-not $buildTools) { throw "$Sdk\build-tools 下没有正式版本的 build-tools" }
$d8 = Join-Path $buildTools.FullName "d8.bat"

# helper 只用 API 28 及以前的公开接口，对着 28 编译可保证不误用更高版本的 API
$androidJar = Join-Path $Sdk "platforms\android-28\android.jar"
if (-not (Test-Path $androidJar)) { throw "缺少 platforms\android-28\android.jar，请用 SDK Manager 安装" }

$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$src = Join-Path $PSScriptRoot "AppInfoHelper.java"
$outJar = Join-Path $root "src\AdbToolkit\assets\appinfo-helper.jar"
$work = Join-Path ([System.IO.Path]::GetTempPath()) "adbforge-device-helper"
$classes = Join-Path $work "classes"

if (Test-Path $work) { Remove-Item $work -Recurse -Force }
New-Item $classes -ItemType Directory -Force | Out-Null

Write-Host "==> javac（--release 8）" -ForegroundColor Cyan
& $javac --release 8 -encoding UTF-8 -classpath $androidJar -d $classes $src
if ($LASTEXITCODE -ne 0) { throw "javac 失败" }

# d8 直接吃 .class，输出路径以 .jar 结尾时打包成 jar（CLASSPATH 需要 jar 形式）
$classFiles = Get-ChildItem $classes -Recurse -Filter *.class | ForEach-Object { $_.FullName }
Write-Host "==> d8 --min-api 21（$($buildTools.Name)）" -ForegroundColor Cyan
& $d8 --min-api 21 --lib $androidJar --output $outJar $classFiles
if ($LASTEXITCODE -ne 0) { throw "d8 失败" }

Remove-Item $work -Recurse -Force
$size = (Get-Item $outJar).Length
Write-Host "==> 完成：src/AdbToolkit/assets/appinfo-helper.jar（$size 字节）" -ForegroundColor Green
