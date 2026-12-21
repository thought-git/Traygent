pub mod approval;
pub mod capability;
pub mod component;
pub mod envelope;
pub mod error;
pub mod event;
pub mod framing;
pub mod history;

pub const PROTOCOL_VERSION: u16 = 1;
pub const CORE_VERSION: &str = env!("CARGO_PKG_VERSION");

pub const MAX_HOOK_STDIN_BYTES: usize = 1024 * 1024; // 1 MiB
pub const MAX_HOOK_FRAME_BYTES: usize = 256 * 1024; // 256 KiB
pub const MAX_UI_FRAME_BYTES: usize = 1024 * 1024; // 1 MiB
pub const MAX_SUMMARY_BYTES: usize = 8 * 1024; // 8 KiB
pub const MAX_DIFF_PAGE_BYTES: usize = 64 * 1024; // 64 KiB
pub const MAX_JSON_DEPTH: usize = 32;
pub const MAX_PENDING_REQUESTS: usize = 128;
pub const MAX_HOOK_CONCURRENCY: usize = 256;

pub use approval::*;
pub use capability::*;
pub use component::*;
pub use envelope::*;
pub use error::*;
pub use event::*;
pub use framing::*;
pub use history::*;
