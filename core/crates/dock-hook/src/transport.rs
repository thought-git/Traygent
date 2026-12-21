use dock_adapters::FallbackReason;
use dock_ipc::{Deadline, IpcError, connect_pipe};
use dock_protocol::{
    Envelope, ErrorCode, HookResultPayload, HookSubmitPayload, MAX_HOOK_FRAME_BYTES, MessageBody,
};

pub fn submit_to_hub(
    pipe_name: &str,
    submit: HookSubmitPayload,
    connect_timeout_ms: u64,
    ack_timeout_ms: u64,
    hard_deadline: Deadline,
) -> Result<HookResultPayload, FallbackReason> {
    let connect_deadline = Deadline::after_ms(connect_timeout_ms).min(hard_deadline);
    let stream = match connect_pipe(pipe_name, connect_deadline) {
        Ok(s) => s,
        Err(IpcError::PipeNotFound) => return Err(FallbackReason::HubUnavailable),
        Err(_) => return Err(FallbackReason::TransportTimeout),
    };

    let write_deadline = Deadline::after_ms(connect_timeout_ms).min(hard_deadline);
    let env = Envelope::new(MessageBody::HookSubmit(submit));
    if stream
        .write_frame_until(&env, MAX_HOOK_FRAME_BYTES, write_deadline)
        .is_err()
    {
        return Err(FallbackReason::TransportTimeout);
    }

    // Wait for first response (either immediate hook.result or hook.accepted) within strict ACK budget (D02).
    let ack_deadline = Deadline::after_ms(ack_timeout_ms).min(hard_deadline);
    let first = match stream.read_frame_until(MAX_HOOK_FRAME_BYTES, ack_deadline) {
        Ok(f) => f,
        Err(_) => return Err(FallbackReason::TransportTimeout),
    };

    match first.body {
        MessageBody::HookResult(res) => Ok(res),
        MessageBody::HookAccepted(_) => {
            // Wait for final broker decision bounded strictly by hook's independent hard deadline (D03).
            match stream.read_frame_until(MAX_HOOK_FRAME_BYTES, hard_deadline) {
                Ok(Envelope {
                    body: MessageBody::HookResult(res),
                    ..
                }) => Ok(res),
                Ok(Envelope {
                    body: MessageBody::Error(e),
                    ..
                }) => Err(map_error_code(e.code)),
                _ => Err(FallbackReason::HookDeadlineExceeded),
            }
        }
        MessageBody::Error(e) => Err(map_error_code(e.code)),
        _ => Err(FallbackReason::TransportTimeout),
    }
}

fn map_error_code(code: ErrorCode) -> FallbackReason {
    match code {
        ErrorCode::Overloaded => FallbackReason::Overloaded,
        ErrorCode::PolicyDenied => FallbackReason::PolicyDenied,
        ErrorCode::HubUnavailable => FallbackReason::HubUnavailable,
        _ => FallbackReason::TransportTimeout,
    }
}
