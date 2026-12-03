$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$expected = @{
    'ggml-large-v3-turbo-q5_0.bin' = '394221709cd5ad1f40c46e6031ca61bce88931e6e088c188294c6d5a55ffa7e2'
    'ggml-large-v3-turbo-q8_0.bin' = '317eb69c11673c9de1e1f0d459b253999804ec71ac4c23c17ecf5fbe24e259a1'
}
$fail = 0
foreach ($name in $expected.Keys) {
    $path = Join-Path $root "Models\whisper\$name"
    if (-not (Test-Path $path)) { Write-Error "MISSING: $path"; $fail++; continue }
    $hash = (Get-FileHash -Algorithm SHA256 $path).Hash.ToLowerInvariant()
    if ($hash -ne $expected[$name]) { Write-Error "HASH MISMATCH: $name => $hash"; $fail++ }
    else { Write-Host "OK $name $hash" }
}
$trDir = Join-Path $root 'Models\translation'
$expectedTranslation = @{
    'Hy-MT3-1.8B-Q4_K_M.gguf' = 'bae6e591103654ff43ef0de7d1492f6e6df1f955505f6bb2cc52e86fc399a942'
}
$ggufs = @(Get-ChildItem $trDir -Filter '*.gguf' -ErrorAction SilentlyContinue)
if ($ggufs.Count -eq 0) { Write-Warning "Models/translation has no GGUF yet; translation model verification pending" }
else {
    foreach ($f in $ggufs) {
        $hash = (Get-FileHash -Algorithm SHA256 $f.FullName).Hash.ToLowerInvariant()
        if ($expectedTranslation.ContainsKey($f.Name)) {
            if ($hash -ne $expectedTranslation[$f.Name]) { Write-Error "HASH MISMATCH: $($f.Name) => $hash"; $fail++ }
            else { Write-Host "OK $($f.Name) $($f.Length) bytes SHA256=$hash" }
        }
        else { Write-Host "UNLISTED $($f.Name) $($f.Length) bytes SHA256=$hash" }
    }
}
if ($fail -gt 0) { throw "$fail model verification failed" }
Write-Host "ALL MODELS OK"
