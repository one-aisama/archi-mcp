//! Tables and stamps drawn by lines and texts: schedules of openings and finishes, lists of rooms, specifications.

mod grid;
mod read;
pub(crate) mod rows;
pub(crate) mod stamp;

use serde::Serialize;

use crate::Extents;
use crate::scene::{Note, Scene};

pub use rows::{Listed, Named, openings, rooms};

/// What a table is about.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum Kind {
    /// The room schedule.
    Rooms,
    /// Windows and doors.
    Openings,
    Finishes,
    Floors,
    Lintels,
    Specification,
    /// The list of drawings.
    Sheets,
    /// The list of reference documents.
    References,
    /// Samples with their meaning.
    Legend,
    Other,
}

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Table {
    #[serde(skip_serializing_if = "String::is_empty")]
    pub title: String,
    pub kind: Kind,
    /// Missing when it stands in the model.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub sheet: Option<String>,
    pub area_mm: Extents,
    /// Names of the columns; a name over several columns stands before their own names.
    pub columns: Vec<String>,
    /// By the columns. `↑` is the same cell as in the row above.
    pub rows: Vec<Vec<String>>,
}

/// The graphs of a stamp by their meaning.
#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Stamp {
    /// Missing when it stands in the model.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub sheet: Option<String>,
    pub area_mm: Extents,
    /// Graph 1: the code of the document.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub code: Option<String>,
    /// Graph 2: the enterprise or the complex.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub object: Option<String>,
    /// Graph 3.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub building: Option<String>,
    /// Graph 4: what is drawn on the sheet.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub images: Option<String>,
    /// Graph 6: the stage of the design.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub stage: Option<String>,
    /// Graph 7: the number of the sheet.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub number: Option<String>,
    /// Graph 8: how many sheets there are.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub count: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub scale: Option<String>,
    /// Graph 9.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub organisation: Option<String>,
    /// Graphs 10–13.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub people: Vec<Person>,
}

impl Default for Stamp {
    fn default() -> Self {
        let area_mm = Extents { min_mm: [0.0; 2], max_mm: [0.0; 2] };
        Stamp { sheet: None, area_mm, code: None, object: None, building: None, images: None, stage: None, number: None, count: None, scale: None, organisation: None, people: Vec::new() }
    }
}

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Person {
    pub role: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub name: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub date: Option<String>,
}

#[derive(Clone, Default)]
pub struct Tables {
    pub tables: Vec<Table>,
    pub stamps: Vec<Stamp>,
}

impl Table {
    /// Cells of a drawing may look like a table; one with names of columns is a table indeed.
    fn is_sure(&self) -> bool {
        self.kind != Kind::Other || self.columns.iter().any(|c| !c.is_empty())
    }
}

impl Tables {
    /// Whether a note stands in a table or in a stamp.
    pub fn hold(&self, note: &Note) -> bool {
        let at = note.frame.middle;
        self.tables.iter().any(|t| t.is_sure() && t.area_mm.has(at)) || self.stamps.iter().any(|s| s.area_mm.has(at))
    }

    /// Whether a line belongs to a stamp or to a table that is surely one.
    pub fn drawn_by(&self, a: [f64; 2], b: [f64; 2]) -> bool {
        let sure = self.tables.iter().filter(|t| t.kind != Kind::Other).map(|t| &t.area_mm);
        let loose = |area: &Extents| Extents { min_mm: area.min_mm.map(|v| v - 1.0), max_mm: area.max_mm.map(|v| v + 1.0) };
        sure.chain(self.stamps.iter().map(|s| &s.area_mm)).map(loose).any(|area| area.has(a) && area.has(b))
    }
}

pub fn find(scene: &Scene) -> Tables {
    let Some(grid) = grid::Grid::new(scene) else { return Tables::default() };
    let notes: Vec<&Note> = grid::notes(scene).collect();
    let stamps = stamp::stamps(&grid, &notes);
    let mut tables = Vec::new();
    for piece in grid.pieces(scene).into_iter().filter(|p| p.cells.len() < grid::MOST) {
        // A specification stands right on the stamp and shares its line.
        let free = piece.cells.iter().copied().filter(|c| !stamps.iter().any(|s| s.area_mm.has(c.middle()))).collect::<Vec<_>>();
        for cells in grid::apart(free, piece.text_mm * 0.3) {
            let Some(area) = grid::Cell::join(cells.iter().copied()) else { continue };
            let (inside, above): (Vec<&Note>, Vec<&Note>) = notes.iter().copied().partition(|n| area.has(n.frame.middle));
            tables.extend(read::table(&grid::Piece { cells, text_mm: piece.text_mm }, &inside, &above, scene));
        }
    }
    // As they are read: from the top, from the left.
    tables.sort_by(|a, b| b.area_mm.max_mm[1].total_cmp(&a.area_mm.max_mm[1]).then(a.area_mm.min_mm[0].total_cmp(&b.area_mm.min_mm[0])));
    Tables { tables, stamps }
}
