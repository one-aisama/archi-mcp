//! Arguments of a tool, taken one by one with a refusal that names the field.

use serde::de::DeserializeOwned;
use serde_json::{Map, Value};

use crate::reply::Refusal;

pub struct Args(Map<String, Value>);

impl Args {
    pub fn new(arguments: Map<String, Value>) -> Self {
        Self(arguments)
    }

    /// An explicit null is the same as no value.
    pub fn take(&mut self, name: &str) -> Option<Value> {
        self.0.remove(name).filter(|v| !v.is_null())
    }

    fn typed<T>(&mut self, name: &str, what: &str, read: impl FnOnce(&Value) -> Option<T>) -> Result<Option<T>, Refusal> {
        self.take(name).map(|v| read(&v).ok_or_else(|| Refusal::at(format!("Field '{name}': {what} is needed"), name))).transpose()
    }

    pub fn text(&mut self, name: &str) -> Result<Option<String>, Refusal> {
        self.typed(name, "a text that is not empty", |v| v.as_str().map(str::trim).filter(|s| !s.is_empty()).map(str::to_owned))
    }

    pub fn required_text(&mut self, name: &str) -> Result<String, Refusal> {
        self.text(name)?.ok_or_else(|| Refusal::at(format!("Field '{name}' is not given"), name))
    }

    pub fn whole(&mut self, name: &str, min: u64, max: u64) -> Result<Option<u64>, Refusal> {
        self.typed(name, &format!("a whole number from {min} to {max}"), |v| v.as_u64().filter(|n| (min..=max).contains(n)))
    }

    /// How many first elements of the list to skip.
    pub fn offset(&mut self) -> Result<usize, Refusal> {
        Ok(self.whole("offset", 0, u64::from(u32::MAX))?.unwrap_or(0) as usize)
    }

    pub fn flag(&mut self, name: &str) -> Result<bool, Refusal> {
        Ok(self.typed(name, "true or false", Value::as_bool)?.unwrap_or(false))
    }

    pub fn texts(&mut self, name: &str) -> Result<Option<Vec<String>>, Refusal> {
        self.typed(name, "a list of texts", |v| v.as_array()?.iter().map(|x| x.as_str().map(str::to_owned)).collect())
    }

    /// A value of a known form; the reader itself says what is wrong inside.
    pub fn read<T: DeserializeOwned>(&mut self, name: &str) -> Result<Option<T>, Refusal> {
        self.take(name).map(|v| serde_json::from_value(v).map_err(|e| Refusal::at(format!("Field '{name}' is not understood: {e}"), name))).transpose()
    }

    /// A full path on this computer: a path to another one would go through the network.
    pub fn path(&mut self, name: &str) -> Result<Option<String>, Refusal> {
        self.text(name)?.map(|p| local(p, name)).transpose()
    }

    pub fn required_path(&mut self, name: &str) -> Result<String, Refusal> {
        local(self.required_text(name)?, name)
    }

    /// The Revit the agent named, if it did.
    pub fn revit(&mut self) -> Result<Option<u32>, Refusal> {
        Ok(self.whole("revit", 1, u64::from(u32::MAX))?.map(|n| n as u32))
    }
}

pub fn local(path: String, name: &str) -> Result<String, Refusal> {
    match path.as_bytes() {
        [drive, b':', b'\\' | b'/', ..] if drive.is_ascii_alphabetic() => Ok(path),
        // Without Revit the program also runs where paths have no drives.
        [b'/', next, ..] if cfg!(unix) && *next != b'/' => Ok(path),
        _ => Err(Refusal::at(format!("Field '{name}': a full path on this computer is needed, for example C:\\project\\plan.dxf"), name)),
    }
}
