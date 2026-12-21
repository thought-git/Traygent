use std::io::Read;
use std::sync::mpsc;
use std::thread;
use std::time::Duration;

use dock_ipc::Deadline;
use dock_protocol::MAX_HOOK_STDIN_BYTES;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum StdinReadError {
    TooLarge,
    Timeout,
    Io,
}

/// Read stdin in a bounded background thread so an unclosed stdin pipe can never hang dock-hook (D11).
pub fn read_stdin_bounded(deadline: Deadline) -> Result<Vec<u8>, StdinReadError> {
    let (tx, rx) = mpsc::channel();
    thread::spawn(move || {
        let mut stdin = std::io::stdin().lock();
        let mut buf = Vec::with_capacity(4096);
        let mut chunk = [0u8; 4096];
        loop {
            match stdin.read(&mut chunk) {
                Ok(0) => {
                    let _ = tx.send(Ok(buf));
                    return;
                }
                Ok(n) => {
                    if buf.len().saturating_add(n) > MAX_HOOK_STDIN_BYTES {
                        let _ = tx.send(Err(StdinReadError::TooLarge));
                        return;
                    }
                    buf.extend_from_slice(&chunk[..n]);
                }
                Err(_) => {
                    let _ = tx.send(Err(StdinReadError::Io));
                    return;
                }
            }
        }
    });

    let wait_ms = deadline.remaining_ms();
    match rx.recv_timeout(Duration::from_millis(wait_ms)) {
        Ok(res) => res,
        Err(_) => Err(StdinReadError::Timeout),
    }
}
