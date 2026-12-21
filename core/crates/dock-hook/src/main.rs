use dock_adapters::{HookOutput, parse_adapter_cli_name};
use dock_hook::{HookRunConfig, execute_hook_bytes, input, output, watchdog::WatchdogHandle};
use dock_ipc::Deadline;
use dock_protocol::AdapterKind;

fn main() {
    let args: Vec<String> = std::env::args().collect();
    let mut adapter = AdapterKind::CodexV1;
    let mut scope: Option<String> = None;
    let mut timeout_ms: u64 = 30_000;
    let mut ack_timeout_ms: u64 = 200;
    let mut stdin_timeout_ms: u64 = 1_500;

    let mut i = 1;
    while i < args.len() {
        match args[i].as_str() {
            "--agent" | "--adapter" if i + 1 < args.len() => {
                if let Some(k) = parse_adapter_cli_name(&args[i + 1]) {
                    adapter = k;
                }
                i += 2;
            }
            "--scope" if i + 1 < args.len() => {
                scope = Some(args[i + 1].clone());
                i += 2;
            }
            "--timeout-ms" if i + 1 < args.len() => {
                if let Ok(v) = args[i + 1].parse() {
                    timeout_ms = v;
                }
                i += 2;
            }
            "--ack-timeout-ms" if i + 1 < args.len() => {
                if let Ok(v) = args[i + 1].parse() {
                    ack_timeout_ms = v;
                }
                i += 2;
            }
            "--stdin-timeout-ms" if i + 1 < args.len() => {
                if let Ok(v) = args[i + 1].parse() {
                    stdin_timeout_ms = v;
                }
                i += 2;
            }
            _ => i += 1,
        }
    }

    let mut cfg = HookRunConfig::for_adapter(adapter);
    if let Some(s) = scope {
        cfg.pipe_scope = s;
    }
    cfg.host_timeout_ms = timeout_ms;
    cfg.ack_timeout_ms = ack_timeout_ms;
    cfg.stdin_timeout_ms = stdin_timeout_ms;

    let (hard_deadline, hub_deadline) = cfg.compute_deadlines();
    let watchdog = WatchdogHandle::spawn(hard_deadline, HookOutput::empty_ok());

    let stdin_deadline = Deadline::after_ms(cfg.stdin_timeout_ms).min(hard_deadline);
    let raw = input::read_stdin_bounded(stdin_deadline);

    let out = execute_hook_bytes(&cfg, raw, hard_deadline, hub_deadline, Some(&watchdog));
    watchdog.disarm();
    let code = output::emit_output_bounded(out, 500);
    std::process::exit(code);
}
