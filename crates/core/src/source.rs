//! Where a value came from. A value without a source is not accepted anywhere in the system.

use std::collections::BTreeMap;

use serde::{Deserialize, Serialize};

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum SourceKind {
    /// Read from a drawing or another source file.
    Drawing,
    /// Taken from a norm.
    Norm,
    /// Result of a calculation module.
    Calc,
    /// Decided by the designer.
    Designer,
    /// Assumed by the agent; everything built on it is preliminary.
    Assumption,
    /// Read from the Revit model.
    Model,
    /// From a manufacturer's data sheet.
    Maker,
}

#[derive(Clone, Debug, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Source {
    pub kind: SourceKind,
    /// File, document with clause, calculation or person.
    #[serde(rename = "ref")]
    pub reference: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub note: Option<String>,
}

impl Source {
    pub fn new(kind: SourceKind, reference: impl Into<String>, note: impl Into<String>) -> Self {
        let note: String = note.into();
        Self { kind, reference: reference.into(), note: (!note.is_empty()).then_some(note) }
    }

    pub fn is_assumption(&self) -> bool {
        self.kind == SourceKind::Assumption
    }
}

/// Field name to source key; `*` covers the fields that are not named.
pub type From = BTreeMap<String, String>;

/// Who supposed a value that the drawing does not say.
pub const READER: &str = "reading of the drawing";
