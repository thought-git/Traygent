use std::path::PathBuf;

use dock_hub::{HubConfig, RunningHub};

#[tokio::main]
async fn main() {
    let mut cfg = HubConfig::default();
    let args: Vec<String> = std::env::args().collect();
    let mut i = 1;
    while i < args.len() {
        match args[i].as_str() {
            "--scope" if i + 1 < args.len() => {
                cfg.pipe_scope = args[i + 1].clone();
                i += 2;
            }
            "--ui-grace-ms" if i + 1 < args.len() => {
                if let Ok(ms) = args[i + 1].parse() {
                    cfg.ui_offline_grace_ms = ms;
                }
                i += 2;
            }
            "--history-dir" if i + 1 < args.len() => {
                cfg.history_dir = Some(PathBuf::from(&args[i + 1]));
                i += 2;
            }
            _ => i += 1,
        }
    }
    if cfg.history_dir.is_none() {
        cfg.history_dir = Some(dock_protocol::resolve_data_root().join("history"));
    }

    let hub = match RunningHub::start(cfg) {
        Ok(h) => h,
        Err(e) => {
            eprintln!("dock-hub startup failed: code={:?}", e.code());
            std::process::exit(1);
        }
    };

    eprintln!(
        "dock-hub listening: epoch={} hook={} ui={}",
        hub.hub_epoch, hub.hook_pipe, hub.ui_pipe
    );

    let _ = tokio::signal::ctrl_c().await;
    hub.shutdown().await;
}
