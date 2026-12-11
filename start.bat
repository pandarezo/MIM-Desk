
@echo off
chcp 65001 >nul
title RemoteDesk Launcher

setlocal

set "ROOT=%~dp0"
set "PROJECT="

echo =================================
echo       RemoteDesk Launcher
echo =================================
echo.
echo [1/4] Поиск последней версии...

for /f "usebackq delims=" %%V in (`powershell -NoProfile -Command "$dirs = Get-ChildItem -LiteralPath '%ROOT%' -Directory | Where-Object { $_.Name -match '^RemoteDesk_(\d+)\.(\d+)\.(\d+)$' } | Sort-Object { [version]($_.Name -replace '^RemoteDesk_', '') } -Descending; if ($dirs) { $dirs[0].FullName }"`) do set "VERSION_DIR=%%V"

if not defined VERSION_DIR (
    echo ОШИБКА: Папки версий не найдены.
    pause
    exit /b 1
)

echo Найдена папка: %VERSION_DIR%
echo.

echo [2/4] Поиск проекта...

for /f "usebackq delims=" %%P in (`powershell -NoProfile -Command "$f = Get-ChildItem -LiteralPath '%VERSION_DIR%' -Filter 'RemoteDesk.csproj' -File -Recurse | Select-Object -First 1; if ($f) { $f.FullName }"`) do set "PROJECT=%%P"

if not defined PROJECT (
    echo ОШИБКА: RemoteDesk.csproj не найден.
    pause
    exit /b 1
)

echo Проект: %PROJECT%
echo.

echo [3/4] Закрытие предыдущей версии...

taskkill /F /IM RemoteDesk.exe >nul 2>&1
timeout /t 2 /nobreak >nul

echo.
echo [4/4] Запуск RemoteDesk...

dotnet run --project "%PROJECT%"

echo.
echo RemoteDesk завершил работу.
echo Код завершения: %errorlevel%
pause
