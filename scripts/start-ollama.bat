@echo off
setlocal
chcp 65001 >nul
set OLLAMA_URL=http://127.0.0.1:11434
set MODEL_NAME=hy-mt3
set MODELFILE=%~dp0..\Config\Modelfile.hy-mt3

REM 1. Start ollama serve if not already running
curl -s -o nul -m 2 %OLLAMA_URL%/api/tags >nul 2>&1
if %errorlevel%==0 (
    echo [OK] Ollama service already running.
) else (
    echo Starting Ollama service...
    start "" /min "ollama" serve
    timeout /t 3 /nobreak >nul
    curl -s -o nul -m 5 %OLLAMA_URL%/api/tags >nul 2>&1
    if not %errorlevel%==0 (
        echo [ERROR] Ollama service failed to start. Is Ollama installed and in PATH?
        pause
        exit /b 1
    )
    echo [OK] Ollama service started.
)

REM 2. Import translation model if missing
ollama list 2>nul | findstr /i "%MODEL_NAME%" >nul
if %errorlevel%==0 (
    echo [OK] Model %MODEL_NAME% already imported.
) else (
    echo Importing translation model %MODEL_NAME% (about 1.3 GB, one-time)...
    ollama create %MODEL_NAME% -f "%MODELFILE%"
    if errorlevel 1 (
        echo [ERROR] Model import failed. Check that Models\translation\Hy-MT3-1.8B-Q4_K_M.gguf exists.
        pause
        exit /b 1
    )
    echo [OK] Model %MODEL_NAME% imported.
)

REM 3. Warm up the model so the first caption is not slow
echo Warming up model %MODEL_NAME% ...
powershell -NoProfile -Command "$body=@{model='%MODEL_NAME%';prompt='你好';stream=$false;options=@{num_predict=4}}|ConvertTo-Json; try{$r=Invoke-RestMethod -Uri '%OLLAMA_URL%/api/generate' -Method Post -Body $body -ContentType 'application/json' -TimeoutSec 300; Write-Host '[OK] Model warm, ready for captions.'}catch{Write-Host '[ERROR] Warm-up failed:'$_.Exception.Message; exit 1}"
if errorlevel 1 (
    pause
    exit /b 1
)

echo.
echo All set. Start IPTV Desktop and click the caption button.
timeout /t 5 >nul
