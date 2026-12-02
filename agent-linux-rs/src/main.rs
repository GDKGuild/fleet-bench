mod sensors;
mod smbios;

use anyhow::{bail, Context, Result};
use bench_worker_rs::{detect_isa, run_stress_with_stop};
use futures_util::{SinkExt, StreamExt};
use serde::{Deserialize, Serialize};
use serde_json::json;
use smbios::SmbiosInfo;
use std::env;
use std::path::{Path, PathBuf};
use std::process::Stdio;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::time::Duration;
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::TcpStream;
use tokio::process::Command;
use tokio::sync::mpsc;
use tokio::task::JoinHandle;
use tokio::time::{sleep, sleep_until, timeout, Instant, MissedTickBehavior};
use tokio_tungstenite::tungstenite::client::IntoClientRequest;
use tokio_tungstenite::tungstenite::http::HeaderValue;
use tokio_tungstenite::tungstenite::Message;

const HEARTBEAT_INTERVAL: Duration = Duration::from_secs(30);
const HEARTBEAT_FRAME: &str = r#"{"type":"HEARTBEAT"}"#;
const CONNECT_MIN_DELAY: Duration = Duration::from_secs(1);
const CONNECT_MAX_DELAY: Duration = Duration::from_secs(30);
const SAMPLE_INTERVAL: Duration = Duration::from_secs(1);
const CAP_MARGIN_C: f64 = 15.0;
const MAX_DURATION_SEC: u64 = 86_400;
const MAX_SHELL_INPUT_BYTES: usize = 64 * 1024;
const SHELL_EVENT_CAPACITY: usize = 128;
const TELEMETRY_ATTEMPTS: u32 = 3;

#[derive(Clone, Debug)]
struct AgentConfig {
    base_url: String,
    token: String,
    machine_id: String,
}

#[derive(Clone, Copy, Debug, Deserialize, PartialEq)]
enum RunType {
    #[serde(rename = "STRESS")]
    Stress,
    #[serde(rename = "INVENTORY_ONLY")]
    InventoryOnly,
}

impl RunType {
    fn as_str(self) -> &'static str {
        match self {
            Self::Stress => "STRESS",
            Self::InventoryOnly => "INVENTORY_ONLY",
        }
    }
}

#[derive(Clone, Copy, Debug, Deserialize)]
enum AmbientSource {
    #[serde(rename = "usb_sensor")]
    UsbSensor,
    #[serde(rename = "manual_override")]
    ManualOverride,
    #[serde(rename = "default_fallback")]
    DefaultFallback,
}

impl AmbientSource {
    fn as_str(self) -> &'static str {
        match self {
            Self::UsbSensor => "usb_sensor",
            Self::ManualOverride => "manual_override",
            Self::DefaultFallback => "default_fallback",
        }
    }
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct StartBenchCommand {
    #[serde(rename = "type")]
    command_type: String,
    run_id: u64,
    run_type: RunType,
    duration_sec: u64,
    #[serde(default)]
    steady_window_sec: u64,
    ambient_c: Option<f64>,
    ambient_source: Option<AmbientSource>,
    #[serde(default)]
    capacity_ceiling_margin_c: Option<f64>,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct StartShellCommand {
    #[serde(rename = "type")]
    command_type: String,
    session_id: String,
    machine_id: String,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct ShellInputCommand {
    #[serde(rename = "type")]
    command_type: String,
    session_id: String,
    data: String,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct ShellCloseCommand {
    #[serde(rename = "type")]
    command_type: String,
    session_id: String,
}

#[derive(Debug, Deserialize)]
#[serde(untagged)]
enum AgentCommand {
    StartBench(StartBenchCommand),
    StartShell(StartShellCommand),
    ShellInput(ShellInputCommand),
    ShellClose(ShellCloseCommand),
}

#[derive(Debug)]
enum ShellEvent {
    Ready { session_id: String },
    Output { session_id: String, data: Vec<u8> },
    End { session_id: String },
}

#[derive(Debug)]
enum ControlEvent {
    BenchFailed {
        run_id: u64,
        reason: &'static str,
    },
    ShellError {
        session_id: String,
        reason: &'static str,
    },
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct BenchFailedFrame {
    #[serde(rename = "type")]
    frame_type: &'static str,
    run_id: u64,
    reason: &'static str,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct ShellErrorFrame<'a> {
    #[serde(rename = "type")]
    frame_type: &'static str,
    session_id: &'a str,
    reason: &'static str,
}

#[derive(Debug, Serialize)]
struct TelemetryPayload {
    machine_id: String,
    run_id: Option<u64>,
    serial_number: Option<String>,
    board_serial: Option<String>,
    hardware_fingerprint: Option<String>,
    product_uuid: Option<String>,
    mac_address: Option<String>,
    hostname: Option<String>,
    ip_address: Option<String>,
    agent_os: &'static str,
    agent_runtime: &'static str,
    run_type: &'static str,
    smbios: TelemetrySmbios,
    bench_metrics: Option<TelemetryMetrics>,
    telemetry_series: Option<Vec<TelemetrySample>>,
}

#[derive(Debug, Serialize)]
struct TelemetrySmbios {
    manufacturer: Option<String>,
    model: Option<String>,
    cpu_model: Option<String>,
    ram_total_gb: Option<f64>,
    bios_version: Option<String>,
    motherboard: Option<String>,
    ram_slots_json: Option<String>,
    storage_json: Option<String>,
    nics_json: Option<String>,
    os_license_info: Option<String>,
}

#[derive(Debug, Serialize)]
struct TelemetryMetrics {
    workload_isa: Option<&'static str>,
    duration_sec: u64,
    steady_window_sec: u64,
    peak_temp_c: Option<f64>,
    steady_temp_c: Option<f64>,
    tj_max_c: Option<f64>,
    ambient_c: Option<f64>,
    ambient_source: Option<&'static str>,
    power_telemetry_available: bool,
    sustained_power_w: Option<f64>,
    pl1_power_limit_w: Option<f64>,
    thermal_resistance_kw: Option<f64>,
    cooler_capacity_w: Option<f64>,
}

#[derive(Debug, Serialize)]
struct TelemetrySample {
    t_sec: u64,
    temp_c: f64,
    power_w: Option<f64>,
}

struct BenchDone {
    run_id: u64,
    result: Result<()>,
}

struct ShellController {
    session_id: String,
    input: mpsc::Sender<Vec<u8>>,
    close: mpsc::Sender<()>,
    task: JoinHandle<()>,
}

impl ShellController {
    fn request_close(&self) {
        match self.close.try_send(()) {
            Ok(()) => {}
            Err(mpsc::error::TrySendError::Full(())) => {
                eprintln!(
                    "warning: close already requested for shell {}",
                    self.session_id
                );
            }
            Err(mpsc::error::TrySendError::Closed(())) => {
                eprintln!("warning: shell {} task is already gone", self.session_id);
            }
        }
    }

    async fn finish(self) {
        if let Err(error) = self.task.await {
            eprintln!("warning: shell {} task failed: {error}", self.session_id);
        }
    }
}

#[tokio::main]
async fn main() -> Result<()> {
    let config = load_config()?;
    validate_config(&config)?;
    let mut delay = CONNECT_MIN_DELAY;

    loop {
        match run_session(&config).await {
            Ok(()) => {
                eprintln!("agent session ended; reconnecting");
                delay = CONNECT_MIN_DELAY;
            }
            Err(error) => eprintln!("warning: agent session failed: {error:#}"),
        }
        sleep(delay).await;
        delay = std::cmp::min(delay * 2, CONNECT_MAX_DELAY);
    }
}

fn load_config() -> Result<AgentConfig> {
    let cmdline = match std::fs::read_to_string("/proc/cmdline") {
        Ok(contents) => contents,
        Err(error) => {
            eprintln!("warning: cannot read /proc/cmdline: {error}");
            String::new()
        }
    };

    Ok(AgentConfig {
        base_url: required_value("FLEET_BENCH_URL", &cmdline, "fleet_bench.server")?,
        token: required_env_value("FLEET_BENCH_AGENT_TOKEN")?,
        machine_id: required_value("FLEET_BENCH_MACHINE_ID", &cmdline, "fleet_bench.machine_id")?,
    })
}

fn required_env_value(env_key: &str) -> Result<String> {
    match std::env::var(env_key) {
        Ok(value) if !value.trim().is_empty() => Ok(value.trim().to_owned()),
        _ => bail!("missing {env_key}"),
    }
}

fn required_value(env_key: &str, cmdline: &str, cmdline_key: &str) -> Result<String> {
    if let Ok(value) = std::env::var(env_key) {
        let trimmed = value.trim();
        if !trimmed.is_empty() {
            return Ok(trimmed.to_owned());
        }
    }
    if let Some(value) = cmdline_value(cmdline, cmdline_key) {
        let trimmed = value.trim();
        if !trimmed.is_empty() {
            return Ok(trimmed.to_owned());
        }
    }
    bail!("missing {env_key} (or {cmdline_key} on the kernel cmdline)")
}

fn cmdline_value<'a>(cmdline: &'a str, key: &str) -> Option<&'a str> {
    let prefix = format!("{key}=");
    cmdline
        .split_whitespace()
        .find_map(|token| token.strip_prefix(&prefix))
}

fn validate_config(config: &AgentConfig) -> Result<()> {
    websocket_url(config)?;
    http_target(&config.base_url)?;
    HeaderValue::from_str(&format!("Bearer {}", config.token))
        .context("agent token is not a valid header value")?;
    Ok(())
}

fn http_base_url(base_url: &str) -> Result<String> {
    let trimmed = base_url.trim_end_matches('/');
    let rest = if let Some(rest) = trimmed.strip_prefix("http://") {
        rest
    } else if let Some(rest) = trimmed.strip_prefix("ws://") {
        rest
    } else if trimmed.starts_with("https://") || trimmed.starts_with("wss://") {
        bail!("FLEET_BENCH_URL uses TLS; terminate TLS upstream and use http:// or ws://")
    } else {
        bail!("FLEET_BENCH_URL must start with http:// or ws://")
    };
    if rest.trim().is_empty() {
        bail!("FLEET_BENCH_URL has no host")
    }
    Ok(format!("http://{rest}"))
}

fn websocket_url(config: &AgentConfig) -> Result<String> {
    let base = http_base_url(&config.base_url)?;
    Ok(format!(
        "{}/ws/agent?machine_id={}",
        base.replacen("http://", "ws://", 1),
        percent_encode(&config.machine_id)
    ))
}

fn percent_encode(value: &str) -> String {
    let mut encoded = String::with_capacity(value.len());
    for byte in value.bytes() {
        match byte {
            b'A'..=b'Z' | b'a'..=b'z' | b'0'..=b'9' | b'-' | b'_' | b'.' | b'~' => {
                encoded.push(char::from(byte))
            }
            _ => encoded.push_str(&format!("%{byte:02X}")),
        }
    }
    encoded
}

fn http_target(base_url: &str) -> Result<(String, u16, String)> {
    let base = http_base_url(base_url)?;
    let authority_path = base.strip_prefix("http://").unwrap_or("");
    let (authority, prefix) = match authority_path.split_once('/') {
        Some((authority, path)) => (authority, format!("/{path}")),
        None => (authority_path, String::new()),
    };
    let (host, port) = match authority.rsplit_once(':') {
        Some((host, port)) if port.chars().all(|character| character.is_ascii_digit()) => (
            host,
            port.parse::<u16>()
                .context("FLEET_BENCH_URL has an invalid port")?,
        ),
        _ => (authority, 80),
    };
    if host.is_empty() {
        bail!("FLEET_BENCH_URL has no host")
    }
    Ok((host.to_owned(), port, prefix))
}

async fn run_session(config: &AgentConfig) -> Result<()> {
    let identity = smbios::collect(Path::new("/"));
    let url = websocket_url(config)?;
    let mut request = url
        .clone()
        .into_client_request()
        .context("invalid WebSocket request URL")?;
    let authorization = HeaderValue::from_str(&format!("Bearer {}", config.token))
        .context("agent token is not a valid header value")?;
    request.headers_mut().insert("authorization", authorization);

    let (socket, _) = tokio_tungstenite::connect_async(request)
        .await
        .with_context(|| format!("cannot connect to {url}"))?;
    eprintln!("connected to {url}");

    post_telemetry(config, &identity, RunType::InventoryOnly, None, None, None).await?;

    let (mut sink, mut stream) = socket.split();
    let mut heartbeat = tokio::time::interval(HEARTBEAT_INTERVAL);
    heartbeat.set_missed_tick_behavior(MissedTickBehavior::Delay);
    let (done_tx, mut done_rx) = mpsc::channel::<BenchDone>(8);
    let (shell_event_tx, mut shell_event_rx) = mpsc::channel::<ShellEvent>(SHELL_EVENT_CAPACITY);
    let (control_tx, mut control_rx) = mpsc::unbounded_channel::<ControlEvent>();
    let mut state = SessionState {
        done_tx,
        shell_events: shell_event_tx,
        control: control_tx,
        busy: Arc::new(AtomicBool::new(false)),
        stop: None,
        shell: None,
    };

    loop {
        tokio::select! {
            message = stream.next() => match message {
                Some(Ok(Message::Text(text))) => handle_command(
                    text.as_str(),
                    config,
                    &identity,
                    &mut state,
                ),
                Some(Ok(Message::Ping(payload))) => {
                    sink.send(Message::Pong(payload)).await.context("send WebSocket pong")?;
                }
                Some(Ok(Message::Close(_))) | None => {
                    stop_active_run(&state.stop);
                    close_shell(&state.shell);
                    break;
                }
                Some(Ok(other)) => eprintln!("warning: ignoring WebSocket frame {other:?}"),
                Some(Err(error)) => {
                    stop_active_run(&state.stop);
                    close_shell(&state.shell);
                    return Err(error).context("WebSocket receive failed");
                }
            },
            _ = heartbeat.tick() => {
                sink.send(Message::text(HEARTBEAT_FRAME))
                    .await
                    .context("send heartbeat")?;
            }
            Some(finished) = done_rx.recv() => {
                state.stop = None;
                state.busy.store(false, Ordering::Relaxed);
                match finished.result {
                    Ok(()) => eprintln!("run {} finished", finished.run_id),
                    Err(error) => {
                        eprintln!("warning: run {} failed: {error:#}", finished.run_id);
                        sink.send(Message::text(encode_bench_failed(finished.run_id, "bench_failed")?))
                            .await
                            .context("send bench failed")?;
                    }
                }
            }
            Some(event) = shell_event_rx.recv() => match event {
                ShellEvent::Ready { session_id } => {
                    sink.send(Message::text(encode_shell_ready(&session_id)))
                        .await
                        .context("send shell ready")?;
                }
                ShellEvent::Output { session_id, data } => {
                    sink.send(Message::text(encode_shell_output(&session_id, &data)))
                        .await
                        .context("send shell output")?;
                }
                ShellEvent::End { session_id } => {
                    sink.send(Message::text(encode_shell_end(&session_id)))
                        .await
                        .context("send shell end")?;
                    if state.shell.as_ref().is_some_and(|controller| controller.session_id == session_id)
                    {
                        if let Some(controller) = state.shell.take() {
                            controller.finish().await;
                        }
                    }
                }
            },
            Some(event) = control_rx.recv() => match event {
                ControlEvent::BenchFailed { run_id, reason } => {
                    sink.send(Message::text(encode_bench_failed(run_id, reason)?))
                        .await
                        .context("send bench failed")?;
                }
                ControlEvent::ShellError { session_id, reason } => {
                    sink.send(Message::text(encode_shell_error(&session_id, reason)?))
                        .await
                        .context("send shell error")?;
                }
            },
        }
    }
    stop_active_run(&state.stop);
    close_shell(&state.shell);
    if let Some(controller) = state.shell.take() {
        controller.finish().await;
    }
    Ok(())
}

struct SessionState {
    done_tx: mpsc::Sender<BenchDone>,
    shell_events: mpsc::Sender<ShellEvent>,
    control: mpsc::UnboundedSender<ControlEvent>,
    busy: Arc<AtomicBool>,
    stop: Option<Arc<AtomicBool>>,
    shell: Option<ShellController>,
}

fn stop_active_run(stop: &Option<Arc<AtomicBool>>) {
    if let Some(flag) = stop {
        flag.store(true, Ordering::Relaxed);
    }
}

fn close_shell(shell: &Option<ShellController>) {
    if let Some(controller) = shell {
        controller.request_close();
    }
}

fn operation_active(
    busy: &Arc<AtomicBool>,
    stop: &Option<Arc<AtomicBool>>,
    shell: &Option<ShellController>,
) -> bool {
    busy.load(Ordering::Relaxed) || stop.is_some() || shell.is_some()
}

fn handle_command(
    text: &str,
    config: &AgentConfig,
    identity: &SmbiosInfo,
    state: &mut SessionState,
) {
    let command: AgentCommand = match serde_json::from_str(text) {
        Ok(command) => command,
        Err(error) => {
            eprintln!("warning: ignoring unparsable command: {error}");
            return;
        }
    };

    match command {
        AgentCommand::StartBench(command) => {
            if command.command_type != "START_BENCH" {
                eprintln!(
                    "warning: ignoring unknown command type {}",
                    command.command_type
                );
                return;
            }
            if operation_active(&state.busy, &state.stop, &state.shell) {
                eprintln!("warning: ignoring START_BENCH: another operation is active");
                if let Err(error) = state.control.send(ControlEvent::BenchFailed {
                    run_id: command.run_id,
                    reason: "agent_busy",
                }) {
                    eprintln!(
                        "warning: cannot report busy run {}: {error}",
                        command.run_id
                    );
                }
                return;
            }
            if command.duration_sec > MAX_DURATION_SEC {
                eprintln!("warning: ignoring START_BENCH: duration exceeds {MAX_DURATION_SEC}s");
                if let Err(error) = state.control.send(ControlEvent::BenchFailed {
                    run_id: command.run_id,
                    reason: "invalid_duration",
                }) {
                    eprintln!(
                        "warning: cannot report invalid duration for run {}: {error}",
                        command.run_id
                    );
                }
                return;
            }

            let run_id = command.run_id;
            let run_type = command.run_type;
            let task_config = config.clone();
            let task_identity = identity.clone();
            let task_done = state.done_tx.clone();
            state.busy.store(true, Ordering::Relaxed);

            match run_type {
                RunType::InventoryOnly => {
                    tokio::spawn(async move {
                        let result = post_telemetry(
                            &task_config,
                            &task_identity,
                            RunType::InventoryOnly,
                            Some(run_id),
                            None,
                            None,
                        )
                        .await;
                        report_done(&task_done, run_id, result).await;
                    });
                }
                RunType::Stress => {
                    let flag = Arc::new(AtomicBool::new(false));
                    state.stop = Some(Arc::clone(&flag));
                    tokio::spawn(async move {
                        let result =
                            run_stress_bench(&task_config, &task_identity, command, flag).await;
                        report_done(&task_done, run_id, result).await;
                    });
                }
            }
        }
        AgentCommand::StartShell(command) => {
            if command.command_type != "START_SHELL" {
                eprintln!(
                    "warning: ignoring unknown command type {}",
                    command.command_type
                );
                return;
            }
            if operation_active(&state.busy, &state.stop, &state.shell) {
                eprintln!("warning: ignoring START_SHELL: another operation is active");
                if let Err(error) = state.control.send(ControlEvent::ShellError {
                    session_id: command.session_id.clone(),
                    reason: "agent_busy",
                }) {
                    eprintln!(
                        "warning: cannot report busy shell {}: {error}",
                        command.session_id
                    );
                }
                return;
            }
            if command.machine_id != config.machine_id {
                eprintln!(
                    "warning: ignoring START_SHELL for machine {}",
                    command.machine_id
                );
                return;
            }
            if !valid_session_id(&command.session_id) {
                eprintln!("warning: ignoring START_SHELL with an invalid session id");
                return;
            }
            match spawn_shell(command, state.shell_events.clone(), state.control.clone()) {
                Ok(controller) => state.shell = Some(controller),
                Err(error) => eprintln!("warning: cannot start shell: {error:#}"),
            }
        }
        AgentCommand::ShellInput(command) => {
            if command.command_type != "SHELL_INPUT" {
                eprintln!(
                    "warning: ignoring unknown command type {}",
                    command.command_type
                );
                return;
            }
            if !valid_session_id(&command.session_id) {
                eprintln!("warning: ignoring SHELL_INPUT with an invalid session id");
                return;
            }
            let bytes = match decode_base64(&command.data) {
                Ok(bytes) => bytes,
                Err(error) => {
                    eprintln!("warning: ignoring invalid SHELL_INPUT data: {error:#}");
                    return;
                }
            };
            if bytes.len() > MAX_SHELL_INPUT_BYTES {
                eprintln!(
                    "warning: ignoring SHELL_INPUT exceeding {} bytes",
                    MAX_SHELL_INPUT_BYTES
                );
                return;
            }
            match state.shell.as_ref() {
                Some(controller) if controller.session_id == command.session_id => {
                    match controller.input.try_send(bytes) {
                        Ok(()) => {}
                        Err(mpsc::error::TrySendError::Full(_)) => eprintln!(
                            "warning: dropping SHELL_INPUT for shell {}: input queue is full",
                            command.session_id
                        ),
                        Err(mpsc::error::TrySendError::Closed(_)) => eprintln!(
                            "warning: cannot send input to shell {}: task is gone",
                            command.session_id
                        ),
                    }
                }
                _ => eprintln!(
                    "warning: ignoring SHELL_INPUT for unknown session {}",
                    command.session_id
                ),
            }
        }
        AgentCommand::ShellClose(command) => {
            if command.command_type != "SHELL_CLOSE" {
                eprintln!(
                    "warning: ignoring unknown command type {}",
                    command.command_type
                );
                return;
            }
            match state
                .shell
                .as_ref()
                .filter(|controller| controller.session_id == command.session_id)
            {
                Some(controller) => controller.request_close(),
                None => eprintln!(
                    "warning: ignoring SHELL_CLOSE for unknown session {}",
                    command.session_id
                ),
            }
        }
    }
}

fn valid_session_id(session_id: &str) -> bool {
    !session_id.trim().is_empty() && !session_id.chars().any(char::is_whitespace)
}

fn decode_base64(data: &str) -> Result<Vec<u8>> {
    data_encoding::BASE64
        .decode(data.as_bytes())
        .context("SHELL_INPUT data is not valid base64")
}

fn encode_shell_ready(session_id: &str) -> String {
    json!({ "type": "SHELL_READY", "sessionId": session_id }).to_string()
}

fn encode_shell_output(session_id: &str, data: &[u8]) -> String {
    json!({
        "type": "SHELL_OUTPUT",
        "sessionId": session_id,
        "data": data_encoding::BASE64.encode(data),
    })
    .to_string()
}

fn encode_shell_end(session_id: &str) -> String {
    json!({ "type": "SHELL_END", "sessionId": session_id }).to_string()
}

fn encode_bench_failed(run_id: u64, reason: &'static str) -> Result<String> {
    serde_json::to_string(&BenchFailedFrame {
        frame_type: "BENCH_FAILED",
        run_id,
        reason,
    })
    .context("serialize BENCH_FAILED frame")
}

fn encode_shell_error(session_id: &str, reason: &'static str) -> Result<String> {
    serde_json::to_string(&ShellErrorFrame {
        frame_type: "SHELL_ERROR",
        session_id,
        reason,
    })
    .context("serialize SHELL_ERROR frame")
}

fn shell_worker_path() -> Result<PathBuf> {
    if let Some(value) = env::var_os("FLEET_BENCH_WORKER_PATH") {
        let path = PathBuf::from(value);
        if !path.is_file() {
            bail!("FLEET_BENCH_WORKER_PATH does not exist: {}", path.display());
        }
        return Ok(path);
    }

    let executable = env::current_exe().context("cannot determine the agent executable")?;
    let directory = executable
        .parent()
        .context("cannot determine the agent directory")?;
    let path = directory.join("bench-worker-rs");
    if !path.is_file() {
        bail!("default shell worker does not exist: {}", path.display());
    }
    Ok(path)
}

fn send_shell_event(
    events: &mpsc::Sender<ShellEvent>,
    control: &mpsc::UnboundedSender<ControlEvent>,
    event: ShellEvent,
    session_id: &str,
) -> bool {
    match events.try_send(event) {
        Ok(()) => true,
        Err(mpsc::error::TrySendError::Full(_)) => {
            eprintln!("warning: shell {session_id} event dropped: output buffer is full");
            if let Err(error) = control.send(ControlEvent::ShellError {
                session_id: session_id.to_owned(),
                reason: "output_buffer_overflow",
            }) {
                eprintln!("warning: cannot report shell {session_id} overflow: {error}");
            }
            false
        }
        Err(mpsc::error::TrySendError::Closed(error)) => {
            eprintln!("warning: dropping shell {session_id} event: {error:?}");
            false
        }
    }
}

fn spawn_shell(
    command: StartShellCommand,
    events: mpsc::Sender<ShellEvent>,
    control: mpsc::UnboundedSender<ControlEvent>,
) -> Result<ShellController> {
    let worker_path = shell_worker_path()?;
    let mut child = Command::new(worker_path)
        .arg("shell")
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::null())
        .kill_on_drop(true)
        .spawn()
        .context("start bench-worker shell")?;
    let mut stdin = child.stdin.take().context("open shell stdin")?;
    let mut stdout = child.stdout.take().context("open shell stdout")?;
    let (input_tx, mut input_rx) = mpsc::channel::<Vec<u8>>(32);
    let (close_tx, mut close_rx) = mpsc::channel::<()>(1);
    let session_id = command.session_id;
    let task_session_id = session_id.clone();

    let task = tokio::spawn(async move {
        if !send_shell_event(
            &events,
            &control,
            ShellEvent::Ready {
                session_id: task_session_id.clone(),
            },
            &task_session_id,
        ) {
            return;
        }

        let mut buffer = [0_u8; 8192];
        let mut close_requested = false;
        'relay: loop {
            if close_requested {
                break 'relay;
            }
            tokio::select! {
                input = input_rx.recv() => match input {
                    Some(bytes) => {
                        if let Err(error) = stdin.write_all(&bytes).await {
                            eprintln!("warning: shell {} input failed: {error}", task_session_id);
                            break 'relay;
                        }
                    }
                    None => break 'relay,
                },
                result = stdout.read(&mut buffer) => match result {
                    Ok(0) => break 'relay,
                    Ok(count) => {
                        let event = ShellEvent::Output {
                            session_id: task_session_id.clone(),
                            data: buffer[..count].to_vec(),
                        };
                        if !send_shell_event(&events, &control, event, &task_session_id) {
                            break 'relay;
                        }
                    }
                    Err(error) => {
                        eprintln!("warning: shell {} output failed: {error}", task_session_id);
                        break 'relay;
                    }
                },
                _ = close_rx.recv() => close_requested = true,
            }
        }

        match child.try_wait() {
            Ok(Some(_)) => {}
            Ok(None) => {
                if let Err(error) = child.start_kill() {
                    eprintln!("warning: cannot kill shell {}: {error}", task_session_id);
                }
            }
            Err(error) => eprintln!(
                "warning: cannot check shell {} status: {error}",
                task_session_id
            ),
        }
        if let Err(error) = child.wait().await {
            eprintln!("warning: cannot reap shell {}: {error}", task_session_id);
        }
        send_shell_event(
            &events,
            &control,
            ShellEvent::End {
                session_id: task_session_id.clone(),
            },
            &task_session_id,
        );
    });

    Ok(ShellController {
        session_id,
        input: input_tx,
        close: close_tx,
        task,
    })
}

async fn report_done(done_tx: &mpsc::Sender<BenchDone>, run_id: u64, result: Result<()>) {
    if let Err(error) = done_tx.send(BenchDone { run_id, result }).await {
        eprintln!("warning: cannot report run {run_id}: {error}");
    }
}

async fn run_stress_bench(
    config: &AgentConfig,
    identity: &SmbiosInfo,
    command: StartBenchCommand,
    stop: Arc<AtomicBool>,
) -> Result<()> {
    let duration = Duration::from_secs(command.duration_sec);
    let steady_window = Duration::from_secs(command.steady_window_sec.min(command.duration_sec));
    let isa_name = detect_isa().to_owned();
    let worker_stop = Arc::clone(&stop);
    let worker = tokio::task::spawn_blocking(move || {
        run_stress_with_stop(duration, steady_window, &isa_name, worker_stop)
    });

    let mut reader = sensors::SensorReader::new(Path::new("/"));
    let mut samples = Vec::new();
    let mut tj_max_c = None;
    let started = Instant::now();
    let mut next_sec = 0_u64;

    loop {
        if next_sec > 0 && stop.load(Ordering::Relaxed) {
            break;
        }
        sleep_until(started + SAMPLE_INTERVAL * next_sec as u32).await;
        let snapshot = reader.sample();
        if snapshot.tj_max_c.is_some() {
            tj_max_c = snapshot.tj_max_c;
        }
        if let Some(temp_c) = snapshot.temp_c {
            samples.push(TelemetrySample {
                t_sec: next_sec,
                temp_c,
                power_w: snapshot.power_w,
            });
        }
        if started.elapsed() >= duration {
            break;
        }
        next_sec += 1;
    }

    let result = worker
        .await
        .context("stress worker task failed")?
        .context("stress run failed")?;
    let has_power =
        reader.power_available() && samples.iter().any(|sample| sample.power_w.is_some());
    let metrics = derive_metrics(&samples, &command, result.isa.as_str(), tj_max_c, has_power);
    let series = (!samples.is_empty()).then_some(samples);
    post_telemetry(
        config,
        identity,
        RunType::Stress,
        Some(command.run_id),
        Some(metrics),
        series,
    )
    .await
}

fn derive_metrics(
    samples: &[TelemetrySample],
    command: &StartBenchCommand,
    workload_isa: &'static str,
    tj_max_c: Option<f64>,
    power_available: bool,
) -> TelemetryMetrics {
    let steady_sec = command.steady_window_sec.min(command.duration_sec);
    let steady_start = command.duration_sec - steady_sec;
    let steady_temps: Vec<f64> = samples
        .iter()
        .filter(|sample| sample.t_sec >= steady_start)
        .map(|sample| sample.temp_c)
        .collect();
    let steady_powers: Vec<f64> = samples
        .iter()
        .filter(|sample| sample.t_sec >= steady_start)
        .filter_map(|sample| sample.power_w)
        .collect();

    let peak_temp_c = samples.iter().map(|sample| sample.temp_c).reduce(f64::max);
    let steady_temp_c = mean(steady_temps.iter().copied());
    let sustained_power_w = mean(steady_powers.iter().copied());
    let thermal_resistance_kw = match (steady_temp_c, command.ambient_c, sustained_power_w) {
        (Some(temp), Some(ambient), Some(power)) if power > 0.0 => Some((temp - ambient) / power),
        _ => None,
    };
    let cap_margin_c = command.capacity_ceiling_margin_c.unwrap_or(CAP_MARGIN_C);
    let cooler_capacity_w = match (thermal_resistance_kw, command.ambient_c, tj_max_c) {
        (Some(resistance), Some(ambient), Some(tjmax)) if resistance > 0.0 => {
            Some((tjmax - cap_margin_c - ambient) / resistance)
        }
        _ => None,
    };

    TelemetryMetrics {
        workload_isa: Some(workload_isa),
        duration_sec: command.duration_sec,
        steady_window_sec: steady_sec,
        peak_temp_c,
        steady_temp_c,
        tj_max_c,
        ambient_c: command.ambient_c,
        ambient_source: command.ambient_source.map(AmbientSource::as_str),
        power_telemetry_available: power_available,
        sustained_power_w,
        pl1_power_limit_w: None,
        thermal_resistance_kw,
        cooler_capacity_w,
    }
}

fn mean(values: impl Iterator<Item = f64>) -> Option<f64> {
    let mut total = 0.0;
    let mut count = 0_usize;
    for value in values {
        total += value;
        count += 1;
    }
    (count > 0).then_some(total / count as f64)
}

fn build_payload(
    config: &AgentConfig,
    identity: &SmbiosInfo,
    run_type: RunType,
    run_id: Option<u64>,
    metrics: Option<TelemetryMetrics>,
    series: Option<Vec<TelemetrySample>>,
) -> TelemetryPayload {
    TelemetryPayload {
        machine_id: config.machine_id.clone(),
        run_id,
        serial_number: identity.serial_number.clone(),
        board_serial: identity.board_serial.clone(),
        hardware_fingerprint: None,
        product_uuid: identity.product_uuid.clone(),
        mac_address: identity.mac_address.clone(),
        hostname: identity.hostname.clone(),
        ip_address: None,
        agent_os: "linux-pxe",
        agent_runtime: "agent-linux-rs",
        run_type: run_type.as_str(),
        smbios: TelemetrySmbios {
            manufacturer: identity.manufacturer.clone(),
            model: identity.model.clone(),
            cpu_model: identity.cpu_model.clone(),
            ram_total_gb: identity.ram_total_gb,
            bios_version: identity.bios_version.clone(),
            motherboard: identity.motherboard.clone(),
            ram_slots_json: identity.ram_slots_json.clone(),
            storage_json: identity.storage_json.clone(),
            nics_json: identity.nics_json.clone(),
            os_license_info: identity.os_license_info.clone(),
        },
        bench_metrics: metrics,
        telemetry_series: series,
    }
}

async fn post_telemetry(
    config: &AgentConfig,
    identity: &SmbiosInfo,
    run_type: RunType,
    run_id: Option<u64>,
    metrics: Option<TelemetryMetrics>,
    series: Option<Vec<TelemetrySample>>,
) -> Result<()> {
    let body = serde_json::to_string(&build_payload(
        config, identity, run_type, run_id, metrics, series,
    ))
    .context("serialize telemetry payload")?;
    let (host, port, prefix) = http_target(&config.base_url)?;
    let target = format!("{prefix}/api/v1/telemetry");
    let mut delay = Duration::from_secs(1);
    let mut attempt = 0_u32;

    loop {
        attempt += 1;
        match post_telemetry_once(config, &host, port, &target, &body).await {
            Ok(()) => return Ok(()),
            Err(error) if attempt == TELEMETRY_ATTEMPTS => {
                return Err(error).with_context(|| {
                    format!("telemetry POST failed after {TELEMETRY_ATTEMPTS} attempts")
                });
            }
            Err(error) => {
                eprintln!(
                    "warning: telemetry POST attempt {attempt} failed: {error:#}; retrying in {}s",
                    delay.as_secs()
                );
                sleep(delay).await;
                delay *= 2;
            }
        }
    }
}

async fn post_telemetry_once(
    config: &AgentConfig,
    host: &str,
    port: u16,
    target: &str,
    body: &str,
) -> Result<()> {
    let mut stream = TcpStream::connect((host, port))
        .await
        .with_context(|| format!("cannot connect to {host}:{port} for telemetry"))?;
    let request = format!(
        "POST {target} HTTP/1.1\r\nHost: {host}:{port}\r\nAuthorization: Bearer {}\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
        config.token,
        body.len()
    );
    stream
        .write_all(request.as_bytes())
        .await
        .context("send telemetry request")?;

    let mut response = Vec::new();
    timeout(Duration::from_secs(10), stream.read_to_end(&mut response))
        .await
        .context("telemetry response timed out")?
        .context("read telemetry response")?;
    let text = String::from_utf8_lossy(&response);
    let status_line = text.lines().next().unwrap_or("");
    let code = status_line.split_whitespace().nth(1).unwrap_or("");
    if !code.starts_with('2') {
        bail!("telemetry POST failed: {status_line}: {text}");
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::Value;
    use std::collections::BTreeSet;

    fn keys(value: &Value) -> BTreeSet<&str> {
        value
            .as_object()
            .expect("expected a JSON object")
            .keys()
            .map(String::as_str)
            .collect()
    }

    fn sample_payload() -> TelemetryPayload {
        build_payload(
            &AgentConfig {
                base_url: "http://127.0.0.1:5100".to_owned(),
                token: "test-token".to_owned(),
                machine_id: "01936a4e-8b20-7c4d-a120-9f8e1c4b2a10".to_owned(),
            },
            &SmbiosInfo::default(),
            RunType::Stress,
            Some(42),
            Some(TelemetryMetrics {
                workload_isa: Some("AVX2_FMA"),
                duration_sec: 600,
                steady_window_sec: 120,
                peak_temp_c: Some(97.0),
                steady_temp_c: Some(84.3),
                tj_max_c: Some(100.0),
                ambient_c: Some(26.6),
                ambient_source: Some("usb_sensor"),
                power_telemetry_available: true,
                sustained_power_w: Some(84.0),
                pl1_power_limit_w: Some(84.0),
                thermal_resistance_kw: Some(0.687),
                cooler_capacity_w: Some(85.0),
            }),
            Some(vec![TelemetrySample {
                t_sec: 600,
                temp_c: 84.5,
                power_w: Some(83.9),
            }]),
        )
    }

    #[test]
    fn invalid_config_is_rejected_before_reconnect() {
        assert!(validate_config(&AgentConfig {
            base_url: "https://bench.local".to_owned(),
            token: "token".to_owned(),
            machine_id: "machine".to_owned(),
        })
        .is_err());
        assert!(validate_config(&AgentConfig {
            base_url: "http://bench.local:5100".to_owned(),
            token: "bad\ntoken".to_owned(),
            machine_id: "machine".to_owned(),
        })
        .is_err());
    }

    #[test]
    fn cmdline_values_match_exact_keys() {
        let cmdline = "BOOT_IMAGE=/vmlinuz quiet fleet_bench.server=https://bench.local fleet_bench.machine_id=01936a4e";
        assert_eq!(
            cmdline_value(cmdline, "fleet_bench.server"),
            Some("https://bench.local")
        );
        assert_eq!(
            cmdline_value(cmdline, "fleet_bench.machine_id"),
            Some("01936a4e")
        );
        assert_eq!(cmdline_value(cmdline, "fleet_bench.token"), None);
        assert_eq!(cmdline_value(cmdline, "server"), None);
        assert_eq!(cmdline_value(cmdline, "fleet_bench.serverExtra"), None);
    }

    #[test]
    fn websocket_url_percent_encodes_machine_id() {
        let config = AgentConfig {
            base_url: "http://127.0.0.1:5100".to_owned(),
            token: "test-token".to_owned(),
            machine_id: "lab host&1=ä".to_owned(),
        };
        assert_eq!(
            websocket_url(&config).expect("valid URL"),
            "ws://127.0.0.1:5100/ws/agent?machine_id=lab%20host%261%3D%C3%A4"
        );
    }

    #[test]
    fn telemetry_field_names_match_schema() {
        let schema: Value =
            serde_json::from_str(include_str!("../../shared/contracts/telemetry_schema.json"))
                .expect("telemetry schema must be valid JSON");
        let payload = serde_json::to_value(sample_payload()).expect("payload must serialize");

        assert_eq!(
            keys(&payload),
            keys(&schema["properties"]),
            "top-level telemetry fields do not match the contract"
        );
        assert_eq!(
            keys(&payload["smbios"]),
            keys(&schema["$defs"]["smbios"]["properties"])
        );
        assert_eq!(
            keys(&payload["bench_metrics"]),
            keys(&schema["$defs"]["benchMetrics"]["properties"])
        );
        assert_eq!(
            keys(&payload["telemetry_series"][0]),
            keys(&schema["$defs"]["sample"]["properties"])
        );
        assert_eq!(payload["agent_runtime"], "agent-linux-rs");
        assert_eq!(payload["run_type"], "STRESS");
        assert_eq!(payload["run_id"], 42);
    }

    #[test]
    fn inventory_payload_has_null_bench_metrics() {
        let payload = serde_json::to_value(build_payload(
            &AgentConfig {
                base_url: "http://127.0.0.1:5100".to_owned(),
                token: "test-token".to_owned(),
                machine_id: "01936a4e".to_owned(),
            },
            &SmbiosInfo::default(),
            RunType::InventoryOnly,
            None,
            None,
            None,
        ))
        .expect("payload must serialize");
        assert!(payload["bench_metrics"].is_null());
        assert_eq!(payload["run_type"], "INVENTORY_ONLY");
        assert!(payload["run_id"].is_null());
    }

    #[test]
    fn operation_active_covers_inventory_bench() {
        let busy = Arc::new(AtomicBool::new(false));
        let stop: Option<Arc<AtomicBool>> = None;
        let shell: Option<ShellController> = None;
        assert!(!operation_active(&busy, &stop, &shell));
        busy.store(true, Ordering::Relaxed);
        assert!(operation_active(&busy, &stop, &shell));
        busy.store(false, Ordering::Relaxed);
        assert!(!operation_active(&busy, &stop, &shell));
    }

    #[test]
    fn parses_shell_commands() {
        let start: AgentCommand =
            serde_json::from_str(r#"{"type":"START_SHELL","sessionId":"s1","machineId":"m1"}"#)
                .expect("START_SHELL must parse");
        assert!(matches!(
            start,
            AgentCommand::StartShell(command)
                if command.command_type == "START_SHELL"
                    && command.session_id == "s1"
                    && command.machine_id == "m1"
        ));

        let data = data_encoding::BASE64.encode(b"ls -la\n");
        let input: AgentCommand = serde_json::from_str(&format!(
            r#"{{"type":"SHELL_INPUT","sessionId":"s1","data":"{data}"}}"#
        ))
        .expect("SHELL_INPUT must parse");
        match input {
            AgentCommand::ShellInput(command) => {
                assert_eq!(
                    decode_base64(&command.data).expect("valid base64"),
                    b"ls -la\n"
                );
            }
            _ => panic!("expected SHELL_INPUT"),
        }

        let close: AgentCommand =
            serde_json::from_str(r#"{"type":"SHELL_CLOSE","sessionId":"s1"}"#)
                .expect("SHELL_CLOSE must parse");
        assert!(matches!(
            close,
            AgentCommand::ShellClose(command)
                if command.command_type == "SHELL_CLOSE" && command.session_id == "s1"
        ));
    }

    #[test]
    fn encodes_shell_frames() {
        let ready: Value =
            serde_json::from_str(&encode_shell_ready("s1")).expect("ready frame must be JSON");
        assert_eq!(ready["type"], "SHELL_READY");
        assert_eq!(ready["sessionId"], "s1");

        let output: Value = serde_json::from_str(&encode_shell_output("s1", b"prompt>"))
            .expect("output frame must be JSON");
        assert_eq!(output["type"], "SHELL_OUTPUT");
        assert_eq!(output["sessionId"], "s1");
        assert_eq!(output["data"], "cHJvbXB0Pg==");

        let end: Value =
            serde_json::from_str(&encode_shell_end("s1")).expect("end frame must be JSON");
        assert_eq!(end["type"], "SHELL_END");
        assert_eq!(end["sessionId"], "s1");
    }

    #[test]
    fn rejects_invalid_shell_data_and_session_ids() {
        assert!(decode_base64("not base64!").is_err());
        assert!(!valid_session_id(""));
        assert!(!valid_session_id("bad id"));
        assert!(valid_session_id("01936a4e-8b20-7c4d"));
    }

    #[test]
    fn encodes_rejection_frames_exactly() {
        assert_eq!(
            encode_bench_failed(42, "agent_busy").expect("valid frame"),
            r#"{"type":"BENCH_FAILED","runId":42,"reason":"agent_busy"}"#
        );
        assert_eq!(
            encode_shell_error("abc-123", "agent_busy").expect("valid frame"),
            r#"{"type":"SHELL_ERROR","sessionId":"abc-123","reason":"agent_busy"}"#
        );
        assert_eq!(
            encode_shell_error("abc-123", "output_buffer_overflow").expect("valid frame"),
            r#"{"type":"SHELL_ERROR","sessionId":"abc-123","reason":"output_buffer_overflow"}"#
        );
    }

    #[test]
    fn busy_commands_emit_rejection_frames() {
        let config = AgentConfig {
            base_url: "http://127.0.0.1:5100".to_owned(),
            token: "test-token".to_owned(),
            machine_id: "m1".to_owned(),
        };
        let (done_tx, _done_rx) = mpsc::channel::<BenchDone>(1);
        let (shell_tx, _shell_rx) = mpsc::channel::<ShellEvent>(SHELL_EVENT_CAPACITY);
        let (control_tx, mut control_rx) = mpsc::unbounded_channel::<ControlEvent>();
        let mut state = SessionState {
            done_tx,
            shell_events: shell_tx,
            control: control_tx,
            busy: Arc::new(AtomicBool::new(true)),
            stop: None,
            shell: None,
        };

        handle_command(
            r#"{"type":"START_BENCH","runId":42,"runType":"STRESS","durationSec":10}"#,
            &config,
            &SmbiosInfo::default(),
            &mut state,
        );
        assert!(matches!(
            control_rx.try_recv(),
            Ok(ControlEvent::BenchFailed {
                run_id: 42,
                reason: "agent_busy"
            })
        ));

        handle_command(
            r#"{"type":"START_SHELL","sessionId":"abc-123","machineId":"m1"}"#,
            &config,
            &SmbiosInfo::default(),
            &mut state,
        );
        assert!(matches!(
            control_rx.try_recv(),
            Ok(ControlEvent::ShellError {
                session_id,
                reason: "agent_busy"
            }) if session_id == "abc-123"
        ));
    }

    #[test]
    fn shell_event_overflow_reports_error() {
        let (shell_tx, _shell_rx) = mpsc::channel::<ShellEvent>(1);
        let (control_tx, mut control_rx) = mpsc::unbounded_channel::<ControlEvent>();
        shell_tx
            .try_send(ShellEvent::Ready {
                session_id: "s1".to_owned(),
            })
            .expect("first event fits");

        assert!(!send_shell_event(
            &shell_tx,
            &control_tx,
            ShellEvent::Output {
                session_id: "s1".to_owned(),
                data: vec![1, 2, 3],
            },
            "s1",
        ));
        assert!(matches!(
            control_rx.try_recv(),
            Ok(ControlEvent::ShellError {
                session_id,
                reason: "output_buffer_overflow"
            }) if session_id == "s1"
        ));
    }
}
