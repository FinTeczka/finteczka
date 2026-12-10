@echo off
chcp 65001 >nul
setlocal
cd /d "%~dp0"

if "%ASPNETCORE_URLS%"=="" set "ASPNETCORE_URLS=http://localhost:8080"
for /f "tokens=1 delims=;" %%u in ("%ASPNETCORE_URLS%") do set "OPEN_URL=%%u"
set "OPEN_URL=%OPEN_URL:://0.0.0.0:=://localhost:%"
set "OPEN_URL=%OPEN_URL:://[::]:=//localhost:%"
set "OPEN_URL=%OPEN_URL:://+:=://localhost:%"
set "OPEN_URL=%OPEN_URL:://*=://localhost%"

title FinTeczka (%OPEN_URL%)
echo.
echo  FinTeczka uruchamia sie pod adresem: %OPEN_URL%
echo  Dane zapisuja sie w katalogu: %~dp0data
echo  Aby zamknac program, nacisnij Ctrl+C lub zamknij to okno.
echo.

start "" /b cmd /c "timeout /t 2 /nobreak >nul & start %OPEN_URL%"
"%~dp0FinTeczka.Web.exe" %*
if errorlevel 1 (
    echo.
    echo  Program zakonczyl sie bledem (kod %errorlevel%).
    echo  Sprawdz, czy adres %ASPNETCORE_URLS% nie jest zajety przez inny program.
    pause
)
