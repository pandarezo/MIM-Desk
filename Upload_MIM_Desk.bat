
@echo off
chcp 65001 >nul
title MIM Desk - GitHub Upload

cd /d "%~dp0"

echo ========================================
echo          MIM Desk - GitHub Upload
echo ========================================
echo.

echo [1/3] Проверка изменений...
git status --short

echo.
echo [2/3] Сохранение изменений...
git add .

git diff --cached --quiet
if %errorlevel% equ 0 (
    echo Нет новых изменений для загрузки.
    pause
    exit /b 0
)

set /p MESSAGE=Введите описание обновления: 
if "%MESSAGE%"=="" set "MESSAGE=Update MIM Desk"

git commit -m "%MESSAGE%"

if errorlevel 1 (
    echo ОШИБКА: Не удалось создать коммит.
    pause
    exit /b 1
)

echo.
echo [3/3] Загрузка на GitHub...
git push

if errorlevel 1 (
    echo.
    echo ОШИБКА: Загрузка не выполнена.
    pause
    exit /b 1
)

echo.
echo ========================================
echo       УСПЕШНО ЗАГРУЖЕНО НА GITHUB
echo ========================================
pause
