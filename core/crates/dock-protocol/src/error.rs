use serde::{Deserialize, Serialize};
use thiserror::Error;

/// Standard protocol error codes. Never embed raw commands, file contents, or secrets.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum ErrorCode {
    InvalidFrame,
    InvalidPayload,
    UnsupportedVersion,
    UnsupportedAction,
    Unauthorized,
    RequestNotFound,
    RequestExpired,
    AlreadyResolved,
    RevisionMismatch,
    ReviewRequired,
    ReviewTokenInvalid,
    PolicyDenied,
    Overloaded,
    HubUnavailable,
    TransportTimeout,
}

#[derive(Debug, Error)]
pub enum ProtocolError {
    #[error("frame length {len} exceeds maximum {max}")]
    FrameTooLarge { len: usize, max: usize },

    #[error("empty frame")]
    EmptyFrame,

    #[error("invalid utf-8 in frame")]
    InvalidUtf8,

    #[error("json nesting depth exceeds limit {max}")]
    JsonTooDeep { max: usize },

    #[error("unsupported protocol version {got}, expected {expected}")]
    UnsupportedVersion { got: u16, expected: u16 },

    #[error("json error: {0}")]
    Json(#[from] serde_json::Error),

    #[error("i/o error: {0}")]
    Io(#[from] std::io::Error),
}

impl ProtocolError {
    pub fn code(&self) -> ErrorCode {
        match self {
            ProtocolError::FrameTooLarge { .. }
            | ProtocolError::EmptyFrame
            | ProtocolError::InvalidUtf8 => ErrorCode::InvalidFrame,
            ProtocolError::JsonTooDeep { .. } | ProtocolError::Json(_) => ErrorCode::InvalidPayload,
            ProtocolError::UnsupportedVersion { .. } => ErrorCode::UnsupportedVersion,
            ProtocolError::Io(_) => ErrorCode::TransportTimeout,
        }
    }
}
