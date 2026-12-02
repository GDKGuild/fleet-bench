# Fleet Bench Windows agent

Outbound-only agent for `WS /ws/agent` and `POST /api/v1/telemetry`. Identity is bound to the token; the server ignores any `machine_id` query. Set `FLEET_BENCH_AGENT_TOKEN` and `FLEET_BENCH_MACHINE_ID` to match the control plane mapping (single-token mode uses `FLEET_BENCH_AGENT_MACHINE_ID`; multiple agents use `FLEET_BENCH_AGENT_TOKENS=machineId=token;...`).

Environment variables:

| Name | Required | Default |
| :--- | :--- | :--- |
| `FLEET_BENCH_URL` | Yes | – |
| `FLEET_BENCH_AGENT_TOKEN` | Yes | – |
| `FLEET_BENCH_MACHINE_ID` | Yes | – |
| `FLEET_BENCH_WORKER_PATH` | No | `bench-worker-rs.exe` beside the agent executable |

Only `http://` and `ws://` are accepted; TLS must be terminated upstream. Sensor access uses PawnIO-backed LibreHardwareMonitorLib 0.9.6. Unavailable sensor readings are reported as `null` and `power_telemetry_available` is `false`; no values are invented.

Build and test:

```powershell
dotnet build agent-win-cs/agent-win-cs.csproj
dotnet test agent-win-cs/tests/agent-win-cs.tests.csproj
cargo build --release --manifest-path bench-worker-rs\Cargo.toml
```

Copy `bench-worker-rs.exe` from `bench-worker-rs\target\release\` beside `fleet-bench-agent.exe` (or point `FLEET_BENCH_WORKER_PATH` at it).
