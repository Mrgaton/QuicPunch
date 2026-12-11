@echo off
cd /d "%~dp0"
pwsh -NoProfile -File "%~dp0scripts\release-beta.ps1" %*
if errorlevel 1 (echo. & echo La publicacion beta se ha detenido. Revisa el mensaje anterior.) else (echo. & echo Publicacion beta terminada.)
pause
