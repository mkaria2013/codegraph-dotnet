$ErrorActionPreference = "Stop"

$codeGraphRoot = Split-Path -Parent $PSScriptRoot
$extractorProject = Join-Path $codeGraphRoot "CodeGraph.Extractor\CodeGraph.Extractor.csproj"
$logDirectory = Join-Path $codeGraphRoot "logs"
New-Item -ItemType Directory -Force -Path $logDirectory | Out-Null
$logPath = Join-Path $logDirectory ("diff-{0:yyyy-MM-dd}.log" -f (Get-Date))

# Keep extractor aligned with Cursor MCP server wp-codegraph (catalog wp-codegraph, product wp).
$settingsPath = Join-Path $codeGraphRoot "appsettings.Local.json"
if (-not (Test-Path $settingsPath)) {
    $settingsPath = Join-Path $codeGraphRoot "appsettings.json"
}
$settingsJson = Get-Content -Raw -Path $settingsPath | ConvertFrom-Json
$connectionString = [string]$settingsJson.CodeGraph.ConnectionString
if ([string]::IsNullOrWhiteSpace($connectionString)) {
    throw "CodeGraph:ConnectionString is missing in $settingsPath."
}

$catalogMatch = [regex]::Match($connectionString, "(?i)(?:Initial Catalog|Database)\s*=\s*([^;]+)")
$catalog = if ($catalogMatch.Success) { $catalogMatch.Groups[1].Value.Trim() } else { "" }
if ($catalog -ne "wp-codegraph") {
    throw "CodeGraph diff refuses catalog '$catalog'. Expected 'wp-codegraph' (same DB as MCP wp-codegraph). Fix ConnectionString in appsettings.Local.json."
}
if ($settingsJson.CodeGraph.ProductId -ne "wp") {
    throw "CodeGraph diff refuses ProductId '$($settingsJson.CodeGraph.ProductId)'. Expected 'wp' (same product as MCP wp-codegraph)."
}

Push-Location $codeGraphRoot
try {
    Start-Transcript -Path $logPath -Append | Out-Null
    Write-Host "CodeGraph diff -> catalog=$catalog product=$($settingsJson.CodeGraph.ProductId) source=$($settingsJson.CodeGraph.SourceId)"
    dotnet run --project $extractorProject --configuration Release -- --diff
    if ($LASTEXITCODE -ne 0) {
        throw "CodeGraph diff failed with exit code $LASTEXITCODE."
    }
}
finally {
    Stop-Transcript -ErrorAction SilentlyContinue | Out-Null
    Pop-Location
}
