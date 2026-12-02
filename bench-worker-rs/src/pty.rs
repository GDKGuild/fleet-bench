use std::io;
use std::path::Path;
use std::thread;

use anyhow::{Context, Result, anyhow};
use portable_pty::{CommandBuilder, PtySize, native_pty_system};

pub fn run_shell(shell: &Path) -> Result<()> {
    let pty_system = native_pty_system();
    let pair = pty_system
        .openpty(PtySize {
            rows: 24,
            cols: 80,
            pixel_width: 0,
            pixel_height: 0,
        })
        .context("open pty")?;

    let mut child = pair
        .slave
        .spawn_command(CommandBuilder::new(shell))
        .with_context(|| format!("spawn shell {}", shell.display()))?;
    drop(pair.slave);

    let mut reader = pair.master.try_clone_reader().context("clone pty reader")?;
    let output_relay = thread::Builder::new()
        .name("pty-output".to_owned())
        .spawn(move || {
            let mut stdout = io::stdout().lock();
            io::copy(&mut reader, &mut stdout)
        })
        .context("start pty output relay")?;

    let mut writer = pair.master.take_writer().context("take pty writer")?;
    let mut stdin = io::stdin().lock();

    let mut exited_status = None;
    let input_result = match io::copy(&mut stdin, &mut *writer) {
        Ok(_) => Ok(()),
        Err(error) => match child
            .try_wait()
            .context("poll shell after stdin relay error")?
        {
            Some(status) => {
                exited_status = Some(status);
                Ok(())
            }
            None => Err(error).context("relay stdin to pty"),
        },
    };
    drop(writer);

    let status = match exited_status {
        Some(status) => status,
        None => child.wait().context("wait for shell")?,
    };
    drop(pair.master);
    let output_result = output_relay
        .join()
        .map_err(|_| anyhow!("pty output relay panicked"))?
        .context("relay pty output to stdout");

    input_result?;
    output_result?;
    if !status.success() {
        anyhow::bail!("shell exited with {status:?}");
    }
    Ok(())
}
