use serde_json::Value;

use crate::Instance;

#[derive(Clone, Debug, PartialEq)]
pub enum Error {
    NotRunning,
    NoSuchRevit { pid: u32, running: Vec<Instance> },
    Several(Vec<Instance>),
    /// Revit did not take the request; nothing was changed. `dialog` is the title of an open window.
    Busy { dialog: Option<String>, message: String },
    /// Revit took the request and is still working on it.
    StillRunning { pid: u32, job: String },
    /// The add-in said no. `place` points into the request, `others` are the other refusals of the same request.
    Refused { code: String, message: String, place: Option<String>, details: Option<Box<Value>>, others: Option<Box<Value>> },
    /// Revit is there and does not answer even whether it is there: it has hung, or crashed and still shows its last window.
    Silent { pid: u32 },
    /// Revit went away before it had answered.
    Gone { pid: u32 },
    /// The request was never delivered.
    Unreachable(String),
    /// The request was delivered but no answer came: it may or may not have been done.
    Lost(String),
    /// The other side sent something that is not an answer of the add-in.
    Garbage(String),
}

impl std::fmt::Display for Error {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::NotRunning => f.write_str("No Revit with the Archi add-in is running"),
            Self::NoSuchRevit { pid, .. } => write!(f, "Revit with process number {pid} was not found"),
            Self::Several(list) => write!(f, "Several Revits are running ({}), name the one that is meant", list.len()),
            Self::Busy { message, .. } => f.write_str(message),
            Self::StillRunning { .. } => f.write_str("Revit is still doing this job"),
            Self::Refused { message, .. } => f.write_str(message),
            Self::Silent { pid } => write!(f, "Revit {pid} does not answer even a check of the connection: it hangs or has crashed"),
            Self::Gone { pid } => write!(f, "Revit {pid} closed or crashed before it finished the job"),
            Self::Unreachable(why) => write!(f, "Revit could not be reached: {why}"),
            Self::Lost(why) => write!(f, "No answer came from Revit ({why}). It is not known whether the job was done"),
            Self::Garbage(why) => write!(f, "The answer of Revit is not understood: {why}"),
        }
    }
}

impl std::error::Error for Error {}
