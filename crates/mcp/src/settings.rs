//! `settings.json` beside the program, so that agents start `archi.exe` with no variables of their own. A variable of the
//! environment wins over the file; keys are never in the file, they are in the store of Windows.

use std::path::{Path, PathBuf};

use serde::Deserialize;

#[derive(Debug, Default, Deserialize, PartialEq)]
#[serde(deny_unknown_fields)]
pub struct Settings {
    #[serde(default)]
    pub serve: Serve,
}

#[derive(Debug, Default, Deserialize, PartialEq)]
#[serde(deny_unknown_fields)]
pub struct Serve {
    pub address: Option<String>,
    /// Names this computer is asked by through an encrypting front, for example `pc.tailnet.ts.net`.
    #[serde(default)]
    pub hosts: Vec<String>,
}

/// `ARCHI_SETTINGS`, or the file beside the program.
pub fn path() -> Option<PathBuf> {
    std::env::var_os("ARCHI_SETTINGS").map(PathBuf::from).or_else(|| Some(std::env::current_exe().ok()?.parent()?.join("settings.json")))
}

/// No file means nothing is set. A broken one is an error: it must not be taken for none.
pub fn load(at: &Path) -> Result<Settings, String> {
    let text = match std::fs::read_to_string(at) {
        Ok(text) => text,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(Settings::default()),
        Err(e) => return Err(format!("{}: {e}", at.display())),
    };
    // PowerShell of Windows writes a mark of byte order before UTF-8.
    serde_json::from_str(text.trim_start_matches('\u{feff}')).map_err(|e| format!("the settings {} are not understood: {e}", at.display()))
}

/// A variable of the environment that says something.
pub fn env(name: &str) -> Option<String> {
    std::env::var(name).ok().filter(|v| !v.trim().is_empty())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reads_the_file_and_refuses_a_broken_one() {
        let at = std::env::temp_dir().join(format!("archi-settings-{}.json", std::process::id()));
        std::fs::write(&at, "\u{feff}{\"serve\": {\"address\": \"127.0.0.1:8341\", \"hosts\": [\"pc\"]}}").unwrap();
        let read = load(&at).unwrap();
        assert_eq!(read.serve.address.as_deref(), Some("127.0.0.1:8341"));
        assert_eq!(read.serve.hosts, ["pc"]);
        std::fs::write(&at, "{\"token\": \"x\"}").unwrap();
        assert!(load(&at).unwrap_err().contains("token"));
        std::fs::remove_file(&at).unwrap();
        assert_eq!(load(&at).unwrap(), Settings::default());
    }
}
