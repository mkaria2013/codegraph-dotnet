# Publish any .NET solution graph to the CodeGraph Forge app.
# Usage: .\scripts\publish-solution.ps1 -Solution <path.sln> -Product <id> -Source <id> [-AllowPartial]
# The secret comes from env CODEGRAPH_UPLOAD_SECRET or a hidden prompt. The URL comes from a local file, not the repo.
param(
  [Parameter(Mandatory = $true)][string]$Solution,
  [Parameter(Mandatory = $true)][string]$Product,
  [Parameter(Mandatory = $true)][string]$Source,
  [string]$UrlFile = "$env:TEMP\cg-upload-url.txt",
  [switch]$AllowPartial
)
$exe = Join-Path $PSScriptRoot '..\CodeGraph.McpServer\bin\Release\net8.0\CodeGraph.exe'
if (-not (Test-Path $exe)) { throw "Build first: dotnet build CodeGraph.McpServer -c Release" }
$url = (Get-Content $UrlFile -Raw).Trim()
if (-not $env:CODEGRAPH_UPLOAD_SECRET) {
  $s = Read-Host 'Paste the upload secret (input is hidden)' -AsSecureString
  $env:CODEGRAPH_UPLOAD_SECRET = [Runtime.InteropServices.Marshal]::PtrToStringBSTR([Runtime.InteropServices.Marshal]::SecureStringToBSTR($s))
}
$cgArgs = @('--publish', '--solution', $Solution, '--product', $Product, '--source', $Source, '--url', $url)
if ($AllowPartial) { $cgArgs += '--allow-partial' }
$sw = [Diagnostics.Stopwatch]::StartNew()
& $exe @cgArgs
$code = $LASTEXITCODE
$sw.Stop()
Write-Host ("Publish finished with exit code {0} in {1:N1} s." -f $code, $sw.Elapsed.TotalSeconds)
