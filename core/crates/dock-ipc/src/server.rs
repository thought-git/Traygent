use std::ptr::null;

use windows_sys::Win32::Foundation::{
    CloseHandle, ERROR_ACCESS_DENIED, ERROR_IO_PENDING, ERROR_PIPE_CONNECTED, GetLastError, HANDLE,
    INVALID_HANDLE_VALUE, WAIT_OBJECT_0, WAIT_TIMEOUT,
};
use windows_sys::Win32::Storage::FileSystem::{
    FILE_FLAG_FIRST_PIPE_INSTANCE, FILE_FLAG_OVERLAPPED, PIPE_ACCESS_DUPLEX,
};
use windows_sys::Win32::System::IO::{CancelIoEx, GetOverlappedResult, OVERLAPPED};
use windows_sys::Win32::System::Pipes::{
    ConnectNamedPipe, CreateNamedPipeW, PIPE_READMODE_BYTE, PIPE_REJECT_REMOTE_CLIENTS,
    PIPE_TYPE_BYTE, PIPE_UNLIMITED_INSTANCES, PIPE_WAIT,
};
use windows_sys::Win32::System::Threading::{SetEvent, WaitForMultipleObjects};

use crate::security::{OwnedSecurityDescriptor, build_pipe_security_descriptor};
use crate::stream::{OwnedEvent, create_manual_event, map_win32_io_err};
use crate::{Deadline, IpcError, PipeStream, to_wide_null};

const PIPE_BUFFER_SIZE: u32 = 64 * 1024;

pub struct PipeListener {
    name_wide: Vec<u16>,
    sd: OwnedSecurityDescriptor,
    pending_handle: HANDLE,
    shutdown_event: OwnedEvent,
}

unsafe impl Send for PipeListener {}

pub struct ShutdownHandle {
    event: HANDLE,
}

unsafe impl Send for ShutdownHandle {}
unsafe impl Sync for ShutdownHandle {}

impl ShutdownHandle {
    pub fn signal(&self) {
        unsafe {
            SetEvent(self.event);
        }
    }
}

impl PipeListener {
    /// Bind a Named Pipe server with explicit Logon SID DACL, PIPE_REJECT_REMOTE_CLIENTS,
    /// and FILE_FLAG_FIRST_PIPE_INSTANCE to detect name squatting.
    pub fn bind(pipe_name: &str) -> Result<Self, IpcError> {
        let sd = build_pipe_security_descriptor()?;
        let name_wide = to_wide_null(pipe_name);
        let first = create_instance(&name_wide, &sd, true)?;
        let shutdown_event = create_manual_event()?;
        Ok(Self {
            name_wide,
            sd,
            pending_handle: first,
            shutdown_event,
        })
    }

    pub fn shutdown_handle(&self) -> ShutdownHandle {
        ShutdownHandle {
            event: self.shutdown_event.0,
        }
    }

    /// Accept the next client connection and immediately create a fresh server instance.
    pub fn accept_until(&mut self, deadline: Option<Deadline>) -> Result<PipeStream, IpcError> {
        let handle = self.pending_handle;
        let event = create_manual_event()?;
        let mut overlapped: OVERLAPPED = unsafe { std::mem::zeroed() };
        overlapped.hEvent = event.0;

        let ok = unsafe { ConnectNamedPipe(handle, &mut overlapped) };
        let connected = if ok != 0 {
            true
        } else {
            let err = unsafe { GetLastError() };
            if err == ERROR_PIPE_CONNECTED {
                true
            } else if err == ERROR_IO_PENDING {
                let timeout_ms = match deadline {
                    Some(d) => d.remaining_ms().min(u32::MAX as u64 - 1) as u32,
                    None => windows_sys::Win32::System::Threading::INFINITE,
                };
                let handles = [event.0, self.shutdown_event.0];
                let wait = unsafe { WaitForMultipleObjects(2, handles.as_ptr(), 0, timeout_ms) };
                if wait == WAIT_OBJECT_0 {
                    let mut dummy: u32 = 0;
                    let res = unsafe { GetOverlappedResult(handle, &overlapped, &mut dummy, 1) };
                    if res != 0 {
                        true
                    } else {
                        return Err(map_win32_io_err(unsafe { GetLastError() }));
                    }
                } else {
                    unsafe {
                        CancelIoEx(handle, &overlapped);
                        let mut dummy: u32 = 0;
                        let _ = GetOverlappedResult(handle, &overlapped, &mut dummy, 1);
                    }
                    if wait == WAIT_OBJECT_0 + 1 {
                        return Err(IpcError::Cancelled);
                    }
                    if wait == WAIT_TIMEOUT {
                        return Err(IpcError::Timeout);
                    }
                    return Err(IpcError::Win32(unsafe { GetLastError() }));
                }
            } else {
                return Err(map_win32_io_err(err));
            }
        };

        if !connected {
            return Err(IpcError::BrokenPipe);
        }

        let next = create_instance(&self.name_wide, &self.sd, false)?;
        self.pending_handle = next;
        Ok(PipeStream::from_raw(handle, true))
    }
}

impl Drop for PipeListener {
    fn drop(&mut self) {
        if !self.pending_handle.is_null() && self.pending_handle != INVALID_HANDLE_VALUE {
            unsafe {
                CancelIoEx(self.pending_handle, null());
                CloseHandle(self.pending_handle);
            }
            self.pending_handle = INVALID_HANDLE_VALUE;
        }
    }
}

fn create_instance(
    name_wide: &[u16],
    sd: &OwnedSecurityDescriptor,
    first_instance: bool,
) -> Result<HANDLE, IpcError> {
    let mut open_mode = PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED;
    if first_instance {
        open_mode |= FILE_FLAG_FIRST_PIPE_INSTANCE;
    }
    let pipe_mode = PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS;
    let sa = sd.as_security_attributes();

    let handle = unsafe {
        CreateNamedPipeW(
            name_wide.as_ptr(),
            open_mode,
            pipe_mode,
            PIPE_UNLIMITED_INSTANCES,
            PIPE_BUFFER_SIZE,
            PIPE_BUFFER_SIZE,
            0,
            &sa,
        )
    };
    if handle.is_null() || handle == INVALID_HANDLE_VALUE {
        let err = unsafe { GetLastError() };
        if first_instance && err == ERROR_ACCESS_DENIED {
            return Err(IpcError::PipeNameTaken);
        }
        return Err(IpcError::Win32(err));
    }
    Ok(handle)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{PipeRole, connect_pipe, pipe_path};
    use dock_protocol::{Envelope, MessageBody, PingPayload};
    use std::thread;

    #[test]
    fn c12_first_pipe_instance_detects_name_squatting() {
        let scope = format!("test_squat_{}", std::process::id());
        let path = pipe_path(&scope, PipeRole::Hook);
        let _listener = PipeListener::bind(&path).expect("first bind should succeed");
        let second = PipeListener::bind(&path);
        assert!(matches!(second, Err(IpcError::PipeNameTaken)));
    }

    #[test]
    fn roundtrip_over_dual_pipes_and_missing_pipe_fast_fail() {
        let scope = format!("test_rt_{}", std::process::id());
        let missing = pipe_path(&format!("{scope}_none"), PipeRole::Hook);
        assert!(matches!(
            connect_pipe(&missing, Deadline::after_ms(50)),
            Err(IpcError::PipeNotFound)
        ));

        let path = pipe_path(&scope, PipeRole::Hook);
        let mut listener = PipeListener::bind(&path).unwrap();
        let path_clone = path.clone();

        let client_handle = thread::spawn(move || {
            let stream = connect_pipe(&path_clone, Deadline::after_ms(1000)).unwrap();
            let req = Envelope::with_id("m1", MessageBody::Ping(PingPayload { tick_ms: 100 }));
            stream
                .write_frame_until(&req, 4096, Deadline::after_ms(1000))
                .unwrap();
            let resp = stream
                .read_frame_until(4096, Deadline::after_ms(1000))
                .unwrap();
            assert_eq!(resp.message_id, "m2");
        });

        let server_stream = listener
            .accept_until(Some(Deadline::after_ms(2000)))
            .unwrap();
        assert!(server_stream.client_pid().is_some());
        let req = server_stream
            .read_frame_until(4096, Deadline::after_ms(1000))
            .unwrap();
        assert_eq!(req.message_id, "m1");
        let resp = Envelope::with_id("m2", MessageBody::Pong(PingPayload { tick_ms: 101 }));
        server_stream
            .write_frame_until(&resp, 4096, Deadline::after_ms(1000))
            .unwrap();

        client_handle.join().unwrap();
    }
}
