use std::time::Instant;

use dock_adapters::adapter_for;
use dock_hook::{HookRunConfig, execute_hook_bytes};
use dock_hub::{HubConfig, RunningHub};
use dock_ipc::{Deadline, PipeRole, connect_pipe, pipe_path};
use dock_protocol::{
    AdapterKind, ApprovalAction, ApprovalDecidePayload, ApprovalReviewBeginPayload, Envelope,
    MAX_UI_FRAME_BYTES, MessageBody, UiHelloPayload,
};
use uuid::Uuid;

fn fixture_bytes(name: &str) -> (&'static [u8], AdapterKind) {
    match name {
        "antigravity-read" => (
            br#"{"conversationId":"sim-ag-1","workspacePaths":["E:\\Sim\\App"],"cwd":"E:\\Sim\\App","hookEventName":"PreToolUse","toolCall":{"id":"c1","name":"read_file","args":{"Path":"E:\\Sim\\App\\src\\lib.rs"}}}"#,
            AdapterKind::AntigravityV1,
        ),
        "antigravity-danger" => (
            br#"{"conversationId":"sim-ag-2","workspacePaths":["E:\\Sim\\App"],"cwd":"E:\\Sim\\App","hookEventName":"PreToolUse","toolCall":{"id":"c2","name":"run_command","args":{"CommandLine":"rm -rf ./dist"}}}"#,
            AdapterKind::AntigravityV1,
        ),
        "codex-permission" => (
            br#"{"session_id":"sim-cx-1","hook_event_name":"PermissionRequest","cwd":"E:\\Sim\\App","call_id":"call-1","tool_name":"shell","tool_input":{"command":"cargo test"}}"#,
            AdapterKind::CodexV1,
        ),
        "dsh-claude" => (
            br#"{"session_id":"sim-ds-1","hook_event_name":"PermissionRequest","cwd":"E:\\Sim\\App","tool_use_id":"tu-1","tool_name":"bash","tool_input":{"command":"pytest -q"}}"#,
            AdapterKind::DshClaudeV1,
        ),
        _ => (
            br#"{"session_id":"sim-cx-1","hook_event_name":"PermissionRequest","cwd":"E:\\Sim\\App","call_id":"call-1","tool_name":"shell","tool_input":{"command":"npm run build"}}"#,
            AdapterKind::CodexV1,
        ),
    }
}

#[tokio::main]
async fn main() {
    let args: Vec<String> = std::env::args().collect();
    let cmd = args.get(1).map(String::as_str).unwrap_or("help");

    match cmd {
        "agent" => {
            let mut fixture = "codex-permission".to_string();
            let mut scope = dock_ipc::default_logon_scope();
            let mut timeout_ms = 30_000u64;
            let mut i = 2;
            while i < args.len() {
                match args[i].as_str() {
                    "--fixture" if i + 1 < args.len() => {
                        fixture = args[i + 1].clone();
                        i += 2;
                    }
                    "--scope" if i + 1 < args.len() => {
                        scope = args[i + 1].clone();
                        i += 2;
                    }
                    "--timeout-ms" if i + 1 < args.len() => {
                        timeout_ms = args[i + 1].parse().unwrap_or(30_000);
                        i += 2;
                    }
                    _ => i += 1,
                }
            }
            let (raw, kind) = fixture_bytes(&fixture);
            let mut cfg = HookRunConfig::for_adapter(kind);
            cfg.pipe_scope = scope;
            cfg.host_timeout_ms = timeout_ms;
            let (hard, hub_d) = cfg.compute_deadlines();
            let t0 = Instant::now();
            let out = execute_hook_bytes(&cfg, Ok(raw.to_vec()), hard, hub_d, None);
            println!(
                "exit={} elapsed_ms={} stdout={}",
                out.exit_code,
                t0.elapsed().as_millis(),
                String::from_utf8_lossy(&out.stdout)
            );
        }
        "ui" => {
            let mut scope = dock_ipc::default_logon_scope();
            let mut action = ApprovalAction::ApproveOnce;
            let mut delay_ms = 0u64;
            let mut i = 2;
            while i < args.len() {
                match args[i].as_str() {
                    "--scope" if i + 1 < args.len() => {
                        scope = args[i + 1].clone();
                        i += 2;
                    }
                    "--decision" if i + 1 < args.len() => {
                        action = match args[i + 1].as_str() {
                            "deny" => ApprovalAction::DenyOnce,
                            "delegate" => ApprovalAction::Delegate,
                            _ => ApprovalAction::ApproveOnce,
                        };
                        i += 2;
                    }
                    "--delay-ms" if i + 1 < args.len() => {
                        delay_ms = args[i + 1].parse().unwrap_or(0);
                        i += 2;
                    }
                    _ => i += 1,
                }
            }
            run_ui_bot(&scope, action, delay_ms);
        }
        "benchmark" => {
            let mut iterations: usize = 500;
            let mut i = 2;
            while i < args.len() {
                if args[i] == "--iterations" && i + 1 < args.len() {
                    iterations = args[i + 1].parse().unwrap_or(500);
                    i += 2;
                } else {
                    i += 1;
                }
            }
            run_benchmark(iterations).await;
        }
        "stress" => {
            let mut concurrency: usize = 100;
            let mut requests: usize = 500;
            let mut i = 2;
            while i < args.len() {
                match args[i].as_str() {
                    "--concurrency" if i + 1 < args.len() => {
                        concurrency = args[i + 1].parse().unwrap_or(100);
                        i += 2;
                    }
                    "--requests" if i + 1 < args.len() => {
                        requests = args[i + 1].parse().unwrap_or(500);
                        i += 2;
                    }
                    _ => i += 1,
                }
            }
            run_stress(concurrency, requests).await;
        }
        _ => {
            println!("Usage: dock-sim <agent|ui|stress|benchmark> [options]");
        }
    }
}

fn run_ui_bot(scope: &str, action: ApprovalAction, delay_ms: u64) {
    let ui_pipe = pipe_path(scope, PipeRole::Ui);
    let stream = connect_pipe(&ui_pipe, Deadline::after_ms(2_000)).expect("connect ui pipe");
    let hello = Envelope::new(MessageBody::UiHello(UiHelloPayload {
        client_name: "dock-sim-ui".into(),
        client_version: "0.1.0".into(),
    }));
    stream
        .write_frame_until(&hello, MAX_UI_FRAME_BYTES, Deadline::after_ms(1_000))
        .expect("send hello");
    let snap = stream
        .read_frame_until(MAX_UI_FRAME_BYTES, Deadline::after_ms(2_000))
        .expect("read snapshot");
    let hub_epoch = match snap.body {
        MessageBody::UiSnapshot(s) => s.hub_epoch,
        other => panic!("unexpected initial frame: {other:?}"),
    };
    println!("dock-sim ui connected epoch={hub_epoch}");

    while let Ok(env) = stream.read_frame_until(MAX_UI_FRAME_BYTES, Deadline::after_ms(60_000)) {
        if let MessageBody::ApprovalCreated(created) = env.body {
            if delay_ms > 0 {
                std::thread::sleep(std::time::Duration::from_millis(delay_ms));
            }
            let ap = created.approval;
            let (rev, nonce, ack_risks) =
                if ap.risk.requires_review && action == ApprovalAction::ApproveOnce {
                    let begin = Envelope::new(MessageBody::ApprovalReviewBegin(
                        ApprovalReviewBeginPayload {
                            hub_epoch: hub_epoch.clone(),
                            request_id: ap.request_id.clone(),
                            revision: ap.revision,
                        },
                    ));
                    stream
                        .write_frame_until(&begin, MAX_UI_FRAME_BYTES, Deadline::after_ms(1_000))
                        .unwrap();
                    loop {
                        let resp = stream
                            .read_frame_until(MAX_UI_FRAME_BYTES, Deadline::after_ms(2_000))
                            .unwrap();
                        if let MessageBody::ApprovalReviewChallenge(ch) = resp.body {
                            break (ch.revision, Some(ch.review_nonce), ch.risk_codes);
                        }
                    }
                } else {
                    (ap.revision, None, Vec::new())
                };

            let decide = Envelope::new(MessageBody::ApprovalDecide(ApprovalDecidePayload {
                hub_epoch: hub_epoch.clone(),
                request_id: ap.request_id,
                revision: rev,
                decision_id: Uuid::new_v4().to_string(),
                action,
                policy_revision: Some(ap.policy_revision),
                review_nonce: nonce,
                acknowledged_risks: ack_risks,
                custom_reason: None,
            }));
            let _ =
                stream.write_frame_until(&decide, MAX_UI_FRAME_BYTES, Deadline::after_ms(1_000));
        }
    }
}

async fn run_benchmark(iterations: usize) {
    let scope = format!("bench_{}", Uuid::new_v4().simple());
    let hub = RunningHub::start(HubConfig {
        pipe_scope: scope.clone(),
        ui_offline_grace_ms: 0,
        ..HubConfig::default()
    })
    .expect("start hub");

    let (raw_read, kind) = fixture_bytes("antigravity-read");
    let mut cfg = HookRunConfig::for_adapter(kind.clone());
    cfg.pipe_scope = scope.clone();

    let mut latencies_us = Vec::with_capacity(iterations);
    for _ in 0..iterations {
        let (hard, hub_d) = cfg.compute_deadlines();
        let t0 = Instant::now();
        let out = execute_hook_bytes(&cfg, Ok(raw_read.to_vec()), hard, hub_d, None);
        assert_eq!(out.exit_code, 0);
        latencies_us.push(t0.elapsed().as_micros());
    }
    latencies_us.sort_unstable();
    let p50 = latencies_us[iterations / 2] as f64 / 1000.0;
    let p95 = latencies_us[(iterations * 95) / 100] as f64 / 1000.0;
    let p99 = latencies_us[(iterations * 99) / 100] as f64 / 1000.0;
    println!(
        "benchmark low-risk read IPC (n={iterations}): p50={p50:.2}ms p95={p95:.2}ms p99={p99:.2}ms"
    );

    // Offline fallback benchmark
    hub.shutdown().await;
    let mut off_us = Vec::with_capacity(200);
    for _ in 0..200 {
        let (hard, hub_d) = cfg.compute_deadlines();
        let t0 = Instant::now();
        let out = execute_hook_bytes(&cfg, Ok(raw_read.to_vec()), hard, hub_d, None);
        assert_eq!(out.exit_code, 0);
        off_us.push(t0.elapsed().as_micros());
    }
    off_us.sort_unstable();
    let off_p95 = off_us[190] as f64 / 1000.0;
    println!("benchmark hub-offline fallback (n=200): p95={off_p95:.2}ms");
    let _ = adapter_for(kind);
}

async fn run_stress(concurrency: usize, requests: usize) {
    let scope = format!("stress_{}", Uuid::new_v4().simple());
    let hub = RunningHub::start(HubConfig {
        pipe_scope: scope.clone(),
        ui_offline_grace_ms: 500,
        max_pending: concurrency.max(128),
        ..HubConfig::default()
    })
    .expect("start hub");

    let ui_scope = scope.clone();
    let ui_thread = std::thread::spawn(move || {
        run_ui_bot(&ui_scope, ApprovalAction::ApproveOnce, 0);
    });
    tokio::time::sleep(std::time::Duration::from_millis(80)).await;

    let sem = std::sync::Arc::new(tokio::sync::Semaphore::new(concurrency));
    let mut handles = Vec::with_capacity(requests);
    let t0 = Instant::now();
    for i in 0..requests {
        let permit = sem.clone().acquire_owned().await.unwrap();
        let sc = scope.clone();
        handles.push(tokio::task::spawn_blocking(move || {
            let _p = permit;
            let raw = format!(
                r#"{{"session_id":"s-{i}","hook_event_name":"PermissionRequest","cwd":"E:\\Sim","call_id":"c-{i}","tool_name":"shell","tool_input":{{"command":"echo {i}"}}}}"#
            );
            let mut cfg = HookRunConfig::for_adapter(AdapterKind::CodexV1);
            cfg.pipe_scope = sc;
            cfg.host_timeout_ms = 10_000;
            let (hard, hub_d) = cfg.compute_deadlines();
            let out = execute_hook_bytes(&cfg, Ok(raw.into_bytes()), hard, hub_d, None);
            let val: serde_json::Value = serde_json::from_slice(&out.stdout).unwrap();
            assert_eq!(val["hookSpecificOutput"]["decision"]["behavior"], "allow");
        }));
    }
    for h in handles {
        h.await.unwrap();
    }
    println!(
        "stress passed: concurrency={concurrency} requests={requests} elapsed_ms={}",
        t0.elapsed().as_millis()
    );
    hub.shutdown().await;
    let _ = ui_thread.join();
}
