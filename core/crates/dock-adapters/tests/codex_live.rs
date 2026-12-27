use dock_adapters::{AgentAdapter, codex::CodexAdapter};
use serde_json::json;
use std::{
    fs,
    path::{Path, PathBuf},
    process::Command,
};
use uuid::Uuid;

/// Owns a freshly created temporary directory and removes ONLY that directory on Drop.
struct TempDirGuard {
    path: PathBuf,
}

impl TempDirGuard {
    fn new(prefix: &str) -> Self {
        let path = std::env::temp_dir().join(format!("{prefix}-{}", Uuid::new_v4()));
        fs::create_dir_all(&path).expect("create exclusive temp dir");
        Self { path }
    }
}

impl Drop for TempDirGuard {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.path);
    }
}

fn run_readonly_parse_both_in_child(codex_home: &Path, payload_json: &str) -> (Option<u8>, Option<u8>) {
    let out = Command::new(std::env::current_exe().expect("current_exe"))
        .args(["--exact", "readonly_parse_child", "--ignored", "--nocapture"])
        .env("CODEX_HOME", codex_home)
        .env("TRAYGENT_READONLY_PAYLOAD", payload_json)
        .output()
        .expect("spawn readonly child");
    assert!(
        out.status.success(),
        "readonly child failed: stdout={} stderr={}",
        String::from_utf8_lossy(&out.stdout),
        String::from_utf8_lossy(&out.stderr)
    );
    let stdout = String::from_utf8_lossy(&out.stdout);
    let parse_marker = |prefix: &str| {
        let marker = stdout
            .lines()
            .find_map(|l| l.strip_prefix(prefix))
            .expect("missing quota marker");
        if marker == "NONE" {
            None
        } else {
            Some(marker.parse::<u8>().expect("valid pct"))
        }
    };
    (parse_marker("TRAYGENT_QUOTA_5H="), parse_marker("TRAYGENT_QUOTA_7D="))
}

fn run_readonly_parse_in_child(codex_home: &Path, payload_json: &str) -> Option<u8> {
    run_readonly_parse_both_in_child(codex_home, payload_json).0
}

/// Strictly read-only child harness: NEVER writes or deletes any directory or file.
#[test]
#[ignore]
fn readonly_parse_child() {
    let payload = std::env::var("TRAYGENT_READONLY_PAYLOAD").expect("payload env");
    let parsed = CodexAdapter.parse(payload.as_bytes()).expect("parse payload");
    match parsed.quota.as_ref().and_then(|q| q.five_hour_remaining_pct) {
        Some(p) => println!("TRAYGENT_QUOTA_5H={p}"),
        None => println!("TRAYGENT_QUOTA_5H=NONE"),
    }
    match parsed.quota.as_ref().and_then(|q| q.weekly_remaining_pct) {
        Some(p) => println!("TRAYGENT_QUOTA_7D={p}"),
        None => println!("TRAYGENT_QUOTA_7D=NONE"),
    }
    match parsed.session_origin.as_deref() {
        Some(origin) => println!("TRAYGENT_ORIGIN={origin}"),
        None => println!("TRAYGENT_ORIGIN=NONE"),
    }
}

fn run_readonly_origin_in_child(codex_home: &Path, payload_json: &str) -> Option<String> {
    let out = Command::new(std::env::current_exe().expect("current_exe"))
        .args(["--exact", "readonly_parse_child", "--ignored", "--nocapture"])
        .env("CODEX_HOME", codex_home)
        .env("TRAYGENT_READONLY_PAYLOAD", payload_json)
        .output()
        .expect("spawn readonly child");
    assert!(out.status.success());
    let stdout = String::from_utf8_lossy(&out.stdout);
    let marker = stdout
        .lines()
        .find_map(|l| l.strip_prefix("TRAYGENT_ORIGIN="))
        .expect("missing TRAYGENT_ORIGIN marker");
    if marker == "NONE" { None } else { Some(marker.to_string()) }
}

#[test]
fn codex_memories_v2_origin_classification() {
    let guard = TempDirGuard::new("traygent-memories-origin");
    let mem_dir = guard.path.join("memories_v2");
    fs::create_dir_all(&mem_dir).unwrap();
    let user_same_name = guard.path.join("user_workspace").join("memories_v2");
    fs::create_dir_all(&user_same_name).unwrap();

    // 1. Path-only PreToolUse inside $CODEX_HOME/memories_v2 WITHOUT explicit source metadata:
    //    path is ONLY a clue -> unverified_memories (remains visible, never auto-hidden!)
    let path_only_payload = json!({
        "hook_event_name": "PreToolUse",
        "session_id": Uuid::new_v4().to_string(),
        "cwd": mem_dir
    });
    assert_eq!(
        run_readonly_origin_in_child(&guard.path, &path_only_payload.to_string()).as_deref(),
        Some("unverified_memories")
    );

    // 2. Human UserPromptSubmit inside $CODEX_HOME/memories_v2 -> user (remains visible)
    let user_open_mem = json!({
        "hook_event_name": "UserPromptSubmit",
        "session_id": Uuid::new_v4().to_string(),
        "cwd": mem_dir
    });
    assert_eq!(
        run_readonly_origin_in_child(&guard.path, &user_open_mem.to_string()).as_deref(),
        Some("user")
    );

    // 3. Ordinary project folder named `memories_v2` outside $CODEX_HOME/memories_v2 -> None (visible user task)
    let normal_proj = json!({
        "hook_event_name": "PreToolUse",
        "session_id": Uuid::new_v4().to_string(),
        "cwd": user_same_name
    });
    assert_eq!(run_readonly_origin_in_child(&guard.path, &normal_proj.to_string()), None);

    // 4. Explicit internal source metadata -> internal_maintenance (default hidden, not counted)
    let explicit_src = json!({
        "hook_event_name": "PreToolUse",
        "session_id": Uuid::new_v4().to_string(),
        "source": "memory_consolidation"
    });
    assert_eq!(
        run_readonly_origin_in_child(&guard.path, &explicit_src.to_string()).as_deref(),
        Some("internal_maintenance")
    );
}

#[test]
fn missing_turn_id_in_prior_task_started_never_backfills_new_turn() {
    // Exact replay of r3missing.rs: Turn A has task_started WITHOUT turn_id, token_count(37%),
    // and NO task_complete. Turn B arrives with turn_id="B" before B's rollout lines flush.
    let guard = TempDirGuard::new("traygent-r3-missing");
    let day = guard.path.join("sessions/2026/12/25");
    fs::create_dir_all(&day).unwrap();
    let sid = Uuid::new_v4().to_string();
    let path = day.join(format!("rollout-day-{sid}.jsonl"));

    let mut data = String::from(concat!(
        r#"{"payload":{"type":"task_started"}}"#, "\n",
        r#"{"payload":{"type":"token_count","rate_limits":{"limit_id":"codex","primary":{"used_percent":37,"window_minutes":300}}}}"#, "\n",
    ));
    fs::write(&path, &data).unwrap();

    let parse_b = |event: &str| {
        let obj = json!({
            "hook_event_name": event,
            "turn_id": "B",
            "session_id": sid,
            "transcript_path": path
        });
        run_readonly_parse_in_child(&guard.path, &obj.to_string())
    };

    // 1. UserPromptSubmit(B) -> None; PreToolUse(B) before B's task_started -> MUST be None (never 63%)!
    assert_eq!(parse_b("UserPromptSubmit"), None);
    assert_eq!(parse_b("PreToolUse"), None);

    // 2. B's task_started(B) flushes -> still None.
    data.push_str(r#"{"payload":{"type":"task_started","turn_id":"B"}}"#);
    data.push('\n');
    fs::write(&path, &data).unwrap();
    assert_eq!(parse_b("PreToolUse"), None);

    // 3. B's user_message + token_count(20%) flush -> PostToolUse and Stop both return Some(80).
    data.push_str(r#"{"type":"event_msg","payload":{"type":"user_message","message":"test"}}"#);
    data.push('\n');
    data.push_str(r#"{"type":"event_msg","payload":{"type":"token_count","rate_limits":{"limit_id":"codex","primary":{"used_percent":20,"window_minutes":300}}}}"#);
    data.push('\n');
    fs::write(&path, &data).unwrap();
    assert_eq!(parse_b("PostToolUse"), Some(80));
    assert_eq!(parse_b("Stop"), Some(80));
}

#[test]
fn inherited_env_never_writes_or_deletes_external_sentinel() {
    // Even if TRAYGENT_QUOTA_TEST_CHILD=yes and CODEX_HOME=<sentinel> are inherited,
    // running normal tests must NEVER write to or delete the sentinel directory.
    let sentinel = TempDirGuard::new("traygent-sentinel");
    let marker_file = sentinel.path.join("do-not-touch.txt");
    fs::write(&marker_file, "intact").unwrap();

    let status = Command::new(std::env::current_exe().unwrap())
        .args(["--exact", "delayed_turn_b_never_backfills_turn_a_quota"])
        .env("TRAYGENT_QUOTA_TEST_CHILD", "yes")
        .env("CODEX_HOME", &sentinel.path)
        .status()
        .unwrap();
    assert!(status.success());
    assert!(sentinel.path.exists(), "sentinel dir must still exist");
    assert_eq!(fs::read_to_string(&marker_file).unwrap(), "intact");
    let entries: Vec<_> = fs::read_dir(&sentinel.path).unwrap().collect();
    assert_eq!(entries.len(), 1, "no extra files may be written to external CODEX_HOME");
}

#[test]
fn delayed_turn_b_never_backfills_turn_a_quota() {
    let guard = TempDirGuard::new("traygent-delay");
    let day = guard.path.join("sessions/2026/12/25");
    fs::create_dir_all(&day).unwrap();
    let sid = Uuid::new_v4().to_string();
    let other_sid = Uuid::new_v4().to_string();
    let path = day.join(format!("rollout-day-{sid}.jsonl"));

    let turn_a = concat!(
        r#"{"payload":{"type":"task_started","turn_id":"A"}}"#, "\n",
        r#"{"payload":{"type":"token_count","rate_limits":{"limit_id":"codex","primary":{"used_percent":37,"window_minutes":300}}}}"#, "\n",
        r#"{"payload":{"type":"task_complete","turn_id":"A"}}"#, "\n",
    );
    fs::write(&path, turn_a).unwrap();

    let parse_with = |event: &str, session: &str, turn_id: Option<&str>| {
        let mut obj = json!({
            "hook_event_name": event,
            "session_id": session,
            "transcript_path": path
        });
        if let Some(tid) = turn_id {
            obj["turn_id"] = json!(tid);
        }
        run_readonly_parse_in_child(&guard.path, &obj.to_string())
    };

    // 1. Turn B starts before its task_started is flushed to rollout -> must NOT backfill Turn A's 63%!
    assert_eq!(parse_with("UserPromptSubmit", &sid, Some("B")), None);
    assert_eq!(parse_with("PreToolUse", &sid, Some("B")), None);
    // Even without turn_id, PreToolUse after task_complete must NOT backfill Turn A's 63%.
    assert_eq!(parse_with("PreToolUse", &sid, None), None);
    // Stop for Turn B when rollout only has Turn A's task_complete(A) -> must NOT steal Turn A's 63%.
    assert_eq!(parse_with("Stop", &sid, Some("B")), None);
    // Stop for Turn A itself -> still resolves 63%.
    assert_eq!(parse_with("Stop", &sid, Some("A")), Some(63));

    // 2. Turn B's task_started flushes (still no token_count for B) -> remains None.
    let mut data = String::from(turn_a);
    data.push_str(r#"{"payload":{"type":"task_started","turn_id":"B"}}"#);
    data.push('\n');
    fs::write(&path, &data).unwrap();
    assert_eq!(parse_with("PreToolUse", &sid, Some("B")), None);

    // 3. Turn B writes fresh token_count (used_percent=20) + half-written trailing line -> live 80% before Stop!
    data.push_str(r#"{"payload":{"type":"token_count","rate_limits":{"limit_id":"codex","primary":{"used_percent":20,"window_minutes":300}}}}"#);
    data.push('\n');
    data.push_str(r#"{"payload":{"type":"token_count","rate_limits":{"#); // half line
    fs::write(&path, &data).unwrap();
    assert_eq!(parse_with("PostToolUse", &sid, Some("B")), Some(80));
    assert_eq!(parse_with("PermissionRequest", &sid, Some("B")), Some(80));
    assert_eq!(parse_with("Stop", &sid, Some("B")), Some(80));

    // 4. Cross-session isolation: other session ID never borrows this session's 80%.
    assert_eq!(parse_with("PostToolUse", &other_sid, Some("B")), None);
}

#[test]
fn same_turn_user_message_preserves_live_quota_and_boundary() {
    let guard = TempDirGuard::new("traygent-r3-user-msg");
    let day = guard.path.join("sessions/2026/12/25");
    fs::create_dir_all(&day).unwrap();
    let sid = Uuid::new_v4().to_string();
    let other_sid = Uuid::new_v4().to_string();
    let path = day.join(format!("rollout-day-{sid}.jsonl"));

    let turn_a = concat!(
        r#"{"payload":{"type":"task_started","turn_id":"A"}}"#, "\n",
        r#"{"payload":{"type":"token_count","rate_limits":{"limit_id":"codex","primary":{"used_percent":37,"window_minutes":300}}}}"#, "\n",
        r#"{"payload":{"type":"task_complete","turn_id":"A"}}"#, "\n",
    );
    let parse_with = |event: &str, session: &str, turn_id: Option<&str>| {
        let mut obj = json!({
            "hook_event_name": event,
            "session_id": session,
            "transcript_path": path
        });
        if let Some(tid) = turn_id {
            obj["turn_id"] = json!(tid);
        }
        run_readonly_parse_in_child(&guard.path, &obj.to_string())
    };

    // Control & r2.rs exact replay: both `user_message` and `other_event` between task_started(B) and token_count(20%)
    // must yield 80% on PostToolUse and Stop, while never backfilling Turn A's 63% before B has a sample.
    for mid_event in ["user_message", "other_event"] {
        let mut data = String::from(turn_a);
        fs::write(&path, &data).unwrap();
        assert_eq!(parse_with("UserPromptSubmit", &sid, Some("B")), None);
        assert_eq!(parse_with("PreToolUse", &sid, Some("B")), None);

        data.push_str(r#"{"payload":{"type":"task_started","turn_id":"B"}}"#);
        data.push('\n');
        data.push_str(&format!(r#"{{"type":"event_msg","payload":{{"type":"{mid_event}","message":"test"}}}}"#));
        data.push('\n');
        fs::write(&path, &data).unwrap();
        // New message with no sample yet -> must still be None (never borrow 63% from A).
        assert_eq!(parse_with("PreToolUse", &sid, Some("B")), None);

        // Append Turn B token_count (used_percent=20) + half-written trailing line -> 80% before Stop & at Stop.
        data.push_str(r#"{"type":"event_msg","payload":{"type":"token_count","rate_limits":{"limit_id":"codex","primary":{"used_percent":20,"window_minutes":300}}}}"#);
        data.push('\n');
        data.push_str(r#"{"type":"event_msg","payload":{"type":"token_count","rate_limits":{"#);
        fs::write(&path, &data).unwrap();

        assert_eq!(parse_with("PostToolUse", &sid, Some("B")), Some(80), "mid_event={mid_event} PostToolUse");
        assert_eq!(parse_with("Stop", &sid, Some("B")), Some(80), "mid_event={mid_event} Stop");
        // Missing turn_id on same active turn still gets 80%
        assert_eq!(parse_with("PostToolUse", &sid, None), Some(80), "mid_event={mid_event} no turn_id");
        // Wrong turn_id ("C") must NOT borrow B's 80%
        assert_eq!(parse_with("PostToolUse", &sid, Some("C")), None, "mid_event={mid_event} wrong turn");
        // Cross-session must NOT borrow 80%
        assert_eq!(parse_with("PostToolUse", &other_sid, Some("B")), None, "mid_event={mid_event} other session");
    }

    // Message boundary check: if a NEW user_message arrives after B's 20% sample with no newer sample yet -> None!
    let with_followup_msg = concat!(
        r#"{"payload":{"type":"task_started","turn_id":"B"}}"#, "\n",
        r#"{"type":"event_msg","payload":{"type":"user_message","message":"first"}}"#, "\n",
        r#"{"type":"event_msg","payload":{"type":"token_count","rate_limits":{"limit_id":"codex","primary":{"used_percent":20,"window_minutes":300}}}}"#, "\n",
        r#"{"type":"event_msg","payload":{"type":"user_message","message":"second"}}"#, "\n",
    );
    fs::write(&path, with_followup_msg).unwrap();
    assert_eq!(parse_with("PreToolUse", &sid, Some("B")), None);
}

#[test]
fn live_events_use_only_this_session_and_this_turn() {
    let guard = TempDirGuard::new("traygent-live");
    let id = Uuid::new_v4().to_string();
    let day = guard.path.join("sessions/2026/12/22");
    fs::create_dir_all(&day).unwrap();
    let path = day.join(format!("rollout-day-{id}.jsonl"));

    let read = |event: &str, session: &str| {
        let body = json!({"session_id": session, "hook_event_name": event, "transcript_path": path});
        run_readonly_parse_in_child(&guard.path, &body.to_string())
    };
    let start = json!({"payload":{"type":"task_started"}});
    let sample = |used| json!({"payload":{"type":"token_count","rate_limits":{
        "limit_id":"codex","primary":{"used_percent":used,"window_minutes":300}
    }}});

    fs::write(&path, format!("{}\n{start}\n", sample(10))).unwrap();
    assert_eq!(read("UserPromptSubmit", &id), None);
    assert_eq!(read("PreToolUse", &id), None);
    fs::write(&path, format!("{start}\n{}\n", sample(20))).unwrap();
    assert_eq!(read("PreToolUse", &id), Some(80));
    fs::write(&path, format!("{start}\n{}\n{}\n", sample(20), sample(37))).unwrap();
    assert_eq!(read("PostToolUse", &id), Some(63));
    assert_eq!(read("PermissionRequest", &id), Some(63));
    assert_eq!(read("Stop", &id), Some(63));
    assert_eq!(read("Stop", &Uuid::new_v4().to_string()), None);

    // Resumed conversation in older day dir (5th day folder: 22 behind 26/25/24/23) with NO transcript_path hint
    // must still resolve exact session (11% remaining) and never borrow newer day's 17%.
    let newer_id = Uuid::new_v4().to_string();
    for d in ["23", "24", "25", "26"] {
        fs::create_dir_all(guard.path.join("sessions/2026/12").join(d)).unwrap();
    }
    let newer_path = guard.path.join(format!("sessions/2026/12/26/rollout-2026-12-26-{newer_id}.jsonl"));
    fs::write(&newer_path, format!("{start}\n{}\n", sample(83))).unwrap();
    // Long output (>120 KiB) after rate_limits=89% + truncated last JSON line.
    let padding = format!("{{\"payload\":{{\"type\":\"tool_output\",\"text\":\"{}\"}}}}\n", "x".repeat(4096));
    let mut big_content = format!("{start}\n{}\n", sample(89));
    for _ in 0..32 {
        big_content.push_str(&padding);
    }
    big_content.push_str("{\"payload\":{\"type\":\"token_count\",\"rate_limits\":"); // half-written last line
    fs::write(&path, big_content).unwrap();

    let no_hint_stop = json!({"session_id": id, "hook_event_name": "Stop"});
    assert_eq!(run_readonly_parse_in_child(&guard.path, &no_hint_stop.to_string()), Some(11));

    // Edge cases: 0% remaining & weekly-only window (no 5h, no resets_at).
    let weekly_only = json!({"payload":{"type":"token_count","rate_limits":{
        "limit_id":"codex","secondary":{"used_percent":100.0,"window_minutes":10080}
    }}});
    fs::write(&newer_path, format!("{start}\n{weekly_only}\n")).unwrap();
    let weekly_payload = json!({"session_id": newer_id, "hook_event_name": "Stop", "transcript_path": newer_path});
    let (five_h, weekly) = run_readonly_parse_both_in_child(&guard.path, &weekly_payload.to_string());
    assert_eq!(five_h, None);
    assert_eq!(weekly, Some(0));
}

#[test]
fn ephemeral_memory_worker_is_not_an_interactive_prompt() {
    let guard = TempDirGuard::new("traygent-memory-worker");
    let home = &guard.path;
    let mem = home.join("memories_v2");
    let other = home.join("projects/memories_v2");
    let logs = home.join("sessions/2026/12/25");
    for dir in [&mem, &other, &logs] { fs::create_dir_all(dir).unwrap(); }
    let id = Uuid::new_v4().to_string();
    let mut body = json!({"hook_event_name":"UserPromptSubmit", "cwd":mem,
        "session_id":id,"turn_id":"turn-a","source":"desktop"});
    let check = |v: &serde_json::Value, want: &str| {
        assert_eq!(run_readonly_origin_in_child(home, &v.to_string()).as_deref(), Some(want));
    };
    let mut startup = body.clone();
    startup["turn_id"] = serde_json::Value::Null;
    startup["hook_event_name"] = json!("SessionStart");
    check(&startup, "unverified_memories");
    check(&body, "internal_maintenance");
    body["source"] = json!("user");
    check(&body, "user");
    body["source"] = json!("cli");
    body["cwd"] = json!(other);
    check(&body, "user");
    body["cwd"] = json!(mem);
    body["source"] = serde_json::Value::Null;
    check(&body, "internal_maintenance");
    body["hook_event_name"] = json!("PreToolUse");
    check(&body, "internal_maintenance");
    fs::write(logs.join(format!("rollout-test-{id}.jsonl")), "").unwrap();
    check(&body, "user");
    body["hook_event_name"] = json!("UserPromptSubmit");
    check(&body, "user");
    body["source"] = json!("desktop");
    body["session_source"] = json!("memory_consolidation");
    check(&body, "internal_maintenance");
}
