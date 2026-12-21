use std::ffi::c_void;
use std::ptr::{null, null_mut};

use windows_sys::Win32::Foundation::{CloseHandle, GetLastError, HANDLE, LocalFree};
use windows_sys::Win32::Security::Authorization::{
    ConvertSidToStringSidW, ConvertStringSecurityDescriptorToSecurityDescriptorW, SDDL_REVISION_1,
};
use windows_sys::Win32::Security::{
    GetTokenInformation, PSECURITY_DESCRIPTOR, SECURITY_ATTRIBUTES, TOKEN_GROUPS, TOKEN_QUERY,
    TOKEN_USER,
};

// Standard WinNT.h constant: #define SE_GROUP_LOGON_ID (0xC0000000L)
const SE_GROUP_LOGON_ID: u32 = 0xC000_0000;
use windows_sys::Win32::System::Threading::{GetCurrentProcess, OpenProcessToken};

use crate::{IpcError, to_wide_null};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum PipeRole {
    Hook,
    Ui,
}

impl PipeRole {
    pub fn suffix(self) -> &'static str {
        match self {
            PipeRole::Hook => "hook",
            PipeRole::Ui => "ui",
        }
    }
}

pub fn pipe_path(scope: &str, role: PipeRole) -> String {
    let clean: String = scope
        .chars()
        .filter(|c| c.is_ascii_alphanumeric() || *c == '-' || *c == '_')
        .take(64)
        .collect();
    let effective = if clean.is_empty() {
        "default"
    } else {
        clean.as_str()
    };
    format!(r"\\.\pipe\Traygent.v1.{}.{}", effective, role.suffix())
}

pub struct OwnedSecurityDescriptor {
    sd: PSECURITY_DESCRIPTOR,
}

// SAFETY: The underlying Windows security descriptor allocated by LocalAlloc is immutable after creation.
unsafe impl Send for OwnedSecurityDescriptor {}
unsafe impl Sync for OwnedSecurityDescriptor {}

impl OwnedSecurityDescriptor {
    pub fn as_security_attributes(&self) -> SECURITY_ATTRIBUTES {
        SECURITY_ATTRIBUTES {
            nLength: std::mem::size_of::<SECURITY_ATTRIBUTES>() as u32,
            lpSecurityDescriptor: self.sd,
            bInheritHandle: 0,
        }
    }
}

impl Drop for OwnedSecurityDescriptor {
    fn drop(&mut self) {
        if !self.sd.is_null() {
            unsafe {
                LocalFree(self.sd as _);
            }
        }
    }
}

#[derive(Debug, Clone)]
pub struct TokenIdentity {
    pub logon_sid: Option<String>,
    pub user_sid: String,
}

pub fn current_token_identity() -> Result<TokenIdentity, IpcError> {
    unsafe {
        let mut token: HANDLE = null_mut();
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) == 0 {
            return Err(IpcError::Security(GetLastError()));
        }
        let user_sid = query_user_sid(token);
        let logon_sid = query_logon_sid(token).ok().flatten();
        CloseHandle(token);
        Ok(TokenIdentity {
            logon_sid,
            user_sid: user_sid?,
        })
    }
}

pub fn default_logon_scope() -> String {
    match current_token_identity() {
        Ok(id) => {
            let source = id.logon_sid.as_deref().unwrap_or(id.user_sid.as_str());
            source
                .chars()
                .map(|c| if c.is_ascii_alphanumeric() { c } else { '_' })
                .collect()
        }
        Err(_) => "session".to_string(),
    }
}

/// Build an explicit protected DACL restricting pipe access strictly to the current logon session
/// (and current owner SID for multi-instance server creation), rejecting Everyone/Anonymous.
pub fn build_pipe_security_descriptor() -> Result<OwnedSecurityDescriptor, IpcError> {
    let id = current_token_identity()?;
    // D:P = Protected DACL (no inherited ACEs from Everyone/Users).
    // Grant full pipe control to current user SID (server instance creation) and
    // read/write client access strictly to current Logon SID when available.
    let sddl = if let Some(logon) = id.logon_sid {
        format!("D:P(A;;GA;;;{})(A;;GRGW;;;{})", id.user_sid, logon)
    } else {
        format!("D:P(A;;GA;;;{})", id.user_sid)
    };
    let wide = to_wide_null(&sddl);
    let mut sd: PSECURITY_DESCRIPTOR = null_mut();
    let ok = unsafe {
        ConvertStringSecurityDescriptorToSecurityDescriptorW(
            wide.as_ptr(),
            SDDL_REVISION_1,
            &mut sd,
            null_mut(),
        )
    };
    if ok == 0 || sd.is_null() {
        return Err(IpcError::Security(unsafe { GetLastError() }));
    }
    Ok(OwnedSecurityDescriptor { sd })
}

unsafe fn sid_to_string(sid: *mut c_void) -> Result<String, IpcError> {
    let mut wide_ptr: *mut u16 = null_mut();
    if unsafe { ConvertSidToStringSidW(sid, &mut wide_ptr) } == 0 || wide_ptr.is_null() {
        return Err(IpcError::Security(unsafe { GetLastError() }));
    }
    let mut len = 0usize;
    unsafe {
        while *wide_ptr.add(len) != 0 {
            len += 1;
        }
        let slice = std::slice::from_raw_parts(wide_ptr, len);
        let text = String::from_utf16_lossy(slice);
        LocalFree(wide_ptr as _);
        Ok(text)
    }
}

unsafe fn query_user_sid(token: HANDLE) -> Result<String, IpcError> {
    let mut needed: u32 = 0;
    unsafe {
        GetTokenInformation(token, 1 /* TokenUser */, null_mut(), 0, &mut needed);
    }
    if needed == 0 {
        return Err(IpcError::Security(unsafe { GetLastError() }));
    }
    let mut buf = vec![0u8; needed as usize];
    let ok = unsafe {
        GetTokenInformation(
            token,
            1, /* TokenUser */
            buf.as_mut_ptr() as *mut c_void,
            needed,
            &mut needed,
        )
    };
    if ok == 0 {
        return Err(IpcError::Security(unsafe { GetLastError() }));
    }
    let tu = unsafe { &*(buf.as_ptr() as *const TOKEN_USER) };
    unsafe { sid_to_string(tu.User.Sid) }
}

unsafe fn query_logon_sid(token: HANDLE) -> Result<Option<String>, IpcError> {
    let mut needed: u32 = 0;
    unsafe {
        GetTokenInformation(token, 2 /* TokenGroups */, null_mut(), 0, &mut needed);
    }
    if needed == 0 {
        return Ok(None);
    }
    let mut buf = vec![0u8; needed as usize];
    let ok = unsafe {
        GetTokenInformation(
            token,
            2, /* TokenGroups */
            buf.as_mut_ptr() as *mut c_void,
            needed,
            &mut needed,
        )
    };
    if ok == 0 {
        return Ok(None);
    }
    let groups = unsafe { &*(buf.as_ptr() as *const TOKEN_GROUPS) };
    let count = groups.GroupCount as usize;
    let slice = unsafe { std::slice::from_raw_parts(groups.Groups.as_ptr(), count) };
    let logon_flag = SE_GROUP_LOGON_ID;
    for entry in slice {
        if (entry.Attributes & logon_flag) == logon_flag && !entry.Sid.is_null() {
            let s = unsafe { sid_to_string(entry.Sid)? };
            return Ok(Some(s));
        }
    }
    let _ = null::<u8>();
    Ok(None)
}
