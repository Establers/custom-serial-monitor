@echo off
setlocal
pushd "%~dp0" || exit /b 1
if not exist "node_modules\ssh2\package.json" (
  call npm.cmd ci --omit=optional --ignore-scripts --no-audit --no-fund
  if errorlevel 1 goto failed
)
node server.cjs --connect
if errorlevel 1 goto failed
popd
exit /b 0
:failed
popd
pause
exit /b 1
