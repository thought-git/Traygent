pub mod client;
pub mod deadline;
pub mod security;
pub mod server;
pub mod stream;

use dock_protocol::{ErrorCode, ProtocolError};
use thiserror::Error;

pub use client::connect_pipe;
pub use deadline::{Deadline, monotonic_tick_ms};
pub use security::{PipeRole, default_logon_scope, pipe_path};
pub use server::PipeListener;
pub use stream::PipeStream;

#[derive(Debug, Error)]
pub enum IpcError {
    #[error("named pipe not found")]
    PipeNotFound,

    #[error("named pipe name already taken")]
    PipeNameTaken,

    #[error("pipe broken or closed by peer")]
    BrokenPipe,

    #[error("operation timed out")]
    Timeout,

    #[error("operation cancelled")]
    Cancelled,

    #[error("security descriptor error (win32={0})")]
    Security(u32),

    #[error("protocol error: {0}")]
    Protocol(#[from] ProtocolError),

    #[error("win32 i/o error (code={0})")]
    Win32(u32),
}

impl IpcError {
    pub fn code(&self) -> ErrorCode {
        match self {
            IpcError::PipeNotFound => ErrorCode::HubUnavailable,
            IpcError::PipeNameTaken | IpcError::Security(_) => ErrorCode::Unauthorized,
            IpcError::BrokenPipe | IpcError::Timeout | IpcError::Cancelled | IpcError::Win32(_) => {
                ErrorCode::TransportTimeout
            }
            IpcError::Protocol(e) => e.code(),
        }
    }
}

pub(crate) fn to_wide_null(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}
