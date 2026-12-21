use std::sync::Arc;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::thread;

use dock_ipc::{Deadline, IpcError, PipeListener, PipeStream, monotonic_tick_ms};
use dock_protocol::{
    Envelope, ErrorCode, ErrorPayload, MAX_UI_FRAME_BYTES, MessageBody, PingPayload,
};
use tokio::runtime::Handle;
use tokio::sync::{mpsc, oneshot};

use crate::broker::BrokerCmd;

static NEXT_UI_CONN_ID: AtomicU64 = AtomicU64::new(1);

pub fn spawn_ui_acceptor(
    mut listener: PipeListener,
    broker_tx: mpsc::Sender<BrokerCmd>,
    rt: Handle,
    stopped: Arc<AtomicBool>,
) -> thread::JoinHandle<()> {
    thread::spawn(move || {
        while !stopped.load(Ordering::SeqCst) {
            match listener.accept_until(None) {
                Ok(stream) => {
                    let conn_id = NEXT_UI_CONN_ID.fetch_add(1, Ordering::SeqCst);
                    let tx = broker_tx.clone();
                    let rt_clone = rt.clone();
                    let stop_clone = stopped.clone();
                    thread::spawn(move || {
                        handle_ui_connection(conn_id, stream, tx, rt_clone, stop_clone);
                    });
                }
                Err(IpcError::Cancelled) => break,
                Err(_) => {
                    if stopped.load(Ordering::SeqCst) {
                        break;
                    }
                }
            }
        }
    })
}

fn handle_ui_connection(
    conn_id: u64,
    stream: PipeStream,
    broker_tx: mpsc::Sender<BrokerCmd>,
    _rt: Handle,
    stopped: Arc<AtomicBool>,
) {
    let stream = Arc::new(stream);
    let (push_tx, mut push_rx) = mpsc::channel::<Envelope>(2048);

    // Wait briefly for initial ui.hello (or auto-register on first valid UI message).
    let first = match stream.read_frame_until(MAX_UI_FRAME_BYTES, Deadline::after_ms(5_000)) {
        Ok(env) => env,
        Err(e) => {
            let err_env = Envelope::new(MessageBody::Error(ErrorPayload {
                code: e.code(),
                request_id: None,
                detail_code: None,
            }));
            let _ = stream.write_frame_until(&err_env, MAX_UI_FRAME_BYTES, Deadline::after_ms(300));
            return;
        }
    };

    if !matches!(first.body, MessageBody::UiHello(_)) {
        let err_env = Envelope::new(MessageBody::Error(ErrorPayload {
            code: ErrorCode::Unauthorized,
            request_id: None,
            detail_code: Some("UI_HELLO_REQUIRED".into()),
        }));
        let _ = stream.write_frame_until(&err_env, MAX_UI_FRAME_BYTES, Deadline::after_ms(300));
        return;
    }

    let (snap_tx, snap_rx) = oneshot::channel();
    if broker_tx
        .blocking_send(BrokerCmd::UiConnect {
            conn_id,
            tx: push_tx.clone(),
            reply: snap_tx,
        })
        .is_err()
    {
        return;
    }
    let Ok(snapshot) = snap_rx.blocking_recv() else {
        return;
    };

    if stream
        .write_frame_until(
            &Envelope::new(MessageBody::UiSnapshot(snapshot)),
            MAX_UI_FRAME_BYTES,
            Deadline::after_ms(2_000),
        )
        .is_err()
    {
        let _ = broker_tx.blocking_send(BrokerCmd::UiDisconnect { conn_id });
        return;
    }

    // Dedicated writer thread for outbound push/response frames (overlapped Win32 handle allows
    // concurrent read + write without locking the broker).
    let writer_stream = stream.clone();
    let writer_stop = stopped.clone();
    let writer = thread::spawn(move || {
        while !writer_stop.load(Ordering::SeqCst) {
            let Some(env) = push_rx.blocking_recv() else {
                break;
            };
            if writer_stream
                .write_frame_until(&env, MAX_UI_FRAME_BYTES, Deadline::after_ms(2_000))
                .is_err()
            {
                break;
            }
        }
    });

    while !stopped.load(Ordering::SeqCst) {
        match stream.read_frame_until(MAX_UI_FRAME_BYTES, Deadline::after_ms(500)) {
            Ok(env) => {
                let response = match env.body {
                    MessageBody::Ping(_) => Some(Envelope::with_id(
                        env.message_id,
                        MessageBody::Pong(PingPayload {
                            tick_ms: monotonic_tick_ms(),
                        }),
                    )),
                    MessageBody::ApprovalReviewBegin(req) => {
                        let (rtx, rrx) = oneshot::channel();
                        if broker_tx
                            .blocking_send(BrokerCmd::ReviewBegin {
                                conn_id,
                                req,
                                reply: rtx,
                            })
                            .is_err()
                        {
                            break;
                        }
                        match rrx.blocking_recv() {
                            Ok(Ok(ch)) => Some(Envelope::with_id(
                                env.message_id,
                                MessageBody::ApprovalReviewChallenge(ch),
                            )),
                            Ok(Err(err)) => {
                                Some(Envelope::with_id(env.message_id, MessageBody::Error(err)))
                            }
                            Err(_) => break,
                        }
                    }
                    MessageBody::ApprovalDecide(req) => {
                        let (rtx, rrx) = oneshot::channel();
                        if broker_tx
                            .blocking_send(BrokerCmd::Decide {
                                conn_id,
                                req,
                                reply: rtx,
                            })
                            .is_err()
                        {
                            break;
                        }
                        match rrx.blocking_recv() {
                            Ok(Ok(resolved)) => Some(Envelope::with_id(
                                env.message_id,
                                MessageBody::ApprovalResolved(resolved),
                            )),
                            Ok(Err(err)) => {
                                Some(Envelope::with_id(env.message_id, MessageBody::Error(err)))
                            }
                            Err(_) => break,
                        }
                    }
                    MessageBody::UiMarkRead(req) => {
                        let (rtx, rrx) = oneshot::channel();
                        if broker_tx
                            .blocking_send(BrokerCmd::MarkRead { req, reply: rtx })
                            .is_err()
                        {
                            break;
                        }
                        match rrx.blocking_recv() {
                            Ok(Ok(_)) => Some(Envelope::with_id(
                                env.message_id,
                                MessageBody::Pong(PingPayload {
                                    tick_ms: monotonic_tick_ms(),
                                }),
                            )),
                            Ok(Err(err)) => {
                                Some(Envelope::with_id(env.message_id, MessageBody::Error(err)))
                            }
                            Err(_) => break,
                        }
                    }
                    MessageBody::HistoryQuery(req) => {
                        let (rtx, rrx) = oneshot::channel();
                        if broker_tx
                            .blocking_send(BrokerCmd::QueryHistory { req, reply: rtx })
                            .is_err()
                        {
                            break;
                        }
                        match rrx.blocking_recv() {
                            Ok(list) => Some(Envelope::with_id(
                                env.message_id,
                                MessageBody::HistoryList(list),
                            )),
                            Err(_) => break,
                        }
                    }
                    MessageBody::HistoryClear(req) => {
                        let (rtx, rrx) = oneshot::channel();
                        if broker_tx
                            .blocking_send(BrokerCmd::ClearHistory { req, reply: rtx })
                            .is_err()
                        {
                            break;
                        }
                        match rrx.blocking_recv() {
                            Ok(Ok(())) => Some(Envelope::with_id(
                                env.message_id,
                                MessageBody::Pong(PingPayload {
                                    tick_ms: monotonic_tick_ms(),
                                }),
                            )),
                            Ok(Err(err)) => {
                                Some(Envelope::with_id(env.message_id, MessageBody::Error(err)))
                            }
                            Err(_) => break,
                        }
                    }
                    _ => Some(Envelope::with_id(
                        env.message_id,
                        MessageBody::Error(ErrorPayload {
                            code: ErrorCode::Unauthorized,
                            request_id: None,
                            detail_code: Some("UI_PIPE_UNSUPPORTED_MSG".into()),
                        }),
                    )),
                };
                if let Some(resp) = response
                    && push_tx.blocking_send(resp).is_err()
                {
                    break;
                }
            }
            Err(IpcError::Timeout) => continue,
            Err(IpcError::Protocol(pe)) => {
                let _ = push_tx.blocking_send(Envelope::new(MessageBody::Error(ErrorPayload {
                    code: pe.code(),
                    request_id: None,
                    detail_code: None,
                })));
                break;
            }
            Err(_) => break,
        }
    }

    drop(push_tx);
    let _ = broker_tx.blocking_send(BrokerCmd::UiDisconnect { conn_id });
    let _ = writer.join();
}
