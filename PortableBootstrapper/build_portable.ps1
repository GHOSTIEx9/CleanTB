$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$buildDir = Join-Path $PSScriptRoot "build"
$fdDir = Join-Path $buildDir "fd"

New-Item -ItemType Directory -Force -Path $buildDir | Out-Null

Write-Host "[1/3] Publishing framework-dependent CleanTB payload..."
dotnet publish (Join-Path $root "CleanTB.csproj") -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false -o $fdDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

$rawExe = Join-Path $fdDir "CleanTB.exe"
$payloadBin = Join-Path $buildDir "payload.bin"

Write-Host "[2/3] Compressing payload with Windows LZMS..."
& (Join-Path $PSScriptRoot "pack_payload.ps1") -InputExe $rawExe -OutputBin $payloadBin

$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (!(Test-Path $csc)) {
    throw "csc.exe not found at $csc"
}

$outExe = Join-Path $root "CleanTB-Portable.exe"
$csFile = Join-Path $PSScriptRoot "bootstrap.cs"
$icoFile = Join-Path $root "app.ico"
$manifestFile = Join-Path $PSScriptRoot "bootstrap.manifest"

Write-Host "[3/3] Compiling 1-click CleanTB-Portable.exe -> $outExe"
& $csc /nologo /optimize+ /platform:x64 /target:winexe "/out:$outExe" "/win32icon:$icoFile" "/win32manifest:$manifestFile" "/resource:$payloadBin,payload.bin" /reference:System.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll $csFile
if ($LASTEXITCODE -ne 0) { throw "csc.exe build failed" }

Write-Host "Built CleanTB-Portable.exe ($((Get-Item $outExe).Length) bytes)"
