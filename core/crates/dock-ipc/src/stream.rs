use std::ptr::null;

use dock_protocol::{Envelope, decode_payload, encode_frame, parse_frame_len};
use windows_sys::Win32::Foundation::{
    CloseHandle, ERROR_BROKEN_PIPE, ERROR_IO_PENDING, ERROR_MORE_DATA, ERROR_NO_DATA,
    ERROR_PIPE_NOT_CONNECTED, GetLastError, HANDLE, INVALID_HANDLE_VALUE, WAIT_OBJECT_0,
    WAIT_TIMEOUT,
};
use windows_sys::Win32::Storage::FileSystem::{ReadFile, WriteFile};
use windows_sys::Win32::System::IO::{CancelIoEx, GetOverlappedResult, OVERLAPPED};
use windows_sys::Win32::System::Pipes::GetNamedPipeClientProcessId;
use windows_sys::Win32::System::Threading::{CreateEventW, WaitForSingleObject};

use crate::{Deadline, IpcError};

pub struct PipeStream {
    handle: HANDLE,
    is_server: bool,
}

// SAFETY: A Windows HANDLE may be moved between threads as long as concurrent access is synchronized.
unsafe impl Send for PipeStream {}
unsafe impl Sync for PipeStream {}

impl PipeStream {
    pub(crate) fn from_raw(handle: HANDLE, is_server: bool) -> Self {
        Self { handle, is_server }
    }

    pub fn client_pid(&self) -> Option<u32> {
        if !self.is_server {
            return None;
        }
        let mut pid: u32 = 0;
        let ok = unsafe { GetNamedPipeClientProcessId(self.handle, &mut pid) };
        if ok != 0 { Some(pid) } else { None }
    }

    pub fn read_exact_until(&self, buf: &mut [u8], deadline: Deadline) -> Result<(), IpcError> {
        let mut offset = 0usize;
        while offset < buf.len() {
            let n = self.read_chunk_until(&mut buf[offset..], deadline)?;
            if n == 0 {
                return Err(IpcError::BrokenPipe);
            }
            offset += n;
        }
        Ok(())
    }

    pub fn write_all_until(&self, buf: &[u8], deadline: Deadline) -> Result<(), IpcError> {
        let mut offset = 0usize;
        while offset < buf.len() {
            let n = self.write_chunk_until(&buf[offset..], deadline)?;
            if n == 0 {
                return Err(IpcError::BrokenPipe);
            }
            offset += n;
        }
        Ok(())
    }

    pub fn read_frame_until(
        &self,
        max_frame_bytes: usize,
        deadline: Deadline,
    ) -> Result<Envelope, IpcError> {
        let mut header = [0u8; 4];
        self.read_exact_until(&mut header, deadline)?;
        let len = parse_frame_len(header, max_frame_bytes)?;
        let mut payload = vec![0u8; len];
        self.read_exact_until(&mut payload, deadline)?;
        let env = decode_payload(&payload, max_frame_bytes)?;
        Ok(env)
    }

    pub fn write_frame_until(
        &self,
        envelope: &Envelope,
        max_frame_bytes: usize,
        deadline: Deadline,
    ) -> Result<(), IpcError> {
        let frame = encode_frame(envelope, max_frame_bytes)?;
        self.write_all_until(&frame, deadline)
    }

    fn read_chunk_until(&self, buf: &mut [u8], deadline: Deadline) -> Result<usize, IpcError> {
        if deadline.is_expired() {
            return Err(IpcError::Timeout);
        }
        let event = create_manual_event()?;
        let mut overlapped: OVERLAPPED = unsafe { std::mem::zeroed() };
        overlapped.hEvent = event.0;

        let to_read = buf.len().min(u32::MAX as usize) as u32;
        let mut transferred: u32 = 0;

        let ok = unsafe {
            ReadFile(
                self.handle,
                buf.as_mut_ptr(),
                to_read,
                &mut transferred,
                &mut overlapped,
            )
        };
        if ok != 0 {
            return Ok(transferred as usize);
        }

        let err = unsafe { GetLastError() };
        if err == ERROR_MORE_DATA {
            return Ok(transferred as usize);
        }
        if err != ERROR_IO_PENDING {
            return Err(map_win32_io_err(err));
        }

        wait_overlapped(self.handle, &mut overlapped, event.0, deadline)
    }

    fn write_chunk_until(&self, buf: &[u8], deadline: Deadline) -> Result<usize, IpcError> {
        if deadline.is_expired() {
            return Err(IpcError::Timeout);
        }
        let event = create_manual_event()?;
        let mut overlapped: OVERLAPPED = unsafe { std::mem::zeroed() };
        overlapped.hEvent = event.0;

        let to_write = buf.len().min(u32::MAX as usize) as u32;
        let mut transferred: u32 = 0;

        let ok = unsafe {
            WriteFile(
                self.handle,
                buf.as_ptr(),
                to_write,
                &mut transferred,
                &mut overlapped,
            )
        };
        if ok != 0 {
            return Ok(transferred as usize);
        }

        let err = unsafe { GetLastError() };
        if err != ERROR_IO_PENDING {
            return Err(map_win32_io_err(err));
        }

        wait_overlapped(self.handle, &mut overlapped, event.0, deadline)
    }
}

impl Drop for PipeStream {
    fn drop(&mut self) {
        if !self.handle.is_null() && self.handle != INVALID_HANDLE_VALUE {
            unsafe {
                // CloseHandle without DisconnectNamedPipe preserves buffered unread bytes
                // so clients finish reading the final HookResult frame before seeing EOF.
                CloseHandle(self.handle);
            }
        }
    }
}

pub(crate) struct OwnedEvent(pub HANDLE);

unsafe impl Send for OwnedEvent {}
unsafe impl Sync for OwnedEvent {}

impl Drop for OwnedEvent {
    fn drop(&mut self) {
        if !self.0.is_null() && self.0 != INVALID_HANDLE_VALUE {
            unsafe {
                CloseHandle(self.0);
            }
        }
    }
}

pub(crate) fn create_manual_event() -> Result<OwnedEvent, IpcError> {
    let h = unsafe { CreateEventW(null(), 1, 0, null()) };
    if h.is_null() {
        return Err(IpcError::Win32(unsafe { GetLastError() }));
    }
    Ok(OwnedEvent(h))
}

pub(crate) fn wait_overlapped(
    handle: HANDLE,
    overlapped: &mut OVERLAPPED,
    event: HANDLE,
    deadline: Deadline,
) -> Result<usize, IpcError> {
    let rem = deadline.remaining_ms().min(u32::MAX as u64 - 1) as u32;
    let wait = unsafe { WaitForSingleObject(event, rem) };
    if wait == WAIT_OBJECT_0 {
        let mut transferred: u32 = 0;
        let ok = unsafe { GetOverlappedResult(handle, overlapped, &mut transferred, 1) };
        if ok != 0 {
            return Ok(transferred as usize);
        }
        let err = unsafe { GetLastError() };
        if err == ERROR_MORE_DATA {
            return Ok(transferred as usize);
        }
        return Err(map_win32_io_err(err));
    }

    // Cancel pending overlapped I/O and wait for kernel completion before dropping stack OVERLAPPED!
    unsafe {
        CancelIoEx(handle, overlapped);
        let mut dummy: u32 = 0;
        let _ = GetOverlappedResult(handle, overlapped, &mut dummy, 1);
    }

    if wait == WAIT_TIMEOUT {
        Err(IpcError::Timeout)
    } else {
        Err(IpcError::Win32(unsafe { GetLastError() }))
    }
}

pub(crate) fn map_win32_io_err(err: u32) -> IpcError {
    match err {
        ERROR_BROKEN_PIPE | ERROR_PIPE_NOT_CONNECTED | ERROR_NO_DATA => IpcError::BrokenPipe,
        _ => IpcError::Win32(err),
    }
}
