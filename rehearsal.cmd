@echo off
cd /d "%~dp0"
docker compose -f docker-compose.yml -f training.yml up -d --build
if errorlevel 1 (
  echo Docker Compose could not start. Check Docker Desktop and the README.
  pause
  exit /b 1
)
for /L %%i in (1,1,45) do (
  curl.exe -fsS http://127.0.0.1:8080/queue -o NUL 2>NUL && goto ready
  timeout /t 1 /nobreak >NUL
)
docker compose logs --tail 30 app nginx
pause
exit /b 1
:ready
start "" http://127.0.0.1:8080/queue
start "" http://127.0.0.1:8090/
