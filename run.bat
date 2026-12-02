@echo off
title Fleet Bench
setlocal
set "ROOT=%~dp0"
set "FLEET_BENCH_OPERATOR_USER=datrep"
set "FLEET_BENCH_OPERATOR_PASSWORD_HASH=$2a$11$eeJPloYl60YzzL1u0UOzcOru7p5BcXBQmeoY75YcaZT8riqJZpxKS"
set "FLEET_BENCH_AGENT_TOKEN=test-agent-token"
set "FLEET_BENCH_AGENT_MACHINE_ID=bench-01"
set "FLEET_BENCH_DISCOVERY_SOCKET=%ROOT%fleet-discovery.sock"
cd /d "%ROOT%control-plane-cs"
dotnet build
if errorlevel 1 goto :failed
echo Fleet Bench: http://127.0.0.1:5100/pages/bench.html
echo Operator: datrep / datrape    Agent token: test-agent-token    Machine id: bench-01
echo Close this window to stop the server.
bin\Debug\net10.0\ControlPlane.exe
:failed
pause
