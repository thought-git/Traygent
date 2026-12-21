use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::Duration;

use dock_adapters::HookOutput;
use dock_ipc::Deadline;

use crate::output::emit_output_bounded;

/// Independent process-level deadline supervisor.
/// Guarantees dock-hook exits with a valid fallback even if stdin, Hub, or stdout hangs.
#[derive(Clone)]
pub struct WatchdogHandle {
    fallback: Arc<Mutex<HookOutput>>,
    disarmed: Arc<AtomicBool>,
}

impl WatchdogHandle {
    pub fn spawn(hard_deadline: Deadline, initial_fallback: HookOutput) -> Self {
        let fallback = Arc::new(Mutex::new(initial_fallback));
        let disarmed = Arc::new(AtomicBool::new(false));
        let handle = Self {
            fallback: fallback.clone(),
            disarmed: disarmed.clone(),
        };

        thread::spawn(move || {
            loop {
                if disarmed.load(Ordering::SeqCst) {
                    return;
                }
                let rem = hard_deadline.remaining_ms();
                if rem == 0 {
                    break;
                }
                thread::sleep(Duration::from_millis(rem.min(25)));
            }
            if disarmed.load(Ordering::SeqCst) {
                return;
            }
            let out = fallback
                .lock()
                .map(|g| g.clone())
                .unwrap_or_else(|_| HookOutput::empty_ok());
            let code = emit_output_bounded(out, 200);
            std::process::exit(code);
        });

        handle
    }

    pub fn set_fallback(&self, out: HookOutput) {
        if let Ok(mut guard) = self.fallback.lock() {
            *guard = out;
        }
    }

    pub fn disarm(&self) {
        self.disarmed.store(true, Ordering::SeqCst);
    }
}
