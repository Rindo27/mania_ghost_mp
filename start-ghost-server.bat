@echo off
setlocal
cd /d "%~dp0server"
if not exist "GhostMpServer.exe" (
  echo GhostMpServer.exe is missing. Rebuild server\Program.cs first.
  pause
  exit /b 1
)
start "" "GhostMpServer.exe"
endlocal
