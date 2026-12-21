use std::ptr::{null, null_mut};

use windows_sys::Win32::Foundation::{
    ERROR_FILE_NOT_FOUND, ERROR_PIPE_BUSY, GENERIC_READ, GENERIC_WRITE, GetLastError,
    INVALID_HANDLE_VALUE,
};
use windows_sys::Win32::Storage::FileSystem::{CreateFileW, FILE_FLAG_OVERLAPPED, OPEN_EXISTING};
use windows_sys::Win32::System::Pipes::WaitNamedPipeW;

use crate::{Deadline, IpcError, PipeStream, to_wide_null};

/// Connect to an existing Named Pipe within the given deadline.
/// Immediately returns `PipeNotFound` if the Hub is not running (no spin-wait).
pub fn connect_pipe(pipe_name: &str, deadline: Deadline) -> Result<PipeStream, IpcError> {
    let wide = to_wide_null(pipe_name);
    loop {
        if deadline.is_expired() {
            return Err(IpcError::Timeout);
        }
        let handle = unsafe {
            CreateFileW(
                wide.as_ptr(),
                GENERIC_READ | GENERIC_WRITE,
                0,
                null(),
                OPEN_EXISTING,
                FILE_FLAG_OVERLAPPED,
                null_mut(),
            )
        };
        if !handle.is_null() && handle != INVALID_HANDLE_VALUE {
            return Ok(PipeStream::from_raw(handle, false));
        }

        let err = unsafe { GetLastError() };
        match err {
            ERROR_FILE_NOT_FOUND => return Err(IpcError::PipeNotFound),
            ERROR_PIPE_BUSY => {
                let rem = deadline.remaining_ms();
                if rem == 0 {
                    return Err(IpcError::Timeout);
                }
                let wait_ms = rem.min(10) as u32;
                let ok = unsafe { WaitNamedPipeW(wide.as_ptr(), wait_ms) };
                if ok == 0 {
                    let werr = unsafe { GetLastError() };
                    if werr == ERROR_FILE_NOT_FOUND {
                        return Err(IpcError::PipeNotFound);
                    }
                    if deadline.is_expired() {
                        return Err(IpcError::Timeout);
                    }
                }
            }
            _ => return Err(IpcError::Win32(err)),
        }
    }
}
