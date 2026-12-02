@echo off
rem Copies the Slovak model that sits beside this file to where Amanu looks for it.
rem Amanu cannot download this model, because nobody publishes it in the format Amanu reads.
setlocal
set "MODEL=parakeet-tdt-0.6b-v3-sk-Q8_0.gguf"
set "TARGET=%LOCALAPPDATA%\Amanu Data\models"
if not exist "%~dp0%MODEL%" (
  echo %MODEL% is not next to this file. Put both in the same folder and try again.
  pause
  exit /b 1
)
if not exist "%TARGET%" mkdir "%TARGET%"
echo Copying the Slovak model, about 700 MB...
copy /y "%~dp0%MODEL%" "%TARGET%\%MODEL%" >nul
if errorlevel 1 (
  echo Copy failed. Quit Amanu from the tray icon and try again.
  pause
  exit /b 1
)
echo Done. The Slovak model is in %TARGET%
pause
