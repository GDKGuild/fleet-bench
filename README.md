# Fleet Bench

Self-hosted hardware inventory, thermal benchmarking, and refurbishment lifecycle platform. Hybrid Rust + C# per `Plans\fleet_bench_architecture_implementation_plan.md`.

## Capabilities
- ASP.NET Core control plane on `127.0.0.1:5100` (net10.0), SQLite WAL schema, state-machine guards, audit log.
- Operator cookie sessions + antiforgery + login rate limit; agent bearer token for telemetry and `/ws/agent`.
- Identity sanitization (`MB-` / `MAC-` fallbacks), two-gate thermal policy, heartbeat miss tracking, ambient override.
- Fleet UI at `/pages/bench.html`: navigation rail, 3-column card grid, stage accents, `WATCH` / `Protected` pills, protected filter, bottom inspector, xterm dock.
- Dashboard, Policy workspace, Servers, Fileserver, About, and Settings pages; Caddy TLS config.
- `bench-worker-rs`: runtime AVX2+FMA / AVX / SSE2 stress dispatch, stop flag, and PTY shell CLI.
- `discovery-sidecar-rs`: Linux ARP sweeper emitting NDJSON host events over an AF_UNIX socket; `DiscoveryListenerService` ingests them and creates deduplicated `DISCOVERED` machines.
- `agent-linux-rs`: outbound WebSocket agent with SMBIOS/sysfs inventory, hwmon thermal reads, wrap-aware Intel RAPL power, stress dispatch, and telemetry POST.
- Policy workspace: thermal margins, poll/steady intervals, RAPL fallback rules, and ambient source from a device file, manual override, or 24.0 C fallback.
- `agent-win-cs`: Windows probe with WMI inventory and PawnIO-backed temperature/power sensors, delegating stress and shell sessions to the shared Rust worker.
- Inline shell: xterm.js ↔ operator-authenticated `/ws/machines/{id}/shell` ↔ `AgentSocketHub` ↔ agent worker, with resizable/collapsible rail and inspector.
- Fileserver: operator-protected PXE images, BIOS payload uploads, and benchmark logs under `/pages/fileserver.html`.

## Run

Double-click `run.bat` in this directory for the fastest local start. It builds and serves the app at `http://127.0.0.1:5100/pages/bench.html` with dev credentials `datrep` / `datrape`, agent token `test-agent-token`, and machine id `bench-01`. Close the console window to stop the server.

Or configure and start manually. Requires .NET 10 SDK. Set the required secrets before starting; requests that need a missing secret will fail until it is configured:

```powershell
cd Misc\fleet-bench\control-plane-cs
$env:FLEET_BENCH_OPERATOR_USER = 'datrep'
$env:FLEET_BENCH_OPERATOR_PASSWORD_HASH = (dotnet run -- hash-password 'datrape')
$env:FLEET_BENCH_AGENT_TOKEN = 'a-long-random-shared-secret'
$env:FLEET_BENCH_AGENT_MACHINE_ID = 'bench-01'
$env:FLEET_BENCH_DB_PATH = './fleet-bench.db'
dotnet run
```

For multiple agents, set `FLEET_BENCH_AGENT_TOKENS` instead of the single-token pair. Identity comes from the token; any `machine_id` query on `/ws/agent` is ignored.

```powershell
$env:FLEET_BENCH_AGENT_TOKENS = 'machine-a=tokenA;machine-b=tokenB'
```

Open `http://127.0.0.1:5100/pages/bench.html` directly, or run Caddy with `deploy/caddy/Caddyfile` for `https://bench.local`. Sign in with the operator credentials on the Bench page.

> [!WARNING]
> The dev credentials and token from `run.bat` are for local use only. Replace them before exposing the bench on a LAN.

Run `caddy trust` (or install Caddy's CA certificate) before browsing `https://bench.local`.

On a Linux bench controller with `CAP_NET_RAW`, start the discovery sidecar with the same absolute socket path the control plane uses (`run.bat` sets the repo-root `fleet-discovery.sock`):

```sh
FLEET_BENCH_DISCOVERY_SOCKET=/absolute/path/to/fleet-bench/fleet-discovery.sock \
  ./discovery-sidecar-rs/target/release/discovery-sidecar \
  --iface eth0 --subnet 192.168.1.0/24
```

On a PXE-booted Linux target, build the static agent and point `deploy/pxe/boot.ipxe` at the kernel, initramfs, and control-plane URL. The agent accepts the server and machine id from env vars or the `fleet_bench.server` / `fleet_bench.machine_id` kernel arguments. The token is not a kernel argument; inject it from a root-only environment or initramfs source:

```sh
FLEET_BENCH_URL=http://192.168.50.10:5100 \
FLEET_BENCH_AGENT_TOKEN=<shared token> \
FLEET_BENCH_MACHINE_ID=<machine id> \
  ./agent-linux-rs/target/x86_64-unknown-linux-musl/release/agent-linux-rs
```

Set `FLEET_BENCH_BIND_URL` to a LAN-facing address such as `http://0.0.0.0:5100` so agents can reach the control plane over plain HTTP (default `http://127.0.0.1:5100`, loopback only). Agent URLs must be `http://` or `ws://`; terminate TLS upstream (`wss://` is not compiled in).

Stress worker CLI (from the repo root): `cargo run --release --manifest-path bench-worker-rs\Cargo.toml -- stress --duration-sec 600 --steady-window-sec 120` (add `--isa AVX2_FMA|AVX|SSE2` to force a tier); `cargo run --release --manifest-path bench-worker-rs\Cargo.toml -- shell [--shell /bin/sh]` starts a PTY shell.

Ingest a telemetry sample (agent token required):

```powershell
$body = @{
  serial_number = 'SGH349PJGF'
  hostname = 'bench-01'
  agent_os = 'linux-pxe'
  agent_runtime = 'agent-linux-rs'
  run_type = 'STRESS'
  smbios = @{ manufacturer = 'Hewlett-Packard'; model = 'HP ProDesk 600 G1 SFF'; cpu_model = 'Intel(R) Core(TM) i7-4770 CPU @ 3.40GHz'; ram_total_gb = 12.0 }
  bench_metrics = @{ peak_temp_c = 97.0; steady_temp_c = 84.3; tj_max_c = 100.0; ambient_c = 26.6; power_telemetry_available = $true; sustained_power_w = 84.0; thermal_resistance_kw = 0.687; cooler_capacity_w = 85.0 }
} | ConvertTo-Json -Depth 6
Invoke-RestMethod -Method Post -Uri 'http://127.0.0.1:5100/api/v1/telemetry' -Headers @{ Authorization = "Bearer $env:FLEET_BENCH_AGENT_TOKEN" } -ContentType 'application/json' -Body $body
```

## Verify

```powershell
dotnet build control-plane-cs\ControlPlane.csproj
dotnet test tests\FleetBench.Tests.csproj
cargo test --manifest-path bench-worker-rs\Cargo.toml
cargo test --manifest-path discovery-sidecar-rs\Cargo.toml
cargo test --manifest-path agent-linux-rs\Cargo.toml
```

Cross-target checks (need `rustup target add x86_64-unknown-linux-musl x86_64-unknown-linux-gnu`):

```powershell
cargo check --manifest-path bench-worker-rs\Cargo.toml --target x86_64-unknown-linux-musl
cargo check --manifest-path discovery-sidecar-rs\Cargo.toml --target x86_64-unknown-linux-gnu
cargo check --manifest-path agent-linux-rs\Cargo.toml --target x86_64-unknown-linux-musl
```

## Notes

- `cpu_tdp_catalog.json` is seeded with the two CPUs named in the plan. Extend it with your fleet's models before relying on Gate 2.
- Set `FLEET_BENCH_AMBIENT_DEVICE` to a file that a serial/USB writer updates; a fresh reading wins over the manual override. A FIFO with no writer can block the first read, so use a regularly rewritten file.
- The browser uses Tailwind, Alpine.js, and xterm.js CDNs. Serve vendored copies if the bench VLAN has no internet access.
- Windows agent: build `bench-worker-rs.exe` with `cargo build --release --manifest-path bench-worker-rs\Cargo.toml`, then copy it beside `fleet-bench-agent.exe`.
