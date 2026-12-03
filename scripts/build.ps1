# Build Minimize Zotero To Tray 2.0
# 1. Compile the C# tray helper with the .NET Framework compiler.
# 2. Package addon/ as an XPI.

$ErrorActionPreference = "Stop"
$OutputEncoding = [Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$rootPath = Split-Path -Parent $PSScriptRoot
$addonPath = Join-Path $rootPath "addon"
$helperSource = Join-Path $rootPath "helper\ZoteroTrayHelper.cs"
$iconPath = Join-Path $addonPath "bin\zotero_128.ico"
$helperExe = Join-Path $addonPath "bin\ZoteroTrayHelper.exe"
$manifestPath = Join-Path $addonPath "manifest.json"

Write-Host "Minimize Zotero To Tray - build" -ForegroundColor Cyan

if (-not (Test-Path $manifestPath)) { throw "manifest.json not found" }
if (-not (Test-Path $helperSource)) { throw "helper source not found: $helperSource" }
if (-not (Test-Path $iconPath)) { throw "icon not found: $iconPath" }

$manifest = Get-Content $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
$version = $manifest.version
Write-Host "Version: $version" -ForegroundColor Green

# Locate the .NET Framework C# compiler (C# 5 is enough for the helper).
$cscCandidates = @(
    (Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"),
    (Join-Path $env:WINDIR "Microsoft.NET\Framework\v4.0.30319\csc.exe")
)
$csc = $cscCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $csc) { throw "csc.exe not found. Install .NET Framework 4.x." }
Write-Host "Compiler: $csc" -ForegroundColor Gray

Write-Host "Compiling tray helper..." -ForegroundColor Yellow
$cscArgs = @(
    "-nologo",
    "-target:winexe",
    "-optimize+",
    "-codepage:65001",
    "-out:`"$helperExe`"",
    "-r:System.dll",
    "-r:System.Core.dll",
    "-r:System.Windows.Forms.dll",
    "-r:System.Drawing.dll",
    "-r:System.Management.dll",
    "-win32icon:`"$iconPath`"",
    "-resource:`"$iconPath`",ZoteroTray.ico",
    "`"$helperSource`""
)
& $csc $cscArgs
if ($LASTEXITCODE -ne 0) { throw "C# compilation failed (exit $LASTEXITCODE)" }
if (-not (Test-Path $helperExe)) { throw "helper exe was not produced" }
Write-Host ("Helper: {0:N1} KB" -f ((Get-Item $helperExe).Length / 1KB)) -ForegroundColor Green

$outputName = "minimize-zotero-to-tray-$version.xpi"
$outputPath = Join-Path $rootPath $outputName
$tempZip = Join-Path $rootPath "temp_addon.zip"
if (Test-Path $outputPath) { Remove-Item $outputPath -Force }
if (Test-Path $tempZip) { Remove-Item $tempZip -Force }

Write-Host "Packaging XPI..." -ForegroundColor Yellow
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::Open($tempZip, "Create")
try {
    $files = Get-ChildItem -Path $addonPath -Recurse -File
    foreach ($file in $files) {
        $relative = $file.FullName.Substring($addonPath.Length + 1).Replace("\", "/")
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file.FullName, $relative) | Out-Null
        Write-Host "  $relative" -ForegroundColor Gray
    }
}
finally {
    $zip.Dispose()
}
Move-Item $tempZip $outputPath

# Verify the archive can be read and has the expected entries.
$check = [System.IO.Compression.ZipFile]::OpenRead($outputPath)
try {
    $names = $check.Entries | ForEach-Object { $_.FullName }
    foreach ($required in @("manifest.json", "bootstrap.js", "prefs.js", "preferences.xhtml", "bin/ZoteroTrayHelper.exe")) {
        if ($names -notcontains $required) { throw "XPI is missing $required" }
    }
}
finally {
    $check.Dispose()
}

Write-Host ""
Write-Host "Build complete: $outputPath" -ForegroundColor Green
Write-Host ("Size: {0:N1} KB" -f ((Get-Item $outputPath).Length / 1KB)) -ForegroundColor Gray
