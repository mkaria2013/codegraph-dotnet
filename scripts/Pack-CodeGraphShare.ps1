# Packs a shareable CodeGraph folder zip (not single-file).
# Usage: from repo root → .\scripts\Pack-CodeGraphShare.ps1

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$outDir = Join-Path $root "publish\CodeGraph"
$zipPath = Join-Path $root "publish\CodeGraph.zip"

Write-Host "Publishing folder layout to $outDir ..."
Push-Location $root
try {
    dotnet publish CodeGraph.McpServer `
        -c Release `
        -r win-x64 `
        --self-contained true `
        -p:PublishSingleFile=false `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -o $outDir
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit $LASTEXITCODE"
    }
}
finally {
    Pop-Location
}

Copy-Item -Path (Join-Path $PSScriptRoot "SETUP-PROMPT.txt") -Destination (Join-Path $outDir "SETUP-PROMPT.txt") -Force

$localSettings = Join-Path $outDir "appsettings.Local.json"
if (Test-Path $localSettings) {
    Remove-Item $localSettings -Force
    Write-Host "Removed appsettings.Local.json (do not ship connection strings)."
}

$buildHost = Join-Path $outDir "BuildHost-netcore"
if (-not (Test-Path $buildHost)) {
    throw "BuildHost-netcore missing after publish. Do not use PublishSingleFile=true."
}

if (Test-Path $zipPath) {
    Remove-Item $zipPath -Force
}

Write-Host "Zipping to $zipPath ..."
Compress-Archive -Path (Join-Path $outDir "*") -DestinationPath $zipPath -Force

$exe = Get-Item (Join-Path $outDir "CodeGraph.exe")
Write-Host "OK: $($exe.FullName) ($([math]::Round($exe.Length/1MB,1)) MB)"
Write-Host "OK: $zipPath ($([math]::Round((Get-Item $zipPath).Length/1MB,1)) MB)"
Write-Host "Share the zip. Recipient: unzip, run setup prompt from README-codegraph.md, reload Cursor MCP."
