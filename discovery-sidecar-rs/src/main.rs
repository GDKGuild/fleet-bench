#![cfg_attr(not(target_os = "linux"), allow(dead_code))]

use std::collections::HashSet;
use std::env;
use std::net::Ipv4Addr;

use anyhow::{anyhow, bail, Context, Result};
use ipnet::Ipv4Net;
use serde::Serialize;

#[cfg(target_os = "linux")]
use std::collections::VecDeque;
#[cfg(target_os = "linux")]
use std::path::PathBuf;
#[cfg(target_os = "linux")]
use std::time::{Duration, Instant};
#[cfg(target_os = "linux")]
use tokio::io::AsyncWriteExt;
#[cfg(target_os = "linux")]
use tokio::net::UnixStream;
#[cfg(target_os = "linux")]
use tokio::time::timeout;

#[cfg(target_os = "linux")]
mod scanner;

const DEFAULT_SOCKET_PATH: &str = "/run/fleet-bench/discovery.sock";
const DEFAULT_INTERVAL_SEC: u64 = 300;
const SOCKET_ENV_VAR: &str = "FLEET_BENCH_DISCOVERY_SOCKET";
#[cfg(target_os = "linux")]
const CONNECT_TIMEOUT: Duration = Duration::from_secs(2);
#[cfg(target_os = "linux")]
const MAX_BACKOFF_SEC: u64 = 30;

#[derive(Debug)]
struct Config {
    iface: String,
    subnet: Ipv4Net,
    socket_path: String,
    interval_sec: u64,
}

#[derive(Serialize)]
struct DiscoveryEvent {
    ip: String,
    mac: String,
    vendor: Option<String>,
    model: Option<String>,
}

fn collect_new_events(
    hosts: Vec<(Ipv4Addr, String)>,
    known: &mut HashSet<(String, String)>,
) -> Vec<DiscoveryEvent> {
    hosts
        .into_iter()
        .filter_map(|(ip, mac)| {
            let ip = ip.to_string();
            known
                .insert((mac.clone(), ip.clone()))
                .then_some(DiscoveryEvent {
                    ip,
                    mac,
                    vendor: None,
                    model: None,
                })
        })
        .collect()
}

#[cfg(target_os = "linux")]
struct SocketWriter {
    path: PathBuf,
    stream: Option<UnixStream>,
    pending: VecDeque<String>,
    retry_at: Instant,
    backoff_sec: u64,
}

fn parse_args() -> Result<Config> {
    let socket_env = env::var(SOCKET_ENV_VAR).ok();
    let args = env::args_os().map(|arg| arg.to_string_lossy().into_owned());
    parse_args_from(args, socket_env.as_deref())
}

fn parse_args_from<I>(args: I, socket_env: Option<&str>) -> Result<Config>
where
    I: IntoIterator<Item = String>,
{
    let mut args = args.into_iter();
    let program_name = args
        .next()
        .unwrap_or_else(|| "discovery-sidecar".to_owned());

    let mut iface = None;
    let mut subnet = None;
    let mut socket_path = socket_env
        .map(str::to_owned)
        .unwrap_or_else(|| DEFAULT_SOCKET_PATH.to_owned());
    let mut socket_provided = false;
    let mut interval_sec = DEFAULT_INTERVAL_SEC;
    let mut interval_provided = false;

    while let Some(arg) = args.next() {
        match arg.as_str() {
            "--iface" => {
                if iface.is_some() {
                    bail!("--iface provided more than once");
                }
                iface = Some(take_value(&mut args, "--iface")?);
            }
            "--subnet" => {
                if subnet.is_some() {
                    bail!("--subnet provided more than once");
                }
                let subnet_text = take_value(&mut args, "--subnet")?;
                subnet = Some(
                    subnet_text
                        .parse::<Ipv4Net>()
                        .with_context(|| format!("invalid subnet {subnet_text:?}"))?,
                );
            }
            "--socket" => {
                if socket_provided {
                    bail!("--socket provided more than once");
                }
                socket_path = take_value(&mut args, "--socket")?;
                socket_provided = true;
            }
            "--interval-sec" => {
                if interval_provided {
                    bail!("--interval-sec provided more than once");
                }
                let interval_text = take_value(&mut args, "--interval-sec")?;
                interval_sec = interval_text
                    .parse::<u64>()
                    .with_context(|| format!("invalid interval {interval_text:?}"))?;
                if interval_sec == 0 {
                    bail!("--interval-sec must be greater than zero");
                }
                interval_provided = true;
            }
            _ => bail!("unknown argument {arg:?}"),
        }
    }

    let iface = iface.ok_or_else(|| {
        anyhow!("missing --iface; usage: {program_name} --iface <name> --subnet <ip/prefix>")
    })?;
    let subnet = subnet.ok_or_else(|| {
        anyhow!("missing --subnet; usage: {program_name} --iface <name> --subnet <ip/prefix>")
    })?;

    if iface.trim().is_empty() {
        bail!("--iface must not be empty");
    }
    if socket_path.trim().is_empty() {
        bail!("discovery socket path must not be empty");
    }

    Ok(Config {
        iface,
        subnet,
        socket_path,
        interval_sec,
    })
}

fn take_value<I>(args: &mut I, flag: &str) -> Result<String>
where
    I: Iterator<Item = String>,
{
    args.next()
        .with_context(|| format!("missing value for {flag}"))
}

#[cfg(target_os = "linux")]
impl SocketWriter {
    fn new(path: &str) -> Self {
        Self {
            path: PathBuf::from(path),
            stream: None,
            pending: VecDeque::new(),
            retry_at: Instant::now(),
            backoff_sec: 1,
        }
    }

    fn enqueue(&mut self, events: Vec<DiscoveryEvent>) -> Result<()> {
        for event in events {
            let line = serde_json::to_string(&event).context("serialize discovery event")?;
            self.pending.push_back(format!("{line}\n"));
        }
        Ok(())
    }

    async fn flush(&mut self) {
        while !self.pending.is_empty() {
            if self.stream.is_none() {
                if Instant::now() < self.retry_at {
                    return;
                }
                match self.connect().await {
                    Ok(stream) => {
                        self.stream = Some(stream);
                        self.backoff_sec = 1;
                    }
                    Err(error) => {
                        let delay = self.schedule_retry();
                        eprintln!(
                            "discovery socket {} unavailable: {error:#}; retrying in {delay}s",
                            self.path.display()
                        );
                        return;
                    }
                }
            }

            let line = match self.pending.front() {
                Some(line) => line.clone(),
                None => return,
            };
            let write_result = match self.stream.as_mut() {
                Some(stream) => timeout(CONNECT_TIMEOUT, stream.write_all(line.as_bytes())).await,
                None => return,
            };
            match write_result {
                Ok(Ok(())) => {
                    self.pending.pop_front();
                }
                Ok(Err(error)) => {
                    self.stream = None;
                    let delay = self.schedule_retry();
                    eprintln!(
                        "discovery socket {} write failed: {error:#}; retrying in {delay}s",
                        self.path.display()
                    );
                    return;
                }
                Err(_) => {
                    self.stream = None;
                    let delay = self.schedule_retry();
                    eprintln!(
                        "discovery socket {} write timed out after {}s; retrying in {delay}s",
                        self.path.display(),
                        CONNECT_TIMEOUT.as_secs()
                    );
                    return;
                }
            }
        }
    }

    async fn connect(&self) -> Result<UnixStream> {
        match timeout(CONNECT_TIMEOUT, UnixStream::connect(&self.path)).await {
            Ok(Ok(stream)) => Ok(stream),
            Ok(Err(error)) => {
                Err(error).with_context(|| format!("connect to {}", self.path.display()))
            }
            Err(_) => Err(anyhow!("timed out connecting to {}", self.path.display())),
        }
    }

    fn schedule_retry(&mut self) -> u64 {
        let delay = self.backoff_sec;
        self.retry_at = Instant::now() + Duration::from_secs(delay);
        self.backoff_sec = delay.saturating_mul(2).min(MAX_BACKOFF_SEC);
        delay
    }

    fn has_pending(&self) -> bool {
        !self.pending.is_empty()
    }
}

#[cfg(target_os = "linux")]
#[tokio::main]
async fn main() -> Result<()> {
    let config = parse_args()?;
    let sweep_iface = config.iface.clone();
    let subnet = config.subnet;
    let interval = Duration::from_secs(config.interval_sec);
    let mut known_hosts = HashSet::new();
    let mut writer = SocketWriter::new(&config.socket_path);

    loop {
        let iface = sweep_iface.clone();
        let hosts = tokio::task::spawn_blocking(move || scanner::arp_sweep(&iface, subnet))
            .await
            .context("join ARP sweep task")??;

        writer.enqueue(collect_new_events(hosts, &mut known_hosts))?;
        writer.flush().await;
        let wait = if writer.has_pending() {
            Duration::from_secs(1)
        } else {
            interval
        };
        tokio::time::sleep(wait).await;
    }
}

#[cfg(not(target_os = "linux"))]
fn main() {
    eprintln!(
        "discovery-sidecar requires Linux: AF_PACKET raw sockets and AF_UNIX sockets are unavailable on this platform."
    );
    std::process::exit(1);
}

#[cfg(test)]
mod tests {
    use super::*;

    fn args(values: &[&str]) -> Vec<String> {
        values.iter().map(|value| (*value).to_owned()).collect()
    }

    #[test]
    fn parses_required_flags_and_env_socket() {
        let config = parse_args_from(
            args(&[
                "discovery-sidecar",
                "--iface",
                "eth0",
                "--subnet",
                "192.168.1.0/24",
            ]),
            Some("/tmp/discovery.sock"),
        )
        .unwrap();

        assert_eq!(config.iface, "eth0");
        assert_eq!(config.subnet.to_string(), "192.168.1.0/24");
        assert_eq!(config.socket_path, "/tmp/discovery.sock");
        assert_eq!(config.interval_sec, 300);
    }

    #[test]
    fn cli_socket_overrides_env_and_interval_is_parsed() {
        let config = parse_args_from(
            args(&[
                "discovery-sidecar",
                "--iface",
                "eth1",
                "--subnet",
                "10.0.0.0/24",
                "--socket",
                "/run/custom.sock",
                "--interval-sec",
                "45",
            ]),
            Some("/tmp/discovery.sock"),
        )
        .unwrap();

        assert_eq!(config.socket_path, "/run/custom.sock");
        assert_eq!(config.interval_sec, 45);
    }

    #[test]
    fn rejects_duplicate_unknown_and_missing_value_flags() {
        let duplicate = parse_args_from(
            args(&[
                "discovery-sidecar",
                "--iface",
                "eth0",
                "--iface",
                "eth1",
                "--subnet",
                "192.168.1.0/24",
            ]),
            None,
        );
        let unknown = parse_args_from(args(&["discovery-sidecar", "--verbose"]), None);
        let missing_value = parse_args_from(
            args(&["discovery-sidecar", "--iface", "eth0", "--subnet"]),
            None,
        );

        assert!(duplicate.is_err());
        assert!(unknown.is_err());
        assert!(missing_value.is_err());
    }

    #[test]
    fn rejects_invalid_subnet_zero_interval_and_missing_required_flags() {
        let invalid_subnet = parse_args_from(
            args(&[
                "discovery-sidecar",
                "--iface",
                "eth0",
                "--subnet",
                "192.168.1.1",
            ]),
            None,
        );
        let zero_interval = parse_args_from(
            args(&[
                "discovery-sidecar",
                "--iface",
                "eth0",
                "--subnet",
                "192.168.1.0/24",
                "--interval-sec",
                "0",
            ]),
            None,
        );
        let missing_subnet = parse_args_from(args(&["discovery-sidecar", "--iface", "eth0"]), None);

        assert!(invalid_subnet.is_err());
        assert!(zero_interval.is_err());
        assert!(missing_subnet.is_err());
    }

    #[test]
    fn dedupe_uses_mac_and_ip() {
        let mut known = HashSet::new();
        let host = (
            Ipv4Addr::new(192, 168, 1, 42),
            "aa:bb:cc:dd:ee:ff".to_owned(),
        );

        assert_eq!(collect_new_events(vec![host.clone()], &mut known).len(), 1);
        assert!(collect_new_events(vec![host], &mut known).is_empty());

        let changed_ip = collect_new_events(
            vec![(
                Ipv4Addr::new(192, 168, 1, 43),
                "aa:bb:cc:dd:ee:ff".to_owned(),
            )],
            &mut known,
        );
        assert_eq!(changed_ip.len(), 1);
        assert_eq!(changed_ip[0].ip, "192.168.1.43");
    }

    #[test]
    fn event_json_matches_contract() {
        let event = DiscoveryEvent {
            ip: "192.168.1.42".to_owned(),
            mac: "a0:d3:c1:14:8e:22".to_owned(),
            vendor: None,
            model: None,
        };

        assert_eq!(
            serde_json::to_string(&event).unwrap(),
            "{\"ip\":\"192.168.1.42\",\"mac\":\"a0:d3:c1:14:8e:22\",\"vendor\":null,\"model\":null}"
        );
    }
}
