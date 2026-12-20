@echo off
setlocal
pushd "%~dp0" || exit /b 1
chcp 65001 >nul
echo МАРС. Подготовка данных для показа на одном компьютере.
echo Требуются .NET SDK 9 и локальный PostgreSQL 17 или 18 (по умолчанию порт 5432).
echo Существующая база mars_presentation и настройки проекта не перезаписываются.
echo.
dotnet run --project src\Mars.Application --launch-profile Mars.Application -- prepare-demo %*
set "rc=%errorlevel%"
if "%rc%"=="0" echo Откройте Mars.sln и нажмите F5. Адрес сайта https://localhost:24887
popd
pause
exit /b %rc%
