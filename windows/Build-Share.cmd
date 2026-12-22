@echo off
rem Builds Amanu to give to someone else. Double-click it, or run:
rem   Build-Share.cmd            zip and installer
rem   Build-Share.cmd Zip        portable zip only
rem   Build-Share.cmd Installer  installer only
rem Add -SkipTests after the choice to skip the tests, or -NoSlovakModel to leave out the 700 MB Slovak model.
rem The setup guide (windows\guide) goes beside the packages. After you change
rem guide\setup-guide.src.html, rebuild Amanu-Setup-Guide.html and .docx with the clear-pages assembler.
setlocal
set "PACKAGE=%~1"
if "%PACKAGE%"=="" set "PACKAGE=Both"
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\Build-Share.ps1" -Package %PACKAGE% %2 %3
set "RESULT=%ERRORLEVEL%"
echo.
if not "%RESULT%"=="0" echo Build failed. Read the red text above.
pause
exit /b %RESULT%
