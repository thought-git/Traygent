//! One invocation, one local cancellation ticket. Never carry a stop into the next prompt.
use dock_protocol::{EventKind, NormalizedEvent};
use std::fs;
use std::path::Path;
use std::time::{SystemTime, UNIX_EPOCH};
use uuid::Uuid;

pub fn observe(event: &mut NormalizedEvent) -> bool {
    let Ok(sid) = Uuid::parse_str(&event.session_id) else {
        return false;
    };
    let root = dock_protocol::resolve_data_root()
        .join("task-control")
        .join("antigravity");
    let active = root.join(format!("{sid}.active"));
    match event.event_kind {
        EventKind::SessionStart | EventKind::Stop => {
            let _ = fs::remove_file(active);
        }
        EventKind::PreInvocation => {
            let nonce = Uuid::new_v4().to_string();
            let _ = fs::remove_file(&active);
            if fs::create_dir_all(&root).is_ok() && fs::write(active, &nonce).is_ok() {
                event.turn_id = Some(nonce);
            }
        }
        EventKind::PostInvocation => {
            let Ok(token) = fs::read_to_string(&active) else {
                return false;
            };
            if fs::remove_file(&active).is_ok() {
                return consume(&root, &event.session_id, &token);
            }
        }
        _ => {}
    }
    false
}

fn consume(root: &Path, sid: &str, token: &str) -> bool {
    let Ok(id) = Uuid::parse_str(token) else {
        return false;
    };
    let req = root.join(format!("{id}.request"));
    if !fs::metadata(&req).is_ok_and(|m| m.len() <= 2048) {
        return false;
    }
    let Ok(bytes) = fs::read(&req) else {
        return false;
    };
    let Ok(v) = serde_json::from_slice::<serde_json::Value>(&bytes) else {
        return false;
    };
    let now = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_millis() as u64;
    let until = v["expires"].as_u64().unwrap_or_default();
    if v["session"] != sid || v["turn"] != token || until <= now || until > now + 8000 {
        return false;
    }
    if fs::remove_file(req).is_err() {
        return false;
    }
    let _ = fs::write(root.join(format!("{id}.ack")), "requested");
    true
}

#[cfg(test)]
mod tests {
    use super::*;
    use dock_protocol::{AdapterKind, AgentKind, Capabilities};

    fn make_evt(sid: &str, kind: EventKind) -> NormalizedEvent {
        NormalizedEvent {
            event_id: Uuid::new_v4().to_string(),
            agent: AgentKind::Antigravity,
            adapter: AdapterKind::AntigravityV1,
            event_kind: kind,
            session_id: sid.to_string(),
            turn_id: None,
            native_call_id: None,
            workspace_root: None,
            cwd: None,
            project_label: None,
            tool: None,
            termination_reason: None,
            fully_idle: None,
            quota: None,
            session_origin: None,
            capabilities: Capabilities::default(),
        }
    }

    #[test]
    fn task_control_targets_exact_child_and_rejects_expired_or_stale_tickets() {
        let tmp = std::env::temp_dir().join(format!("traygent-tc-{}", Uuid::new_v4()));
        let root = tmp.join("task-control").join("antigravity");
        fs::create_dir_all(&root).unwrap();

        let parent_sid = Uuid::new_v4().to_string();
        let child_sid = Uuid::new_v4().to_string();
        let parent_tok = Uuid::new_v4().to_string();
        let child_tok = Uuid::new_v4().to_string();
        let now = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_millis() as u64;

        // 1. Valid request for child only -> consumes child ticket, writes ack, leaves parent untouched.
        let child_req = root.join(format!("{child_tok}.request"));
        fs::write(
            &child_req,
            serde_json::json!({ "session": child_sid, "turn": child_tok, "expires": now + 5000 })
                .to_string(),
        )
        .unwrap();
        assert!(!consume(&root, &parent_sid, &parent_tok));
        assert!(consume(&root, &child_sid, &child_tok));
        assert_eq!(
            fs::read_to_string(root.join(format!("{child_tok}.ack"))).unwrap(),
            "requested"
        );
        // Duplicate consume must fail (one-shot ticket).
        assert!(!consume(&root, &child_sid, &child_tok));

        // 2. Expired request must never trigger termination.
        let expired_tok = Uuid::new_v4().to_string();
        fs::write(
            root.join(format!("{expired_tok}.request")),
            serde_json::json!({ "session": child_sid, "turn": expired_tok, "expires": now.saturating_sub(100) })
                .to_string(),
        )
        .unwrap();
        assert!(!consume(&root, &child_sid, &expired_tok));

        // 3. Mismatched session or far-future expiry (>8s) must be rejected.
        let bad_tok = Uuid::new_v4().to_string();
        fs::write(
            root.join(format!("{bad_tok}.request")),
            serde_json::json!({ "session": parent_sid, "turn": bad_tok, "expires": now + 5000 })
                .to_string(),
        )
        .unwrap();
        assert!(!consume(&root, &child_sid, &bad_tok));

        let far_tok = Uuid::new_v4().to_string();
        fs::write(
            root.join(format!("{far_tok}.request")),
            serde_json::json!({ "session": child_sid, "turn": far_tok, "expires": now + 60_000 })
                .to_string(),
        )
        .unwrap();
        assert!(!consume(&root, &child_sid, &far_tok));

        // Ensure event constructor compiles cleanly for observe() smoke.
        let _e = make_evt(&child_sid, EventKind::PreInvocation);
        let _ = fs::remove_dir_all(&tmp);
    }
}
