pub mod broker;
pub mod history;
pub mod hook_server;
pub mod session;
pub mod ui_server;

use std::path::PathBuf;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::thread;

use dock_ipc::{IpcError, PipeListener, PipeRole, pipe_path};
use dock_policy::PolicySnapshot;
use tokio::sync::{mpsc, watch};

use crate::broker::{ApprovalBroker, BrokerCmd, BrokerConfig};

#[derive(Debug, Clone)]
pub struct HubConfig {
    pub pipe_scope: String,
    pub policy: PolicySnapshot,
    pub ui_offline_grace_ms: u64,
    pub review_challenge_ttl_ms: u64,
    pub max_pending: usize,
    pub history_dir: Option<PathBuf>,
    pub history_retention_days: u64,
}

impl Default for HubConfig {
    fn default() -> Self {
        Self {
            pipe_scope: dock_ipc::default_logon_scope(),
            policy: PolicySnapshot::default(),
            ui_offline_grace_ms: 500,
            review_challenge_ttl_ms: 45_000,
            max_pending: dock_protocol::MAX_PENDING_REQUESTS,
            history_dir: None,
            history_retention_days: 7,
        }
    }
}

pub struct RunningHub {
    pub hub_epoch: String,
    pub hook_pipe: String,
    pub ui_pipe: String,
    pub broker_tx: mpsc::Sender<BrokerCmd>,
    shutdown_tx: watch::Sender<bool>,
    hook_shutdown: dock_ipc::server::ShutdownHandle,
    ui_shutdown: dock_ipc::server::ShutdownHandle,
    stopped: Arc<AtomicBool>,
    accept_threads: Vec<thread::JoinHandle<()>>,
    broker_task: tokio::task::JoinHandle<()>,
}

impl RunningHub {
    pub fn start(config: HubConfig) -> Result<Self, IpcError> {
        let hook_pipe = pipe_path(&config.pipe_scope, PipeRole::Hook);
        let ui_pipe = pipe_path(&config.pipe_scope, PipeRole::Ui);

        // Bind both pipes eagerly using FILE_FLAG_FIRST_PIPE_INSTANCE so name squatting fails immediately (C12).
        let hook_listener = PipeListener::bind(&hook_pipe)?;
        let ui_listener = PipeListener::bind(&ui_pipe)?;
        let hook_shutdown = hook_listener.shutdown_handle();
        let ui_shutdown = ui_listener.shutdown_handle();

        let (broker_tx, broker_rx) = mpsc::channel(1024);
        let (shutdown_tx, shutdown_rx) = watch::channel(false);
        let stopped = Arc::new(AtomicBool::new(false));

        let broker = ApprovalBroker::new(
            BrokerConfig {
                policy: config.policy,
                ui_offline_grace_ms: config.ui_offline_grace_ms,
                review_challenge_ttl_ms: config.review_challenge_ttl_ms,
                max_pending: config.max_pending,
                history_dir: config.history_dir,
                history_retention_days: config.history_retention_days,
            },
            broker_rx,
            shutdown_rx.clone(),
        );
        let hub_epoch = broker.hub_epoch().to_string();
        let handle = tokio::runtime::Handle::current();
        let broker_task = handle.spawn(broker.run());

        let t_hook = hook_server::spawn_hook_acceptor(
            hook_listener,
            broker_tx.clone(),
            handle.clone(),
            stopped.clone(),
        );
        let t_ui =
            ui_server::spawn_ui_acceptor(ui_listener, broker_tx.clone(), handle, stopped.clone());

        Ok(Self {
            hub_epoch,
            hook_pipe,
            ui_pipe,
            broker_tx,
            shutdown_tx,
            hook_shutdown,
            ui_shutdown,
            stopped,
            accept_threads: vec![t_hook, t_ui],
            broker_task,
        })
    }

    pub async fn shutdown(mut self) {
        self.stopped.store(true, Ordering::SeqCst);
        let _ = self.shutdown_tx.send(true);
        self.hook_shutdown.signal();
        self.ui_shutdown.signal();
        for t in self.accept_threads.drain(..) {
            let _ = t.join();
        }
        let _ = self.broker_task.await;
    }
}
