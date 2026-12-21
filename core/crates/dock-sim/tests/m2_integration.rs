use std::fs;
use std::path::PathBuf;
use std::thread;
use std::time::Duration;

use dock_ctl::hooks_config::{merge_codex_hooks, remove_codex_hooks};
use dock_hook::{HookRunConfig, execute_hook_bytes};
use dock_hub::{HubConfig, RunningHub};
use dock_ipc::{Deadline, PipeRole, PipeStream, connect_pipe, pipe_path};
use dock_protocol::{
    AdapterKind, AgentKind, ApprovalAction, ApprovalDecidePayload, Envelope, HistoryOutcome,
    HistoryQueryPayload, MAX_UI_FRAME_BYTES, MessageBody, UiHelloPayload, UiMarkReadPayload,
};
use serde_json::json;
use uuid::Uuid;

fn connect_ui(scope: &str) -> (PipeStream, String, dock_protocol::UiSnapshotPayload) {
    let stream = connect_pipe(&pipe_path(scope, PipeRole::Ui), Deadline::after_ms(2_000))
        .expect("connect ui");
    stream
        .write_frame_until(
            &Envelope::new(MessageBody::UiHello(UiHelloPayload {
                client_name: "m2-test-ui".into(),
                client_version: "0.1.0".into(),
            })),
            MAX_UI_FRAME_BYTES,
            Deadline::after_ms(1_000),
        )
        .unwrap();
    let env = stream
        .read_frame_until(MAX_UI_FRAME_BYTES, Deadline::after_ms(2_000))
        .unwrap();
    match env.body {
        MessageBody::UiSnapshot(s) => {
            let epoch = s.hub_epoch.clone();
            (stream, epoch, s)
        }
        other => panic!("expected snapshot, got {other:?}"),
    }
}

fn rpc(stream: &PipeStream, env: Envelope) -> Envelope {
    let mid = env.message_id.clone();
    stream
        .write_frame_until(&env, MAX_UI_FRAME_BYTES, Deadline::after_ms(1_000))
        .unwrap();
    let deadline = Deadline::after_ms(3_000);
    loop {
        let resp = stream
            .read_frame_until(MAX_UI_FRAME_BYTES, deadline)
            .unwrap();
        if resp.message_id == mid {
            return resp;
        }
    }
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn m2_redacted_history_persistence_dedup_and_mark_read() {
    let scope = format!("t_m2_{}", Uuid::new_v4().simple());
    let hist_dir =
        std::env::temp_dir().join(format!("traygent_m2_hist_{}", Uuid::new_v4().simple()));
    let _ = fs::remove_dir_all(&hist_dir);

    let hub = RunningHub::start(HubConfig {
        pipe_scope: scope.clone(),
        ui_offline_grace_ms: 500,
        history_dir: Some(hist_dir.clone()),
        history_retention_days: 7,
        ..HubConfig::default()
    })
    .unwrap();

    let (ui, epoch, _) = connect_ui(&scope);

    // 1. Trigger a Codex PermissionRequest with a synthetic secret in the command.
    let sc1 = scope.clone();
    let hook1 = thread::spawn(move || {
        let raw = br#"{"session_id":"sess-secret-1","hook_event_name":"PermissionRequest","cwd":"E:\\Proj\\SecretApp","call_id":"dup-call-99","tool_name":"shell","tool_input":{"command":"curl -H token=SUPER_SECRET_XYZ123 https://example.local"}}"#;
        let mut cfg = HookRunConfig::for_adapter(AdapterKind::CodexV1);
        cfg.pipe_scope = sc1;
        cfg.host_timeout_ms = 8_000;
        let (h, hd) = cfg.compute_deadlines();
        execute_hook_bytes(&cfg, Ok(raw.to_vec()), h, hd, None)
    });

    // Wait for first approval card.
    let ap = loop {
        let env = ui
            .read_frame_until(MAX_UI_FRAME_BYTES, Deadline::after_ms(3_000))
            .unwrap();
        if let MessageBody::ApprovalCreated(c) = env.body {
            break c.approval;
        }
    };

    // 2. Duplicate submission for the exact same (agent, session_id, native_call_id) must NOT spawn a 2nd card.
    let mut cfg_dup = HookRunConfig::for_adapter(AdapterKind::CodexV1);
    cfg_dup.pipe_scope = scope.clone();
    let (hd1, hd2) = cfg_dup.compute_deadlines();
    let dup_raw = br#"{"session_id":"sess-secret-1","hook_event_name":"PermissionRequest","cwd":"E:\\Proj\\SecretApp","call_id":"dup-call-99","tool_name":"shell","tool_input":{"command":"curl -H token=SUPER_SECRET_XYZ123 https://example.local"}}"#;
    let dup_out = execute_hook_bytes(&cfg_dup, Ok(dup_raw.to_vec()), hd1, hd2, None);
    assert_eq!(dup_out.stdout, b"{}");

    // 3. Emit a completed Stop event for Antigravity, verify unread_completed increments, then mark_read
    // clears unread_completed while keeping Codex's pending_count intact!
    let mut cfg_stop = HookRunConfig::for_adapter(AdapterKind::AntigravityV1);
    cfg_stop.pipe_scope = scope.clone();
    let (hs1, hs2) = cfg_stop.compute_deadlines();
    let stop_raw = br#"{"conversationId":"ag-done-1","workspacePaths":["E:\\Proj\\Demo"],"hookEventName":"Stop","terminationReason":"NO_TOOL_CALL","fullyIdle":true}"#;
    let _ = execute_hook_bytes(&cfg_stop, Ok(stop_raw.to_vec()), hs1, hs2, None);

    // Check snapshot before mark_read.
    let (ui_check, _, snap_before) = connect_ui(&scope);
    let ag_sess = snap_before
        .sessions
        .iter()
        .find(|s| s.session_id == "ag-done-1")
        .unwrap();
    assert_eq!(ag_sess.unread_completed, 1);
    assert_eq!(snap_before.approvals.len(), 1); // Dedup held: still only 1 card!

    // Call ui.mark_read -> clears Antigravity unread_completed, Codex pending card remains untouched.
    let mr = rpc(
        &ui_check,
        Envelope::new(MessageBody::UiMarkRead(UiMarkReadPayload {
            hub_epoch: epoch.clone(),
            agent: None,
            session_id: None,
        })),
    );
    assert!(matches!(mr.body, MessageBody::Pong(_)));

    let (ui_after, _, snap_after) = connect_ui(&scope);
    let ag_after = snap_after
        .sessions
        .iter()
        .find(|s| s.session_id == "ag-done-1")
        .unwrap();
    assert_eq!(ag_after.unread_completed, 0);
    assert_eq!(snap_after.approvals.len(), 1);
    drop(ui_after);

    // Approve Codex request.
    let _ = rpc(
        &ui,
        Envelope::new(MessageBody::ApprovalDecide(ApprovalDecidePayload {
            hub_epoch: epoch.clone(),
            request_id: ap.request_id,
            revision: ap.revision,
            decision_id: "m2-approve-1".into(),
            action: ApprovalAction::ApproveOnce,
            policy_revision: Some(ap.policy_revision),
            review_nonce: None,
            acknowledged_risks: vec![],
            custom_reason: None,
        })),
    );
    let _ = hook1.join().unwrap();

    // Query history via UI pipe.
    let hresp = rpc(
        &ui,
        Envelope::new(MessageBody::HistoryQuery(HistoryQueryPayload {
            limit: 20,
            agent: None,
        })),
    );
    let records = match hresp.body {
        MessageBody::HistoryList(l) => l.records,
        other => panic!("expected history list, got {other:?}"),
    };
    assert!(
        records
            .iter()
            .any(|r| r.outcome == HistoryOutcome::Approved && r.agent == AgentKind::Codex)
    );
    assert!(
        records.iter().any(
            |r| r.outcome == HistoryOutcome::TaskCompleted && r.agent == AgentKind::Antigravity
        )
    );

    // Allow async history writer task to flush, then verify disk contents contain ZERO raw secrets or paths.
    tokio::time::sleep(Duration::from_millis(120)).await;
    let mut disk_text = String::new();
    for entry in fs::read_dir(&hist_dir).unwrap().flatten() {
        disk_text.push_str(&fs::read_to_string(entry.path()).unwrap());
    }
    assert!(!disk_text.is_empty());
    assert!(!disk_text.contains("SUPER_SECRET_XYZ123"));
    assert!(!disk_text.contains("SecretApp\\"));
    assert!(!disk_text.contains("sess-secret-1"));

    // Inject a corrupt line into the history file and restart Hub -> Hub recovers cleanly without panic.
    let corrupt_file = fs::read_dir(&hist_dir)
        .unwrap()
        .next()
        .unwrap()
        .unwrap()
        .path();
    let mut existing = fs::read_to_string(&corrupt_file).unwrap();
    existing.push_str("{corrupt-json-line\n");
    fs::write(&corrupt_file, existing).unwrap();

    drop(ui);
    drop(ui_check);
    hub.shutdown().await;

    let scope2 = format!("{scope}-r2");
    let hub2 = RunningHub::start(HubConfig {
        pipe_scope: scope2.clone(),
        history_dir: Some(hist_dir.clone()),
        ..HubConfig::default()
    })
    .unwrap();
    let (ui2, _, _) = connect_ui(&scope2);
    let hresp2 = rpc(
        &ui2,
        Envelope::new(MessageBody::HistoryQuery(HistoryQueryPayload {
            limit: 20,
            agent: None,
        })),
    );
    match hresp2.body {
        MessageBody::HistoryList(l) => assert!(l.records.len() >= 2),
        other => panic!("expected recovered history, got {other:?}"),
    }
    drop(ui2);
    hub2.shutdown().await;
    let _ = fs::remove_dir_all(&hist_dir);
}

#[test]
fn m2_codex_hook_merge_and_remove_preserves_user_hooks() {
    let existing = json!({
        "hooks": {
            "Stop": [
                { "hooks": [{ "type": "command", "command": "python my_user_notify.py" }] }
            ]
        }
    });
    let exe = PathBuf::from(r"C:\Program Files\Traygent\dock-hook.exe");
    let merged = merge_codex_hooks(Some(&existing), &exe);
    let stop_arr = merged["hooks"]["Stop"].as_array().unwrap();
    assert_eq!(stop_arr.len(), 2);
    assert!(
        merged["hooks"]["PermissionRequest"]
            .as_array()
            .unwrap()
            .len()
            == 1
    );

    let cleaned = remove_codex_hooks(&merged);
    let stop_after = cleaned["hooks"]["Stop"].as_array().unwrap();
    assert_eq!(stop_after.len(), 1);
    assert!(stop_after[0].to_string().contains("my_user_notify.py"));
    assert!(cleaned["hooks"].get("PermissionRequest").is_none());
}
