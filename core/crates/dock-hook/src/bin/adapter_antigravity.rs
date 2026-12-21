use dock_adapters::HookOutput;
use dock_hook::{HookRunConfig, execute_hook_bytes, input, output, watchdog::WatchdogHandle};
use dock_ipc::Deadline;
use dock_protocol::AdapterKind;

/// Standalone Scheme-A adapter binary packaged inside the `antigravity` component.
/// Can be upgraded independently of Traygent Core whenever Antigravity changes its hook schema.
fn main() {
    let args: Vec<String> = std::env::args().collect();
    let mut cfg = HookRunConfig::for_adapter(AdapterKind::AntigravityV1);

    let mut i = 1;
    while i < args.len() {
        match args[i].as_str() {
            "--version" => {
                println!("adapter-antigravity {}", env!("CARGO_PKG_VERSION"));
                return;
            }
            "--scope" if i + 1 < args.len() => {
                cfg.pipe_scope = args[i + 1].clone();
                i += 2;
            }
            "--timeout-ms" if i + 1 < args.len() => {
                if let Ok(v) = args[i + 1].parse() {
                    cfg.host_timeout_ms = v;
                }
                i += 2;
            }
            "--ack-timeout-ms" if i + 1 < args.len() => {
                if let Ok(v) = args[i + 1].parse() {
                    cfg.ack_timeout_ms = v;
                }
                i += 2;
            }
            "--stdin-timeout-ms" if i + 1 < args.len() => {
                if let Ok(v) = args[i + 1].parse() {
                    cfg.stdin_timeout_ms = v;
                }
                i += 2;
            }
            _ => i += 1,
        }
    }

    let (hard_deadline, hub_deadline) = cfg.compute_deadlines();
    let watchdog = WatchdogHandle::spawn(hard_deadline, HookOutput::empty_ok());
    let stdin_deadline = Deadline::after_ms(cfg.stdin_timeout_ms).min(hard_deadline);
    let raw = input::read_stdin_bounded(stdin_deadline);

    let out = execute_hook_bytes(&cfg, raw, hard_deadline, hub_deadline, Some(&watchdog));
    watchdog.disarm();
    let code = output::emit_output_bounded(out, 500);
    std::process::exit(code);
}
