//! Keys live in the Credential Manager of Windows as `Archi/<name>`, encrypted for the signed-in person by the system.
//! Without Windows there is no such store: keys come only from variables of the environment.

/// Everything Archi ever stores, so that removing it leaves nothing.
pub const NAMES: [&str; 3] = ["serve-key", "serve-read-key", "remote-key"];

/// The system takes no longer value.
#[cfg(windows)]
pub const LONGEST: usize = 2560;

#[cfg(windows)]
pub use windows::{delete, get, hide_input, random_key, set};

#[cfg(not(windows))]
mod elsewhere {
    pub fn get(_name: &str) -> Option<String> {
        None
    }

    pub fn set(_name: &str, _value: &str) -> Result<(), String> {
        Err("keys are stored only on Windows: give the key in a variable of the environment".into())
    }

    pub fn delete(_name: &str) -> Result<bool, String> {
        Ok(false)
    }

    pub fn hide_input(_hidden: bool) {}

    pub fn random_key() -> Result<String, String> {
        let mut bytes = [0; 32];
        std::io::Read::read_exact(&mut std::fs::File::open("/dev/urandom").map_err(|e| e.to_string())?, &mut bytes).map_err(|e| e.to_string())?;
        Ok(bytes.iter().map(|b| format!("{b:02x}")).collect())
    }
}

#[cfg(not(windows))]
pub use elsewhere::{delete, get, hide_input, random_key, set};

#[cfg(windows)]
mod windows {
    use std::ffi::c_void;
    use std::io;
    use std::ptr::{null, null_mut};

    const GENERIC: u32 = 1;
    /// Kept for this person on this computer, not carried to others with the profile.
    const LOCAL_MACHINE: u32 = 2;
    const NOT_FOUND: i32 = 1168;
    const STDIN: u32 = -10i32 as u32;
    const ECHO: u32 = 4;
    const SYSTEM_RNG: u32 = 2;

    #[repr(C)]
    struct Credential {
        flags: u32,
        kind: u32,
        target: *const u16,
        comment: *const u16,
        written: [u32; 2],
        size: u32,
        blob: *const u8,
        persist: u32,
        attribute_count: u32,
        attributes: *const c_void,
        alias: *const u16,
        user: *const u16,
    }

    #[link(name = "advapi32")]
    unsafe extern "system" {
        fn CredWriteW(credential: *const Credential, flags: u32) -> i32;
        fn CredReadW(target: *const u16, kind: u32, flags: u32, credential: *mut *mut Credential) -> i32;
        fn CredDeleteW(target: *const u16, kind: u32, flags: u32) -> i32;
        fn CredFree(buffer: *mut c_void);
    }

    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn GetStdHandle(which: u32) -> *mut c_void;
        fn GetConsoleMode(console: *mut c_void, mode: *mut u32) -> i32;
        fn SetConsoleMode(console: *mut c_void, mode: u32) -> i32;
    }

    #[link(name = "bcrypt")]
    unsafe extern "system" {
        fn BCryptGenRandom(algorithm: *mut c_void, buffer: *mut u8, size: u32, flags: u32) -> i32;
    }

    fn target(name: &str) -> Vec<u16> {
        format!("Archi/{name}").encode_utf16().chain([0]).collect()
    }

    pub fn get(name: &str) -> Option<String> {
        let target = target(name);
        let mut found = null_mut();
        // The system fills `found` only when it says yes, and what it gave is freed by it.
        unsafe {
            if CredReadW(target.as_ptr(), GENERIC, 0, &mut found) == 0 {
                return None;
            }
            let value = if (*found).size == 0 { Vec::new() } else { std::slice::from_raw_parts((*found).blob, (*found).size as usize).to_vec() };
            CredFree(found.cast());
            String::from_utf8(value).ok().filter(|v| !v.is_empty())
        }
    }

    pub fn set(name: &str, value: &str) -> Result<(), String> {
        if value.is_empty() || value.len() > super::LONGEST {
            return Err(format!("the value is empty or longer than {} bytes", super::LONGEST));
        }
        let (target, user) = (target(name), "archi".encode_utf16().chain([0]).collect::<Vec<u16>>());
        let credential = Credential {
            flags: 0,
            kind: GENERIC,
            target: target.as_ptr(),
            comment: null(),
            written: [0; 2],
            size: value.len() as u32,
            blob: value.as_ptr(),
            persist: LOCAL_MACHINE,
            attribute_count: 0,
            attributes: null(),
            alias: null(),
            user: user.as_ptr(),
        };
        // Every pointer lives until the call returns.
        match unsafe { CredWriteW(&credential, 0) } {
            0 => Err(format!("the Credential Manager did not take the key: {}", io::Error::last_os_error())),
            _ => Ok(()),
        }
    }

    /// Whether there was anything to remove.
    pub fn delete(name: &str) -> Result<bool, String> {
        let target = target(name);
        if unsafe { CredDeleteW(target.as_ptr(), GENERIC, 0) } != 0 {
            return Ok(true);
        }
        match io::Error::last_os_error() {
            e if e.raw_os_error() == Some(NOT_FOUND) => Ok(false),
            e => Err(format!("the Credential Manager did not delete the key: {e}")),
        }
    }

    /// What is typed is not shown. Does nothing when the input is not a console.
    pub fn hide_input(hidden: bool) {
        unsafe {
            let console = GetStdHandle(STDIN);
            let mut mode = 0;
            if GetConsoleMode(console, &mut mode) != 0 {
                SetConsoleMode(console, if hidden { mode & !ECHO } else { mode | ECHO });
            }
        }
    }

    pub fn random_key() -> Result<String, String> {
        let mut bytes = [0u8; 32];
        match unsafe { BCryptGenRandom(null_mut(), bytes.as_mut_ptr(), bytes.len() as u32, SYSTEM_RNG) } {
            0 => Ok(bytes.iter().map(|b| format!("{b:02x}")).collect()),
            status => Err(format!("Windows gave no random numbers: {status:#x}")),
        }
    }
}
