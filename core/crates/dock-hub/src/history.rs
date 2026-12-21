use std::collections::VecDeque;
use std::fs::{self, OpenOptions};
use std::io::{BufRead, BufReader, Write};
use std::path::{Path, PathBuf};
use std::time::{SystemTime, UNIX_EPOCH};

use dock_protocol::{AgentKind, HistoryRecord};
use tokio::sync::mpsc;

const MAX_IN_MEMORY_RECORDS: usize = 512;
const DEFAULT_RETENTION_DAYS: u64 = 7;

pub fn now_unix_ms() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis() as u64)
        .unwrap_or(0)
}

/// Stable short opaque tag (12 hex chars) derived from session_id via FNV-1a.
/// Prevents persisting raw paths or sensitive identifiers into history files.
pub fn redact_session_tag(session_id: &str) -> String {
    let mut hash: u64 = 0xcbf2_9ce4_8422_2325;
    for &b in session_id.as_bytes() {
        hash ^= b as u64;
        hash = hash.wrapping_mul(0x0000_0100_0000_01b3);
    }
    format!("s-{:012x}", hash & 0x0000_ffff_ffff_ffff)
}

enum HistoryWriteCmd {
    Append(HistoryRecord),
    Clear,
}

pub struct HistoryStore {
    recent: VecDeque<HistoryRecord>,
    writer_tx: Option<mpsc::Sender<HistoryWriteCmd>>,
}

impl HistoryStore {
    pub fn open(dir: Option<PathBuf>, retention_days: u64) -> Self {
        let retention = if retention_days == 0 {
            DEFAULT_RETENTION_DAYS
        } else {
            retention_days
        };
        let mut recent = VecDeque::with_capacity(MAX_IN_MEMORY_RECORDS);

        let writer_tx = if let Some(base_dir) = dir {
            if fs::create_dir_all(&base_dir).is_ok() {
                prune_old_files(&base_dir, retention);
                load_recent_records(&base_dir, &mut recent);
                let (tx, mut rx) = mpsc::channel::<HistoryWriteCmd>(512);
                let write_dir = base_dir;
                // Dedicated detached writer task: disk errors/full disk never block approval path.
                tokio::spawn(async move {
                    while let Some(cmd) = rx.recv().await {
                        let d = write_dir.clone();
                        let _ = tokio::task::spawn_blocking(move || match cmd {
                            HistoryWriteCmd::Append(rec) => {
                                let _ = append_record(&d, &rec);
                            }
                            HistoryWriteCmd::Clear => {
                                clear_all_files(&d);
                            }
                        })
                        .await;
                    }
                });
                Some(tx)
            } else {
                None
            }
        } else {
            None
        };

        Self { recent, writer_tx }
    }

    /// Record a redacted history event without ever blocking the broker.
    pub fn record(&mut self, rec: HistoryRecord) {
        if self.recent.len() >= MAX_IN_MEMORY_RECORDS {
            self.recent.pop_back();
        }
        self.recent.push_front(rec.clone());
        if let Some(tx) = &self.writer_tx {
            let _ = tx.try_send(HistoryWriteCmd::Append(rec));
        }
    }

    /// Clear all in-memory and persisted history files.
    pub fn clear(&mut self) {
        self.recent.clear();
        if let Some(tx) = &self.writer_tx {
            let _ = tx.try_send(HistoryWriteCmd::Clear);
        }
    }

    pub fn query(&self, limit: usize, agent: Option<AgentKind>) -> Vec<HistoryRecord> {
        let cap = limit.clamp(1, MAX_IN_MEMORY_RECORDS);
        self.recent
            .iter()
            .filter(|r| agent.as_ref().is_none_or(|a| &r.agent == a))
            .take(cap)
            .cloned()
            .collect()
    }
}

fn day_bucket(unix_ms: u64) -> u64 {
    unix_ms / 86_400_000
}

fn append_record(dir: &Path, rec: &HistoryRecord) -> std::io::Result<()> {
    let bucket = day_bucket(rec.timestamp_unix_ms);
    let path = dir.join(format!("history-day-{bucket}.ndjson"));
    let mut file = OpenOptions::new().create(true).append(true).open(path)?;
    let line = serde_json::to_string(rec).map_err(std::io::Error::other)?;
    writeln!(file, "{line}")?;
    Ok(())
}

fn clear_all_files(dir: &Path) {
    let Ok(entries) = fs::read_dir(dir) else {
        return;
    };
    for entry in entries.flatten() {
        let name = entry.file_name();
        let Some(s) = name.to_str() else { continue };
        if s.starts_with("history-day-") && s.ends_with(".ndjson") {
            let _ = fs::remove_file(entry.path());
        }
    }
}

fn prune_old_files(dir: &Path, retention_days: u64) {
    let today = day_bucket(now_unix_ms());
    let cutoff = today.saturating_sub(retention_days);
    let Ok(entries) = fs::read_dir(dir) else {
        return;
    };
    for entry in entries.flatten() {
        let name = entry.file_name();
        let Some(s) = name.to_str() else { continue };
        if let Some(rest) = s
            .strip_prefix("history-day-")
            .and_then(|r| r.strip_suffix(".ndjson"))
            && let Ok(bucket) = rest.parse::<u64>()
            && bucket < cutoff
        {
            let _ = fs::remove_file(entry.path());
        }
    }
}

fn load_recent_records(dir: &Path, out: &mut VecDeque<HistoryRecord>) {
    let Ok(entries) = fs::read_dir(dir) else {
        return;
    };
    let mut files: Vec<(u64, PathBuf)> = Vec::new();
    for entry in entries.flatten() {
        let name = entry.file_name();
        let Some(s) = name.to_str() else { continue };
        if let Some(rest) = s
            .strip_prefix("history-day-")
            .and_then(|r| r.strip_suffix(".ndjson"))
            && let Ok(bucket) = rest.parse::<u64>()
        {
            files.push((bucket, entry.path()));
        }
    }
    files.sort_by_key(|(b, _)| *b);

    let mut all = Vec::new();
    for (_, path) in files {
        let Ok(file) = fs::File::open(path) else {
            continue;
        };
        for line in BufReader::new(file).lines().map_while(Result::ok) {
            if line.trim().is_empty() {
                continue;
            }
            // Corrupt lines are skipped gracefully without breaking startup.
            if let Ok(rec) = serde_json::from_str::<HistoryRecord>(&line) {
                all.push(rec);
            }
        }
    }
    // Store newest first.
    for rec in all.into_iter().rev().take(MAX_IN_MEMORY_RECORDS) {
        out.push_back(rec);
    }
}
