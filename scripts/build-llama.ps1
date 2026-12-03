$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$native = Join-Path $root 'Native\llama'
$cpuDir = Join-Path $native 'cpu'
$cudaDir = Join-Path $native 'cuda'
$tag = 'b12966'
$cpuZip = Join-Path $native "llama-$tag-bin-win-cpu-x64.zip"
$cudaZip = Join-Path $native "llama-$tag-bin-win-cuda-13.5-x64.zip"

New-Item -ItemType Directory -Force -Path $native | Out-Null

function Download-IfMissing([string]$Url, [string]$Path) {
    if (Test-Path $Path) { return }
    Write-Host "Downloading $Path ..."
    & curl.exe -L --retry 3 -o $Path $Url
    if ($LASTEXITCODE -ne 0) { throw "download failed: $Url" }
}

Download-IfMissing "https://github.com/ggml-org/llama.cpp/releases/download/$tag/llama-$tag-bin-win-cpu-x64.zip" $cpuZip
Download-IfMissing "https://github.com/ggml-org/llama.cpp/releases/download/$tag/llama-$tag-bin-win-cuda-13.5-x64.zip" $cudaZip

Write-Host ("CPU zip SHA256: {0}" -f (Get-FileHash -Algorithm SHA256 $cpuZip).Hash)
Write-Host ("CUDA zip SHA256: {0}" -f (Get-FileHash -Algorithm SHA256 $cudaZip).Hash)

New-Item -ItemType Directory -Force -Path $cpuDir, $cudaDir | Out-Null
Expand-Archive -Path $cpuZip -DestinationPath $cpuDir -Force
Expand-Archive -Path $cudaZip -DestinationPath $cudaDir -Force

if (-not (Test-Path (Join-Path $cpuDir 'llama-server.exe'))) { throw 'CPU llama-server missing after extraction' }
if (-not (Test-Path (Join-Path $cudaDir 'llama-server.exe'))) { throw 'CUDA llama-server missing after extraction' }
Write-Host "llama-server CPU ready: $cpuDir\llama-server.exe"
Write-Host "llama-server CUDA ready: $cudaDir\llama-server.exe"
