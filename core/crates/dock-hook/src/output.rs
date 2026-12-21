use std::io::Write;
use std::sync::mpsc;
use std::thread;
use std::time::Duration;

use dock_adapters::HookOutput;

/// Write hook stdout/stderr with bounded timeout so a stalled parent reader cannot block exit (D13).
pub fn emit_output_bounded(output: HookOutput, write_timeout_ms: u64) -> i32 {
    let code = output.exit_code;
    let (tx, rx) = mpsc::channel();
    thread::spawn(move || {
        if !output.stdout.is_empty() {
            let mut out = std::io::stdout().lock();
            let _ = out.write_all(&output.stdout);
            let _ = out.flush();
        }
        if !output.stderr.is_empty() {
            let mut err = std::io::stderr().lock();
            let _ = err.write_all(&output.stderr);
            let _ = err.flush();
        }
        let _ = tx.send(());
    });
    let _ = rx.recv_timeout(Duration::from_millis(write_timeout_ms));
    code
}
