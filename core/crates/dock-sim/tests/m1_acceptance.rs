use std::collections::HashMap;
use std::io::Write;
use std::process::{Command, Stdio};
use std::sync::Arc;
use std::thread;
use std::time::{Duration, Instant};

use dock_hook::{HookRunConfig, execute_hook_bytes};
use dock_hub::{HubConfig, RunningHub, broker::BrokerCmd};
use dock_ipc::{Deadline, PipeListener, PipeRole, PipeStream, connect_pipe, pipe_path};
use dock_policy::PolicySnapshot;
use dock_protocol::{
    AdapterKind, ApprovalAction, ApprovalDecidePayload, ApprovalReviewBeginPayload, ApprovalState,
    Envelope, ErrorCode, MAX_HOOK_FRAME_BYTES, MAX_UI_FRAME_BYTES, MessageBody, SessionRunState,
    UiHelloPayload,
};
use uuid::Uuid;

fn connect_ui(scope: &str) -> (PipeStream, String, dock_protocol::UiSnapshotPayload) {
    let pipe = pipe_path(scope, PipeRole::Ui);
    let stream = connect_pipe(&pipe, Deadline::after_ms(2_000)).expect("connect ui");
    let hello = Envelope::new(MessageBody::UiHello(UiHelloPayload {
        client_name: "test-ui".into(),
        client_version: "0.1.0".into(),
    }));
    stream
        .write_frame_until(&hello, MAX_UI_FRAME_BYTES, Deadline::after_ms(1_000))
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

fn next_approval_created(stream: &PipeStream) -> dock_protocol::ApprovalView {
    let deadline = Deadline::after_ms(3_000);
    loop {
        let env = stream
            .read_frame_until(MAX_UI_FRAME_BYTES, deadline)
            .expect("read ui event");
        if let MessageBody::ApprovalCreated(c) = env.body {
            return c.approval;
        }
    }
}

fn send_and_wait_by_msg_id(stream: &PipeStream, env: Envelope) -> Envelope {
    let target_id = env.message_id.clone();
    stream
        .write_frame_until(&env, MAX_UI_FRAME_BYTES, Deadline::after_ms(1_000))
        .unwrap();
    let deadline = Deadline::after_ms(3_000);
    loop {
        let resp = stream
            .read_frame_until(MAX_UI_FRAME_BYTES, deadline)
            .expect("wait response");
        if resp.message_id == target_id {
            return resp;
        }
    }
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn b01_b02_b04_b05_b11_single_approve_deny_idempotency_and_revision() {
    let scope = format!("t_basic_{}", Uuid::new_v4().simple());
    let hub = RunningHub::start(HubConfig {
        pipe_scope: scope.clone(),
        ui_offline_grace_ms: 500,
        ..HubConfig::default()
    })
    .unwrap();

    let (ui, epoch, _) = connect_ui(&scope);

    // B01: ApproveOnce + B11 RevisionMismatch + B04 Idempotency + B05 AlreadyResolved
    let sc1 = scope.clone();
    let hook1 = thread::spawn(move || {
        let raw = br#"{"session_id":"s1","hook_event_name":"PermissionRequest","cwd":"E:\\Proj","call_id":"call-1","tool_name":"shell","tool_input":{"command":"cargo test"}}"#;
        let mut cfg = HookRunConfig::for_adapter(AdapterKind::CodexV1);
        cfg.pipe_scope = sc1;
        cfg.host_timeout_ms = 8_000;
        let (h, hd) = cfg.compute_deadlines();
        execute_hook_bytes(&cfg, Ok(raw.to_vec()), h, hd, None)
    });

    let ap = next_approval_created(&ui);

    // B11: Wrong revision rejected.
    let bad_rev = send_and_wait_by_msg_id(
        &ui,
        Envelope::new(MessageBody::ApprovalDecide(ApprovalDecidePayload {
            hub_epoch: epoch.clone(),
            request_id: ap.request_id.clone(),
            revision: ap.revision + 99,
            decision_id: "dec-bad-rev".into(),
            action: ApprovalAction::ApproveOnce,
            policy_revision: Some(ap.policy_revision),
            review_nonce: None,
            acknowledged_risks: vec![],
            custom_reason: None,
        })),
    );
    assert!(matches!(
        bad_rev.body,
        MessageBody::Error(e) if e.code == ErrorCode::RevisionMismatch
    ));

    // Valid approve.
    let ok_resp = send_and_wait_by_msg_id(
        &ui,
        Envelope::new(MessageBody::ApprovalDecide(ApprovalDecidePayload {
            hub_epoch: epoch.clone(),
            request_id: ap.request_id.clone(),
            revision: ap.revision,
            decision_id: "dec-1".into(),
            action: ApprovalAction::ApproveOnce,
            policy_revision: Some(ap.policy_revision),
            review_nonce: None,
            acknowledged_risks: vec![],
            custom_reason: None,
        })),
    );
    assert!(matches!(
        ok_resp.body,
        MessageBody::ApprovalResolved(r) if r.state == ApprovalState::Approved
    ));

    // B04: Same decision_id returns idempotent result.
    let idem = send_and_wait_by_msg_id(
        &ui,
        Envelope::new(MessageBody::ApprovalDecide(ApprovalDecidePayload {
            hub_epoch: epoch.clone(),
            request_id: ap.request_id.clone(),
            revision: ap.revision,
            decision_id: "dec-1".into(),
            action: ApprovalAction::ApproveOnce,
            policy_revision: Some(ap.policy_revision),
            review_nonce: None,
            acknowledged_risks: vec![],
            custom_reason: None,
        })),
    );
    assert!(matches!(
        idem.body,
        MessageBody::ApprovalResolved(r) if r.state == ApprovalState::Approved
    ));

    // B05: Second different decision returns AlreadyResolved.
    let second = send_and_wait_by_msg_id(
        &ui,
        Envelope::new(MessageBody::ApprovalDecide(ApprovalDecidePayload {
            hub_epoch: epoch.clone(),
            request_id: ap.request_id.clone(),
            revision: ap.revision,
            decision_id: "dec-2".into(),
            action: ApprovalAction::DenyOnce,
            policy_revision: Some(ap.policy_revision),
            review_nonce: None,
            acknowledged_risks: vec![],
            custom_reason: None,
        })),
    );
    assert!(matches!(
        second.body,
        MessageBody::Error(e) if e.code == ErrorCode::AlreadyResolved
    ));

    let out1 = hook1.join().unwrap();
    let v1: serde_json::Value = serde_json::from_slice(&out1.stdout).unwrap();
    assert_eq!(v1["hookSpecificOutput"]["decision"]["behavior"], "allow");

    // B02: DenyOnce
    let sc2 = scope.clone();
    let hook2 = thread::spawn(move || {
        let raw = br#"{"session_id":"s1","hook_event_name":"PermissionRequest","cwd":"E:\\Proj","call_id":"call-2","tool_name":"shell","tool_input":{"command":"npm publish"}}"#;
        let mut cfg = HookRunConfig::for_adapter(AdapterKind::CodexV1);
        cfg.pipe_scope = sc2;
        cfg.host_timeout_ms = 8_000;
        let (h, hd) = cfg.compute_deadlines();
        execute_hook_bytes(&cfg, Ok(raw.to_vec()), h, hd, None)
    });
    let ap2 = next_approval_created(&ui);
    let deny_resp = send_and_wait_by_msg_id(
        &ui,
        Envelope::new(MessageBody::ApprovalDecide(ApprovalDecidePayload {
            hub_epoch: epoch.clone(),
            request_id: ap2.request_id,
            revision: ap2.revision,
            decision_id: "dec-deny".into(),
            action: ApprovalAction::DenyOnce,
            policy_revision: Some(ap2.policy_revision),
            review_nonce: None,
            acknowledged_risks: vec![],
            custom_reason: None,
        })),
    );
    assert!(matches!(
        deny_resp.body,
        MessageBody::ApprovalResolved(r) if r.state == ApprovalState::Denied
    ));
    let out2 = hook2.join().unwrap();
    let v2: serde_json::Value = serde_json::from_slice(&out2.stdout).unwrap();
    assert_eq!(v2["hookSpecificOutput"]["decision"]["behavior"], "deny");

    drop(ui);
    hub.shutdown().await;
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn b03_b12_hundred_concurrent_out_of_order_no_cross_wire() {
    let scope = format!("t_conc_{}", Uuid::new_v4().simple());
    let hub = RunningHub::start(HubConfig {
        pipe_scope: scope.clone(),
        ui_offline_grace_ms: 1_000,
        max_pending: 128,
        ..HubConfig::default()
    })
    .unwrap();

    let (ui, epoch, _) = connect_ui(&scope);

    // Spawn 100 concurrent hooks, intentionally reusing the SAME native_call_id across sessions (B12).
    // Even index sessions expect ALLOW; odd index sessions expect DENY.
    let mut hook_threads = Vec::with_capacity(100);
    for idx in 0..100usize {
        let sc = scope.clone();
        hook_threads.push((
            idx,
            thread::spawn(move || {
                let raw = format!(
                    r#"{{"session_id":"sess-{idx}","hook_event_name":"PermissionRequest","cwd":"E:\\Proj","call_id":"shared-call-id","tool_name":"shell","tool_input":{{"command":"echo job-{idx}"}}}}"#
                );
                let mut cfg = HookRunConfig::for_adapter(AdapterKind::CodexV1);
                cfg.pipe_scope = sc;
                cfg.host_timeout_ms = 15_000;
                let (h, hd) = cfg.compute_deadlines();
                execute_hook_bytes(&cfg, Ok(raw.into_bytes()), h, hd, None)
            }),
        ));
    }

    // Collect all 100 created approvals.
    let mut created = Vec::with_capacity(100);
    let deadline = Deadline::after_ms(8_000);
    while created.len() < 100 {
        let env = ui.read_frame_until(MAX_UI_FRAME_BYTES, deadline).unwrap();
        if let MessageBody::ApprovalCreated(c) = env.body {
            created.push(c.approval);
        }
    }

    // Resolve in reverse (out-of-order) to verify zero cross-wiring.
    created.reverse();
    let mut expected_by_session: HashMap<String, &str> = HashMap::new();
    for ap in created {
        let idx: usize = ap
            .session_id
            .strip_prefix("sess-")
            .unwrap()
            .parse()
            .unwrap();
        let (action, expected) = if idx.is_multiple_of(2) {
            (ApprovalAction::ApproveOnce, "allow")
        } else {
            (ApprovalAction::DenyOnce, "deny")
        };
        expected_by_session.insert(ap.session_id.clone(), expected);

        let env = Envelope::new(MessageBody::ApprovalDecide(ApprovalDecidePayload {
            hub_epoch: epoch.clone(),
            request_id: ap.request_id,
            revision: ap.revision,
            decision_id: Uuid::new_v4().to_string(),
            action,
            policy_revision: Some(ap.policy_revision),
            review_nonce: None,
            acknowledged_risks: vec![],
            custom_reason: None,
        }));
        ui.write_frame_until(&env, MAX_UI_FRAME_BYTES, Deadline::after_ms(2_000))
            .unwrap();
    }

    for (idx, handle) in hook_threads {
        let out = handle.join().unwrap();
        let val: serde_json::Value = serde_json::from_slice(&out.stdout).unwrap();
        let expected = expected_by_session[&format!("sess-{idx}")];
        assert_eq!(
            val["hookSpecificOutput"]["decision"]["behavior"], expected,
            "cross-wire mismatch for sess-{idx}"
        );
    }

    drop(ui);
    hub.shutdown().await;
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn c01_c04_c06_c07_c08_c09_c10_security_and_two_phase_review() {
    let scope = format!("t_sec_{}", Uuid::new_v4().simple());
    let hub = RunningHub::start(HubConfig {
        pipe_scope: scope.clone(),
        ui_offline_grace_ms: 1_000,
        ..HubConfig::default()
    })
    .unwrap();

    // C01: Hook pipe rejects approval.decide.
    let hook_stream = connect_pipe(
        &pipe_path(&scope, PipeRole::Hook),
        Deadline::after_ms(1_000),
    )
    .unwrap();
    let illegal = Envelope::new(MessageBody::ApprovalDecide(ApprovalDecidePayload {
        hub_epoch: hub.hub_epoch.clone(),
        request_id: "req-fake".into(),
        revision: 1,
        decision_id: "d1".into(),
        action: ApprovalAction::ApproveOnce,
        policy_revision: None,
        review_nonce: None,
        acknowledged_risks: vec![],
            custom_reason: None,
    }));
    hook_stream
        .write_frame_until(&illegal, MAX_HOOK_FRAME_BYTES, Deadline::after_ms(1_000))
        .unwrap();
    let err_reply = hook_stream
        .read_frame_until(MAX_HOOK_FRAME_BYTES, Deadline::after_ms(1_000))
        .unwrap();
    assert!(matches!(
        err_reply.body,
        MessageBody::Error(e) if e.code == ErrorCode::Unauthorized
    ));
    drop(hook_stream);

    // Connect two UI clients to test C08 (cross-connection challenge isolation).
    let (ui1, epoch, _) = connect_ui(&scope);
    let (ui2, _, _) = connect_ui(&scope);

    // Submit two high-risk requests (rm -rf ./a and rm -rf ./b).
    let sc_a = scope.clone();
    let hook_a = thread::spawn(move || {
        let raw = br#"{"session_id":"sec-a","hook_event_name":"PermissionRequest","cwd":"E:\\Proj","call_id":"ca","tool_name":"shell","tool_input":{"command":"rm -rf ./a"}}"#;
        let mut cfg = HookRunConfig::for_adapter(AdapterKind::CodexV1);
        cfg.pipe_scope = sc_a;
        cfg.host_timeout_ms = 10_000;
        let (h, hd) = cfg.compute_deadlines();
        execute_hook_bytes(&cfg, Ok(raw.to_vec()), h, hd, None)
    });
    let ap_a = next_approval_created(&ui1);
    let _ = next_approval_created(&ui2);
    assert_eq!(ap_a.state, ApprovalState::ReviewRequired);
    assert!(ap_a.risk.requires_review);

    let sc_b = scope.clone();
    let hook_b = thread::spawn(move || {
        let raw = br#"{"session_id":"sec-b","hook_event_name":"PermissionRequest","cwd":"E:\\Proj","call_id":"cb","tool_name":"shell","tool_input":{"command":"rm -rf ./b"}}"#;
        let mut cfg = HookRunConfig::for_adapter(AdapterKind::CodexV1);
        cfg.pipe_scope = sc_b;
        cfg.host_timeout_ms = 10_000;
        let (h, hd) = cfg.compute_deadlines();
        execute_hook_bytes(&cfg, Ok(raw.to_vec()), h, hd, None)
    });
    let ap_b = next_approval_created(&ui1);
    let _ = next_approval_created(&ui2);

    // C04: Direct approve_once on high-risk request must return REVIEW_REQUIRED.
    let skip_resp = send_and_wait_by_msg_id(
        &ui1,
        Envelope::new(MessageBody::ApprovalDecide(ApprovalDecidePayload {
            hub_epoch: epoch.clone(),
            request_id: ap_a.request_id.clone(),
            revision: ap_a.revision,
            decision_id: "skip-1".into(),
            action: ApprovalAction::ApproveOnce,
            policy_revision: Some(ap_a.policy_revision),
            review_nonce: None,
            acknowledged_risks: ap_a.risk.codes.clone(),
            custom_reason: None,
        })),
    );
    assert!(matches!(
        skip_resp.body,
        MessageBody::Error(e) if e.code == ErrorCode::ReviewRequired
    ));

    // Begin review on ui1 for ap_a.
    let ch_resp = send_and_wait_by_msg_id(
        &ui1,
        Envelope::new(MessageBody::ApprovalReviewBegin(
            ApprovalReviewBeginPayload {
                hub_epoch: epoch.clone(),
                request_id: ap_a.request_id.clone(),
                revision: ap_a.revision,
            },
        )),
    );
    let ch_a = match ch_resp.body {
        MessageBody::ApprovalReviewChallenge(c) => c,
        other => panic!("expected challenge, got {other:?}"),
    };

    // C08: ui2 cannot use ui1's challenge nonce.
    let cross_conn = send_and_wait_by_msg_id(
        &ui2,
        Envelope::new(MessageBody::ApprovalDecide(ApprovalDecidePayload {
            hub_epoch: epoch.clone(),
            request_id: ap_a.request_id.clone(),
            revision: ch_a.revision,
            decision_id: "cross-conn".into(),
            action: ApprovalAction::ApproveOnce,
            policy_revision: Some(ap_a.policy_revision),
            review_nonce: Some(ch_a.review_nonce.clone()),
            acknowledged_risks: ch_a.risk_codes.clone(),
            custom_reason: None,
        })),
    );
    assert!(matches!(
        cross_conn.body,
        MessageBody::Error(e) if e.code == ErrorCode::ReviewTokenInvalid
    ));

    // C07: Challenge from ap_a cannot approve ap_b.
    let ch_b_resp = send_and_wait_by_msg_id(
        &ui1,
        Envelope::new(MessageBody::ApprovalReviewBegin(
            ApprovalReviewBeginPayload {
                hub_epoch: epoch.clone(),
                request_id: ap_b.request_id.clone(),
                revision: ap_b.revision,
            },
        )),
    );
    let ch_b = match ch_b_resp.body {
        MessageBody::ApprovalReviewChallenge(c) => c,
        other => panic!("expected challenge b, got {other:?}"),
    };
    let cross_req = send_and_wait_by_msg_id(
        &ui1,
        Envelope::new(MessageBody::ApprovalDecide(ApprovalDecidePayload {
            hub_epoch: epoch.clone(),
            request_id: ap_b.request_id.clone(),
            revision: ch_b.revision,
            decision_id: "cross-req".into(),
            action: ApprovalAction::ApproveOnce,
            policy_revision: Some(ap_b.policy_revision),
            review_nonce: Some(ch_a.review_nonce.clone()),
            acknowledged_risks: ch_b.risk_codes.clone(),
            custom_reason: None,
        })),
    );
    assert!(matches!(
        cross_req.body,
        MessageBody::Error(e) if e.code == ErrorCode::ReviewTokenInvalid
    ));

    // C10: Stale policy revision blocks approval.
    let stale_policy = send_and_wait_by_msg_id(
        &ui1,
        Envelope::new(MessageBody::ApprovalDecide(ApprovalDecidePayload {
            hub_epoch: epoch.clone(),
            request_id: ap_a.request_id.clone(),
            revision: ch_a.revision,
            decision_id: "stale-pol".into(),
            action: ApprovalAction::ApproveOnce,
            policy_revision: Some(999),
            review_nonce: Some(ch_a.review_nonce.clone()),
            acknowledged_risks: ch_a.risk_codes.clone(),
            custom_reason: None,
        })),
    );
    assert!(matches!(
        stale_policy.body,
        MessageBody::Error(e) if e.code == ErrorCode::RevisionMismatch
    ));

    // Valid two-phase approval for ap_a succeeds.
    let ok_a = send_and_wait_by_msg_id(
        &ui1,
        Envelope::new(MessageBody::ApprovalDecide(ApprovalDecidePayload {
            hub_epoch: epoch.clone(),
            request_id: ap_a.request_id.clone(),
            revision: ch_a.revision,
            decision_id: "ok-a".into(),
            action: ApprovalAction::ApproveOnce,
            policy_revision: Some(ap_a.policy_revision),
            review_nonce: Some(ch_a.review_nonce.clone()),
            acknowledged_risks: ch_a.risk_codes.clone(),
            custom_reason: None,
        })),
    );
    assert!(matches!(
        ok_a.body,
        MessageBody::ApprovalResolved(r) if r.state == ApprovalState::Approved
    ));

    // C06: Replaying the same review_nonce with a new decision_id is rejected.
    let replay = send_and_wait_by_msg_id(
        &ui1,
        Envelope::new(MessageBody::ApprovalDecide(ApprovalDecidePayload {
            hub_epoch: epoch.clone(),
            request_id: ap_a.request_id.clone(),
            revision: ch_a.revision,
            decision_id: "replay-a".into(),
            action: ApprovalAction::ApproveOnce,
            policy_revision: Some(ap_a.policy_revision),
            review_nonce: Some(ch_a.review_nonce.clone()),
            acknowledged_risks: ch_a.risk_codes.clone(),
            custom_reason: None,
        })),
    );
    assert!(matches!(
        replay.body,
        MessageBody::Error(e) if e.code == ErrorCode::AlreadyResolved
    ));

    // Update policy revision on Hub; ap_b (created under policy_revision=1) can no longer be approved (C10).
    let (ptx, prx) = tokio::sync::oneshot::channel();
    hub.broker_tx
        .send(BrokerCmd::UpdatePolicy {
            policy: PolicySnapshot {
                revision: 2,
                ..Default::default()
            },
            reply: ptx,
        })
        .await
        .unwrap();
    assert_eq!(prx.await.unwrap(), 2);

    let stale_after_update = send_and_wait_by_msg_id(
        &ui1,
        Envelope::new(MessageBody::ApprovalDecide(ApprovalDecidePayload {
            hub_epoch: epoch.clone(),
            request_id: ap_b.request_id.clone(),
            revision: ch_b.revision,
            decision_id: "stale-b".into(),
            action: ApprovalAction::ApproveOnce,
            policy_revision: Some(1),
            review_nonce: Some(ch_b.review_nonce.clone()),
            acknowledged_risks: ch_b.risk_codes.clone(),
            custom_reason: None,
        })),
    );
    assert!(matches!(
        stale_after_update.body,
        MessageBody::Error(e) if e.code == ErrorCode::RevisionMismatch
    ));

    let out_a = hook_a.join().unwrap();
    let va: serde_json::Value = serde_json::from_slice(&out_a.stdout).unwrap();
    assert_eq!(va["hookSpecificOutput"]["decision"]["behavior"], "allow");

    // C09 / B08: Shutdown and restart Hub -> old epoch replay is rejected.
    drop(ui1);
    drop(ui2);
    hub.shutdown().await;
    let _ = hook_b.join().unwrap();

    let hub2 = RunningHub::start(HubConfig {
        pipe_scope: scope.clone(),
        ui_offline_grace_ms: 500,
        ..HubConfig::default()
    })
    .unwrap();
    let (ui_new, new_epoch, snap_new) = connect_ui(&scope);
    assert_ne!(new_epoch, epoch);
    assert!(snap_new.approvals.is_empty());

    let old_epoch_replay = send_and_wait_by_msg_id(
        &ui_new,
        Envelope::new(MessageBody::ApprovalDecide(ApprovalDecidePayload {
            hub_epoch: epoch,
            request_id: ap_a.request_id,
            revision: ch_a.revision,
            decision_id: "old-epoch".into(),
            action: ApprovalAction::ApproveOnce,
            policy_revision: Some(1),
            review_nonce: Some(ch_a.review_nonce),
            acknowledged_risks: ch_a.risk_codes,
            custom_reason: None,
        })),
    );
    assert!(matches!(
        old_epoch_replay.body,
        MessageBody::Error(e) if e.code == ErrorCode::RequestExpired
    ));

    drop(ui_new);
    hub2.shutdown().await;
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn d01_d02_d03_d04_d10_fault_injection_and_deadlines() {
    // D01: Hub offline fast fallback (< 100ms).
    let offline_scope = format!("t_off_{}", Uuid::new_v4().simple());
    let mut cfg = HookRunConfig::for_adapter(AdapterKind::CodexV1);
    cfg.pipe_scope = offline_scope;
    let raw = br#"{"session_id":"s-off","hook_event_name":"PermissionRequest","cwd":"E:\\Proj","tool_name":"shell","tool_input":{"command":"cargo build"}}"#;
    let (h, hd) = cfg.compute_deadlines();
    let t0 = Instant::now();
    let out = execute_hook_bytes(&cfg, Ok(raw.to_vec()), h, hd, None);
    assert_eq!(out.stdout, b"{}");
    assert!(t0.elapsed() < Duration::from_millis(150));

    // D02: Pipe accepts connection but never sends ACK -> falls back within ack_timeout_ms (200ms).
    let no_ack_scope = format!("t_noack_{}", Uuid::new_v4().simple());
    let mut dummy_listener = PipeListener::bind(&pipe_path(&no_ack_scope, PipeRole::Hook)).unwrap();
    let server_t = thread::spawn(move || {
        let _stream = dummy_listener
            .accept_until(Some(Deadline::after_ms(2_000)))
            .unwrap();
        // Intentionally hang without sending ACK.
        thread::sleep(Duration::from_millis(600));
    });
    let mut cfg2 = HookRunConfig::for_adapter(AdapterKind::CodexV1);
    cfg2.pipe_scope = no_ack_scope;
    cfg2.ack_timeout_ms = 180;
    let (h2, hd2) = cfg2.compute_deadlines();
    let t1 = Instant::now();
    let out2 = execute_hook_bytes(&cfg2, Ok(raw.to_vec()), h2, hd2, None);
    assert_eq!(out2.stdout, b"{}");
    assert!(t1.elapsed() < Duration::from_millis(450));
    server_t.join().unwrap();

    // D03: Hub sends ACK then stalls -> Hook independent hard deadline exits promptly.
    let stall_scope = format!("t_stall_{}", Uuid::new_v4().simple());
    let mut stall_listener = PipeListener::bind(&pipe_path(&stall_scope, PipeRole::Hook)).unwrap();
    let stall_t = thread::spawn(move || {
        let stream = stall_listener
            .accept_until(Some(Deadline::after_ms(2_000)))
            .unwrap();
        let req = stream
            .read_frame_until(MAX_HOOK_FRAME_BYTES, Deadline::after_ms(1_000))
            .unwrap();
        if let MessageBody::HookSubmit(sub) = req.body {
            let ack = Envelope::new(MessageBody::HookAccepted(
                dock_protocol::HookAcceptedPayload {
                    event_id: sub.event.event_id,
                    hub_epoch: "fake-epoch".into(),
                    request_id: "fake-req".into(),
                    state: ApprovalState::Pending,
                    remaining_ms: 5_000,
                },
            ));
            let _ = stream.write_frame_until(&ack, MAX_HOOK_FRAME_BYTES, Deadline::after_ms(500));
        }
        // Hang far past hook's hard deadline.
        thread::sleep(Duration::from_millis(1_200));
    });
    let mut cfg3 = HookRunConfig::for_adapter(AdapterKind::CodexV1);
    cfg3.pipe_scope = stall_scope;
    cfg3.host_timeout_ms = 500; // hard deadline ~400ms
    let (h3, hd3) = cfg3.compute_deadlines();
    let t2 = Instant::now();
    let out3 = execute_hook_bytes(&cfg3, Ok(raw.to_vec()), h3, hd3, None);
    assert_eq!(out3.stdout, b"{}");
    assert!(t2.elapsed() < Duration::from_millis(700));
    stall_t.join().unwrap();

    // D04: Hub online, UI offline with grace=0 -> immediate fallback without waiting full approval window.
    let no_ui_scope = format!("t_noui_{}", Uuid::new_v4().simple());
    let hub_no_ui = RunningHub::start(HubConfig {
        pipe_scope: no_ui_scope.clone(),
        ui_offline_grace_ms: 0,
        ..HubConfig::default()
    })
    .unwrap();
    let mut cfg4 = HookRunConfig::for_adapter(AdapterKind::CodexV1);
    cfg4.pipe_scope = no_ui_scope;
    cfg4.host_timeout_ms = 20_000;
    let (h4, hd4) = cfg4.compute_deadlines();
    let t3 = Instant::now();
    let out4 = execute_hook_bytes(&cfg4, Ok(raw.to_vec()), h4, hd4, None);
    assert_eq!(out4.stdout, b"{}");
    assert!(t3.elapsed() < Duration::from_millis(300));
    hub_no_ui.shutdown().await;

    // D10: Pending capacity exceeded returns bounded fallback immediately.
    let cap_scope = format!("t_cap_{}", Uuid::new_v4().simple());
    let hub_cap = RunningHub::start(HubConfig {
        pipe_scope: cap_scope.clone(),
        max_pending: 1,
        ui_offline_grace_ms: 500,
        ..HubConfig::default()
    })
    .unwrap();
    let (ui_cap, _ep, _) = connect_ui(&cap_scope);
    let sc_fill = cap_scope.clone();
    let fill_t = thread::spawn(move || {
        let mut c = HookRunConfig::for_adapter(AdapterKind::CodexV1);
        c.pipe_scope = sc_fill;
        c.host_timeout_ms = 2_000;
        let (h, hd) = c.compute_deadlines();
        execute_hook_bytes(&c, Ok(raw.to_vec()), h, hd, None)
    });
    let _ = next_approval_created(&ui_cap);

    // Second request exceeds max_pending=1 and immediately falls back.
    let mut c_over = HookRunConfig::for_adapter(AdapterKind::CodexV1);
    c_over.pipe_scope = cap_scope;
    c_over.host_timeout_ms = 10_000;
    let (ho, hdo) = c_over.compute_deadlines();
    let t_over = Instant::now();
    let out_over = execute_hook_bytes(&c_over, Ok(raw.to_vec()), ho, hdo, None);
    assert_eq!(out_over.stdout, b"{}");
    assert!(t_over.elapsed() < Duration::from_millis(300));

    drop(ui_cap);
    hub_cap.shutdown().await;
    let _ = fill_t.join();
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn b07_b09_b10_hook_disconnect_ui_reconnect_expiry_and_stop_fully_idle() {
    let scope = format!("t_life_{}", Uuid::new_v4().simple());
    let hub = RunningHub::start(HubConfig {
        pipe_scope: scope.clone(),
        ui_offline_grace_ms: 500,
        ..HubConfig::default()
    })
    .unwrap();

    let (ui, epoch, _) = connect_ui(&scope);

    // B07: Hook connects, submits pending request, then disconnects -> Hub cancels pending slot.
    let hs = connect_pipe(
        &pipe_path(&scope, PipeRole::Hook),
        Deadline::after_ms(1_000),
    )
    .unwrap();
    let ev = dock_adapters::adapter_for(AdapterKind::CodexV1)
        .parse(br#"{"session_id":"s-disc","hook_event_name":"PermissionRequest","cwd":"E:\\Proj","tool_name":"shell","tool_input":{"command":"echo hi"}}"#)
        .unwrap();
    hs.write_frame_until(
        &Envelope::new(MessageBody::HookSubmit(dock_protocol::HookSubmitPayload {
            event: ev,
            deadline_tick_ms: Deadline::after_ms(5_000).tick_ms(),
            remaining_ms: 5_000,
        })),
        MAX_HOOK_FRAME_BYTES,
        Deadline::after_ms(1_000),
    )
    .unwrap();
    let ack = hs
        .read_frame_until(MAX_HOOK_FRAME_BYTES, Deadline::after_ms(1_000))
        .unwrap();
    assert!(matches!(ack.body, MessageBody::HookAccepted(_)));
    let ap_disc = next_approval_created(&ui);
    drop(hs); // Simulate abrupt hook crash/disconnect.

    // Wait for UI to receive Cancelled resolution.
    let wait_deadline = Deadline::after_ms(2_000);
    let mut cancelled = false;
    while !wait_deadline.is_expired() {
        if let Ok(env) = ui.read_frame_until(MAX_UI_FRAME_BYTES, Deadline::after_ms(200))
            && let MessageBody::ApprovalResolved(r) = env.body
            && r.request_id == ap_disc.request_id
        {
            assert_eq!(r.state, ApprovalState::Cancelled);
            cancelled = true;
            break;
        }
    }
    assert!(
        cancelled,
        "expected cancelled resolution after hook disconnect"
    );

    // B09 & B10: Pending request visible on UI reconnect snapshot without duplicates, then expires.
    let sc_exp = scope.clone();
    let exp_t = thread::spawn(move || {
        let raw = br#"{"session_id":"s-exp","hook_event_name":"PermissionRequest","cwd":"E:\\Proj","tool_name":"shell","tool_input":{"command":"sleep 1"}}"#;
        let mut cfg = HookRunConfig::for_adapter(AdapterKind::CodexV1);
        cfg.pipe_scope = sc_exp;
        cfg.host_timeout_ms = 600;
        let (h, hd) = cfg.compute_deadlines();
        execute_hook_bytes(&cfg, Ok(raw.to_vec()), h, hd, None)
    });
    let ap_exp = next_approval_created(&ui);
    drop(ui);

    // Reconnect UI: snapshot should have exactly 1 copy of ap_exp.
    let (ui_re, _, snap) = connect_ui(&scope);
    let count = snap
        .approvals
        .iter()
        .filter(|a| a.request_id == ap_exp.request_id)
        .count();
    assert_eq!(count, 1);

    // Wait past expiry then attempt to approve -> must fail (RequestExpired or AlreadyResolved).
    let _ = exp_t.join().unwrap();
    tokio::time::sleep(Duration::from_millis(80)).await;
    let late = send_and_wait_by_msg_id(
        &ui_re,
        Envelope::new(MessageBody::ApprovalDecide(ApprovalDecidePayload {
            hub_epoch: epoch,
            request_id: ap_exp.request_id,
            revision: ap_exp.revision,
            decision_id: "late-approve".into(),
            action: ApprovalAction::ApproveOnce,
            policy_revision: Some(ap_exp.policy_revision),
            review_nonce: None,
            acknowledged_risks: vec![],
            custom_reason: None,
        })),
    );
    assert!(matches!(
        late.body,
        MessageBody::Error(e) if matches!(e.code, ErrorCode::RequestExpired | ErrorCode::AlreadyResolved)
    ));

    // Antigravity Stop(fullyIdle=false) keeps session Running (not Idle).
    let stop_raw = br#"{"conversationId":"ag-bg","workspacePaths":["E:\\Proj"],"hookEventName":"Stop","terminationReason":"NO_TOOL_CALL","fullyIdle":false}"#;
    let mut cfg_ag = HookRunConfig::for_adapter(AdapterKind::AntigravityV1);
    cfg_ag.pipe_scope = scope.clone();
    let (ha, hda) = cfg_ag.compute_deadlines();
    let _ = execute_hook_bytes(&cfg_ag, Ok(stop_raw.to_vec()), ha, hda, None);

    let (_ui_check, _, snap2) = connect_ui(&scope);
    let sess = snap2
        .sessions
        .iter()
        .find(|s| s.session_id == "ag-bg")
        .expect("session tracked");
    assert_eq!(sess.state, SessionRunState::Running);

    drop(ui_re);
    hub.shutdown().await;
}

#[test]
fn d11_blackbox_dock_hook_exits_when_stdin_never_closes() {
    // Locate compiled dock-hook.exe next to current test binary.
    let current = std::env::current_exe().unwrap();
    let debug_dir = current.parent().unwrap().parent().unwrap();
    let hook_exe = debug_dir.join("dock-hook.exe");
    if !hook_exe.exists() {
        // When running single crate test without building dock-hook bin, skip gracefully.
        return;
    }

    let t0 = Instant::now();
    let mut child = Command::new(&hook_exe)
        .args([
            "--agent",
            "codex",
            "--scope",
            "never_exists_scope",
            "--timeout-ms",
            "600",
            "--stdin-timeout-ms",
            "250",
        ])
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .spawn()
        .expect("spawn dock-hook");

    // Keep stdin open and write partial bytes without closing EOF.
    let mut stdin = child.stdin.take().unwrap();
    let _ = stdin.write_all(b"{\"partial\":");
    let _ = stdin.flush();

    let output = child.wait_with_output().expect("wait dock-hook");
    let elapsed = t0.elapsed();
    assert_eq!(output.status.code(), Some(0));
    assert_eq!(output.stdout, b"{}");
    assert!(
        elapsed < Duration::from_millis(1_000),
        "dock-hook hung too long on unclosed stdin: {elapsed:?}"
    );
    let _ = Arc::new(stdin);
}
