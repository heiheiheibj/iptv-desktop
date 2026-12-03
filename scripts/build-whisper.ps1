$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$src = Join-Path $root 'Native\whisper\src'
$build = Join-Path $root 'Native\whisper\build'
$cmake = 'C:\Program Files\Microsoft Visual Studio\2022\Community\Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe'
$pin = '197887742188b0ca0368e350b6815e57a80e1375'

if (-not (Test-Path (Join-Path $src '.git'))) {
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $src) | Out-Null
    git clone --depth 1 https://github.com/ggml-org/whisper.cpp.git $src
    if ($LASTEXITCODE -ne 0) { throw "git clone failed: $LASTEXITCODE" }
}
$actual = (git -C $src rev-parse HEAD).Trim()
Write-Host "whisper.cpp revision: $actual (expected $pin)"

& $cmake -S $src -B $build -G 'Visual Studio 17 2022' -A x64 `
    -DBUILD_SHARED_LIBS=ON `
    -DWHISPER_BUILD_IS_DEV=OFF `
    -DWHISPER_BUILD_TESTS=OFF `
    -DWHISPER_BUILD_EXAMPLES=ON `
    -DWHISPER_BUILD_SERVER=OFF `
    -DGGML_CUDA=OFF
if ($LASTEXITCODE -ne 0) { throw "cmake configure failed: $LASTEXITCODE" }
& $cmake --build $build --config Release -j 4
if ($LASTEXITCODE -ne 0) { throw "cmake build failed: $LASTEXITCODE" }
Write-Host "whisper.cpp CPU x64 ready: $build\bin\Release"
