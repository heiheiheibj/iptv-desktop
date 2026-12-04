$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$native = Join-Path $root 'Native\whisper'
$buildOut = Join-Path $native 'build\bin\Release'
$tag = 'b5907'
$zip = Join-Path $native "whisper-$tag-bin-x64.zip"

New-Item -ItemType Directory -Force -Path $native, $buildOut | Out-Null

# Official prebuilt binaries ship multi-variant ggml CPU DLLs
# (ggml-cpu-haswell/sse42/zen4/...), selected at runtime -- safe on any x64 CPU.
if (-not (Test-Path $zip)) {
    Write-Host "Downloading whisper.cpp $tag official CPU build..."
    & curl.exe -L --retry 3 -o $zip "https://github.com/ggml-org/whisper.cpp/releases/download/$tag/whisper-bin-x64.zip"
    if ($LASTEXITCODE -ne 0) { throw "download failed: $LASTEXITCODE" }
}
Write-Host ("whisper zip SHA256: {0}" -f (Get-FileHash -Algorithm SHA256 $zip).Hash)

$tmp = Join-Path $native '_unpack'
if (Test-Path $tmp) { Remove-Item -LiteralPath $tmp -Recurse -Force }
Expand-Archive -Path $zip -DestinationPath $tmp -Force

$srcDir = Get-ChildItem $tmp -Directory | Select-Object -First 1
Copy-Item (Join-Path $srcDir.FullName '*') $buildOut -Recurse -Force
Remove-Item -LiteralPath $tmp -Recurse -Force

if (-not (Test-Path (Join-Path $buildOut 'whisper.dll'))) { throw 'whisper.dll missing after extraction' }
if (-not (Test-Path (Join-Path $buildOut 'ggml-cpu-haswell.dll'))) { throw 'ggml CPU variant DLLs missing' }
Write-Host "whisper.cpp official CPU x64 ready: $buildOut"
