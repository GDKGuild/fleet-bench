# discovery-sidecar

Linux-only ARP discovery sidecar for fleet-bench. It sends ARP who-has requests across a subnet, then emits one NDJSON line for each newly discovered host to an AF_UNIX socket.

## Requirements

- Linux with `CAP_NET_RAW`
- A control-plane listener on the configured Unix socket path

## Run

```powershell
cargo run --release -- --iface eth0 --subnet 192.168.1.0/24 --socket /run/fleet-bench/discovery.sock --interval-sec 300
```

`--socket` defaults to `/run/fleet-bench/discovery.sock`. `FLEET_BENCH_DISCOVERY_SOCKET` is used when `--socket` is absent.

## Event

```json
{"ip":"192.168.1.42","mac":"a0:d3:c1:14:8e:22","vendor":null,"model":null}
```

Each MAC is emitted once. If the socket is unavailable, the sidecar retries with bounded exponential backoff and keeps pending events until delivery succeeds.
