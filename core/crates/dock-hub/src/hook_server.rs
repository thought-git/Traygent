use std::sync::Arc;
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::thread;

use dock_ipc::{Deadline, IpcError, PipeListener, PipeStream, monotonic_tick_ms};
use dock_protocol::{
    Envelope, ErrorCode, ErrorPayload, MAX_HOOK_CONCURRENCY, MAX_HOOK_FRAME_BYTES, MessageBody,
    PingPayload,
};
use tokio::runtime::Handle;
use tokio::sync::{mpsc, oneshot};

use crate::broker::{BrokerCmd, HookSubmissionReply};

pub fn spawn_hook_acceptor(
    mut listener: PipeListener,
    broker_tx: mpsc::Sender<BrokerCmd>,
    rt: Handle,
    stopped: Arc<AtomicBool>,
) -> thread::JoinHandle<()> {
    let active_conns = Arc::new(AtomicUsize::new(0));

    thread::spawn(move || {
        while !stopped.load(Ordering::SeqCst) {
            match listener.accept_until(None) {
                Ok(stream) => {
                    let prev = active_conns.fetch_add(1, Ordering::SeqCst);
                    if prev >= MAX_HOOK_CONCURRENCY {
                        active_conns.fetch_sub(1, Ordering::SeqCst);
                        let err_env = Envelope::new(MessageBody::Error(ErrorPayload {
                            code: ErrorCode::Overloaded,
                            request_id: None,
                            detail_code: None,
                        }));
                        let _ = stream.write_frame_until(
                            &err_env,
                            MAX_HOOK_FRAME_BYTES,
                            Deadline::after_ms(200),
                        );
                        continue;
                    }
                    let tx = broker_tx.clone();
                    let rt_clone = rt.clone();
                    let counter = active_conns.clone();
                    thread::spawn(move || {
                        handle_hook_connection(stream, tx, rt_clone);
                        counter.fetch_sub(1, Ordering::SeqCst);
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

fn handle_hook_connection(stream: PipeStream, broker_tx: mpsc::Sender<BrokerCmd>, rt: Handle) {
    let read_deadline = Deadline::after_ms(2_000);
    let env = match stream.read_frame_until(MAX_HOOK_FRAME_BYTES, read_deadline) {
        Ok(e) => e,
        Err(e) => {
            let err_env = Envelope::new(MessageBody::Error(ErrorPayload {
                code: e.code(),
                request_id: None,
                detail_code: None,
            }));
            let _ =
                stream.write_frame_until(&err_env, MAX_HOOK_FRAME_BYTES, Deadline::after_ms(300));
            return;
        }
    };

    match env.body {
        MessageBody::Ping(_) => {
            let pong = Envelope::new(MessageBody::Pong(PingPayload {
                tick_ms: monotonic_tick_ms(),
            }));
            let _ = stream.write_frame_until(&pong, MAX_HOOK_FRAME_BYTES, Deadline::after_ms(500));
        }
        MessageBody::HookSubmit(submit) => {
            let write_deadline = Deadline::from_tick_ms(submit.deadline_tick_ms)
                .min(Deadline::after_ms(submit.remaining_ms.saturating_add(500)));
            let (reply_tx, reply_rx) = oneshot::channel();
            if broker_tx
                .blocking_send(BrokerCmd::SubmitHook {
                    submit,
                    reply: reply_tx,
                })
                .is_err()
            {
                return;
            }
            let Ok(sub_reply) = reply_rx.blocking_recv() else {
                return;
            };

            match sub_reply {
                HookSubmissionReply::Immediate(res) => {
                    let out = Envelope::new(MessageBody::HookResult(res));
                    let _ = stream.write_frame_until(
                        &out,
                        MAX_HOOK_FRAME_BYTES,
                        Deadline::after_ms(500),
                    );
                }
                HookSubmissionReply::Pending {
                    accepted,
                    mut result_rx,
                } => {
                    let req_id = accepted.request_id.clone();
                    let ack_env = Envelope::new(MessageBody::HookAccepted(accepted));
                    if stream
                        .write_frame_until(&ack_env, MAX_HOOK_FRAME_BYTES, Deadline::after_ms(500))
                        .is_err()
                    {
                        let _ = broker_tx.blocking_send(BrokerCmd::CancelHook {
                            request_id: req_id,
                            reason_code: "HOOK_DISCONNECTED".into(),
                        });
                        return;
                    }

                    // Poll concurrently for either broker decision OR hook peer cancel/disconnect (B07, D09).
                    loop {
                        match result_rx.try_recv() {
                            Ok(res) => {
                                let out = Envelope::new(MessageBody::HookResult(res));
                                let _ = stream.write_frame_until(
                                    &out,
                                    MAX_HOOK_FRAME_BYTES,
                                    Deadline::after_ms(1_000),
                                );
                                return;
                            }
                            Err(oneshot::error::TryRecvError::Closed) => return,
                            Err(oneshot::error::TryRecvError::Empty) => {}
                        }

                        if write_deadline.is_expired() {
                            let _ = broker_tx.blocking_send(BrokerCmd::CancelHook {
                                request_id: req_id,
                                reason_code: "TRANSPORT_TIMEOUT".into(),
                            });
                            return;
                        }

                        // Short overlapped peek/read (40ms slice) to detect peer disconnect or hook.cancel.
                        let slice_deadline = Deadline::after_ms(40).min(write_deadline);
                        match stream.read_frame_until(MAX_HOOK_FRAME_BYTES, slice_deadline) {
                            Ok(Envelope {
                                body: MessageBody::HookCancel(c),
                                ..
                            }) => {
                                let _ = broker_tx.blocking_send(BrokerCmd::CancelHook {
                                    request_id: req_id,
                                    reason_code: c.reason_code,
                                });
                                return;
                            }
                            Ok(_) => {
                                // Role isolation (C01): Hook pipe rejects any unauthorized message.
                                let err_env = Envelope::new(MessageBody::Error(ErrorPayload {
                                    code: ErrorCode::Unauthorized,
                                    request_id: Some(req_id.clone()),
                                    detail_code: Some("HOOK_PIPE_FORBIDDEN".into()),
                                }));
                                let _ = stream.write_frame_until(
                                    &err_env,
                                    MAX_HOOK_FRAME_BYTES,
                                    Deadline::after_ms(300),
                                );
                                let _ = broker_tx.blocking_send(BrokerCmd::CancelHook {
                                    request_id: req_id,
                                    reason_code: "UNAUTHORIZED".into(),
                                });
                                return;
                            }
                            Err(IpcError::Timeout) => continue,
                            Err(_) => {
                                let _ = broker_tx.blocking_send(BrokerCmd::CancelHook {
                                    request_id: req_id,
                                    reason_code: "HOOK_DISCONNECTED".into(),
                                });
                                return;
                            }
                        }
                    }
                }
            }
        }
        // Strict role isolation (C01): Hook pipe cannot submit UI approval decisions or review requests.
        _ => {
            let err_env = Envelope::new(MessageBody::Error(ErrorPayload {
                code: ErrorCode::Unauthorized,
                request_id: None,
                detail_code: Some("HOOK_PIPE_ROLE_ONLY".into()),
            }));
            let _ =
                stream.write_frame_until(&err_env, MAX_HOOK_FRAME_BYTES, Deadline::after_ms(300));
        }
    }
    let _ = rt;
}
