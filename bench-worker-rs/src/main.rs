use std::env;
use std::path::{Path, PathBuf};
use std::time::Duration;

use anyhow::{Context, Result, bail};

use bench_worker_rs::{detect_isa, pty, run_stress};

fn main() -> Result<()> {
    let arguments: Vec<String> = env::args().skip(1).collect();
    let command = arguments
        .first()
        .context("expected 'stress' or 'shell' subcommand")?;
    match command.as_str() {
        "stress" => run_stress_command(&arguments[1..]),
        "shell" => run_shell_command(&arguments[1..]),
        other => bail!("unknown subcommand: {other}"),
    }
}

struct StressOptions {
    duration: Duration,
    steady_window: Duration,
    isa: String,
}

fn run_stress_command(arguments: &[String]) -> Result<()> {
    let options = parse_stress_options(arguments)?;
    let isa = if options.isa == "auto" {
        detect_isa().to_owned()
    } else {
        options.isa
    };
    let result =
        run_stress(options.duration, options.steady_window, &isa).context("stress run failed")?;
    println!(
        "isa={} elapsed_ms={} iterations={} steady_iterations={}",
        result.isa,
        result.elapsed.as_millis(),
        result.iterations,
        result.steady_iterations,
    );
    Ok(())
}

fn parse_stress_options(arguments: &[String]) -> Result<StressOptions> {
    let mut duration_sec = None;
    let mut steady_window_sec = None;
    let mut isa = "auto".to_owned();
    let mut index = 0;

    while index < arguments.len() {
        let flag = arguments[index].clone();
        index += 1;
        match flag.as_str() {
            "--duration-sec" => {
                let value = take_value(arguments, &mut index, &flag)?;
                duration_sec = Some(parse_seconds(value, &flag)?);
            }
            "--steady-window-sec" => {
                let value = take_value(arguments, &mut index, &flag)?;
                steady_window_sec = Some(parse_seconds(value, &flag)?);
            }
            "--isa" => isa = take_value(arguments, &mut index, &flag)?.to_owned(),
            other => bail!("unknown stress option: {other}"),
        }
    }

    let duration_sec = duration_sec.context("missing --duration-sec")?;
    let steady_window_sec = steady_window_sec.context("missing --steady-window-sec")?;
    Ok(StressOptions {
        duration: Duration::from_secs(duration_sec),
        steady_window: Duration::from_secs(steady_window_sec),
        isa,
    })
}

fn run_shell_command(arguments: &[String]) -> Result<()> {
    let mut shell = None;
    let mut index = 0;

    while index < arguments.len() {
        let flag = arguments[index].clone();
        index += 1;
        if flag == "--shell" {
            shell = Some(Path::new(take_value(arguments, &mut index, &flag)?));
        } else {
            bail!("unknown shell option: {flag}");
        }
    }

    let shell = shell.map(PathBuf::from).unwrap_or_else(default_shell);
    pty::run_shell(&shell).context("shell session failed")
}

fn take_value<'a>(arguments: &'a [String], index: &mut usize, flag: &str) -> Result<&'a str> {
    let value = arguments
        .get(*index)
        .with_context(|| format!("missing value for {flag}"))?;
    *index += 1;
    Ok(value)
}

fn parse_seconds(value: &str, flag: &str) -> Result<u64> {
    value
        .parse::<u64>()
        .with_context(|| format!("invalid seconds for {flag}: {value}"))
}

fn default_shell() -> PathBuf {
    #[cfg(windows)]
    {
        PathBuf::from("cmd.exe")
    }
    #[cfg(not(windows))]
    {
        PathBuf::from("/bin/sh")
    }
}
