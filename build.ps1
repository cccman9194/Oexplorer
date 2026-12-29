$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$env:Path = [System.Environment]::GetEnvironmentVariable("Path","Machine") + ";" + [System.Environment]::GetEnvironmentVariable("Path","User")

Write-Host "=== [1/3] Publishing Oexplorer.exe (win-x64 SingleFile Self-Contained) ===" -ForegroundColor Cyan
$pubDir = Join-Path $root "publish\win-x64"
if (Test-Path $pubDir) { Remove-Item $pubDir -Recurse -Force }

dotnet publish (Join-Path $root "src\Oexplorer.App\Oexplorer.App.csproj") `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $pubDir

if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed!" }

Write-Host "=== [2/3] Copying Oexplorer.exe to project root ===" -ForegroundColor Cyan
Copy-Item (Join-Path $pubDir "Oexplorer.exe") (Join-Path $root "Oexplorer.exe") -Force

Write-Host "=== [3/3] Building OexplorerSetup.exe via Inno Setup 6 ===" -ForegroundColor Cyan
$iscc = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1

if (-not $iscc) { throw "Inno Setup ISCC.exe not found!" }

& $iscc (Join-Path $root "installer\Oexplorer.iss")
if ($LASTEXITCODE -ne 0) { throw "Inno Setup build failed!" }

Write-Host "=== Build Complete ===" -ForegroundColor Green
Get-Item (Join-Path $root "Oexplorer.exe"), (Join-Path $root "OexplorerSetup.exe") | Format-Table Name, Length, LastWriteTime -AutoSize
