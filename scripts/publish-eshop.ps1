# Publish the eShopOnWeb demo graph to the CodeGraph Forge app (development).
# The secret comes from env CODEGRAPH_UPLOAD_SECRET or a hidden prompt. The URL comes from a local file, not the repo.
param([Parameter(Mandatory = $true)][string]$Solution, [string]$UrlFile = "$env:TEMP\cg-upload-url.txt")
$exe = Join-Path $PSScriptRoot '..\CodeGraph.McpServer\bin\Debug\net8.0\CodeGraph.exe'
$url = (Get-Content $UrlFile -Raw).Trim()
if (-not $env:CODEGRAPH_UPLOAD_SECRET) {
  $s = Read-Host 'Paste the upload secret (input is hidden)' -AsSecureString
  $env:CODEGRAPH_UPLOAD_SECRET = [Runtime.InteropServices.Marshal]::PtrToStringBSTR([Runtime.InteropServices.Marshal]::SecureStringToBSTR($s))
}
& $exe --publish --solution $Solution --product eshop --source eshop-web --url $url
