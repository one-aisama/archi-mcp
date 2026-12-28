//! A drawing as it lies in its file. DXF and DWG come to one form: entities with the group codes of DXF.

use std::collections::{BTreeMap, BTreeSet};
use std::path::Path;

use crate::{Extents, ReadError, dwg, dxf, ifc, pdf, text};

/// Larger numbers are met only in spoilt objects.
pub const LIMIT: f64 = 1e12;

/// DXF writes everything as text; DWG keeps numbers as numbers.
#[derive(Clone, Debug, PartialEq)]
pub enum Value {
    Text(String),
    Number(f64),
}

impl Value {
    fn parsed(&self) -> Option<f64> {
        match self {
            Value::Text(t) => t.trim().parse().ok(),
            Value::Number(v) => Some(*v),
        }
    }

    /// None for what is not a number or cannot stand in a drawing.
    pub fn number(&self) -> Option<f64> {
        self.parsed().filter(|v| v.is_finite() && v.abs() < LIMIT)
    }

    fn whole(&self) -> Option<i64> {
        match self {
            Value::Text(t) => t.trim().parse().ok(),
            Value::Number(v) => Some(*v as i64),
        }
    }
}

impl std::fmt::Display for Value {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Value::Text(t) => f.write_str(t),
            Value::Number(v) => write!(f, "{v}"),
        }
    }
}

impl From<&str> for Value {
    fn from(text: &str) -> Self {
        Value::Text(text.to_owned())
    }
}

impl From<f64> for Value {
    fn from(v: f64) -> Self {
        Value::Number(v)
    }
}

/// One entity: its type and all its group pairs in file order.
#[derive(Clone, Debug, PartialEq)]
pub struct Entity {
    pub kind: String,
    pub pairs: Vec<(i32, Value)>,
    /// VERTEX of a POLYLINE, ATTRIB of an INSERT, the simple objects that a complex one is drawn by.
    pub children: Vec<Entity>,
}

impl Entity {
    pub fn new(kind: &str) -> Self {
        Self { kind: kind.to_owned(), pairs: Vec::new(), children: Vec::new() }
    }

    pub fn with(mut self, code: i32, value: impl Into<Value>) -> Self {
        self.pairs.push((code, value.into()));
        self
    }

    /// A point or a vector of the plan: the code of its X; Y is ten higher.
    pub fn at(self, code: i32, p: &[f64]) -> Self {
        self.with(code, p[0]).with(code + 10, p[1])
    }

    pub fn text(&self, code: i32) -> Option<&str> {
        self.pairs.iter().find(|p| p.0 == code).and_then(|p| match &p.1 {
            Value::Text(t) => Some(t.as_str()),
            Value::Number(_) => None,
        })
    }

    /// The words of an MTEXT, which are kept in pieces when they are many.
    pub fn long_text(&self) -> String {
        let pieces = self.pairs.iter().filter(|p| p.0 == 3).map(|p| p.1.to_string());
        pieces.chain(self.text(1).map(str::to_owned)).collect()
    }

    pub fn has(&self, code: i32) -> bool {
        self.pairs.iter().any(|p| p.0 == code)
    }

    pub fn number(&self, code: i32) -> Result<Option<f64>, ReadError> {
        self.pairs.iter().find(|p| p.0 == code).map(|p| self.sound(&p.1)).transpose()
    }

    /// The number of one pair, for groups that repeat.
    pub fn sound(&self, value: &Value) -> Result<f64, ReadError> {
        value.number().ok_or_else(|| {
            let error = damaged(&format!("wrong number '{value}' in an object {}", self.kind));
            // Letters in place of digits mean that the file itself is spoilt.
            ReadError { single: value.parsed().is_some(), ..error }
        })
    }

    pub fn or(&self, code: i32, default: f64) -> Result<f64, ReadError> {
        Ok(self.number(code)?.unwrap_or(default))
    }

    pub fn point(&self, x: i32) -> Result<[f64; 2], ReadError> {
        match (self.number(x)?, self.number(x + 10)?) {
            (Some(a), Some(b)) => Ok([a, b]),
            _ => Err(damaged(&format!("an object {} has no coordinates", self.kind))),
        }
    }

    pub fn flags(&self, code: i32) -> i64 {
        self.pairs.iter().find(|p| p.0 == code).and_then(|p| p.1.whole()).unwrap_or(0)
    }
}

pub struct Block {
    pub base: [f64; 2],
    pub external: bool,
    pub entities: Vec<Entity>,
}

pub struct Layer {
    pub name: String,
    /// Off: its objects are not shown.
    pub off: bool,
    /// Frozen: neither its objects are shown nor the blocks inserted on it, whatever layers their insides are on.
    pub frozen: bool,
}

/// How a page of a printed file lies in the model.
pub struct Laid {
    /// Units of the model in a millimetre of the page.
    pub scale: f64,
    /// Its left edge; all the pages stand on the zero line.
    pub left: f64,
    /// What is to be said about it.
    pub notes: Vec<String>,
}

/// A sheet as it is printed. Windows into the model are among its objects as VIEWPORT.
pub struct Sheet {
    pub name: String,
    /// Millimetres of paper in a unit of the sheet.
    pub mm: f64,
    /// Edges of the paper in millimetres, when the printing is set up.
    pub paper: Option<Extents>,
    pub entities: Vec<Entity>,
    /// For a page of a printed file: such pages are what its model is made of.
    pub laid: Option<Laid>,
}

/// How a sheet is printed, in the way both formats keep it.
pub struct Printing {
    /// Left, bottom, right and top of the paper as the printer takes it, in millimetres.
    pub margins: [f64; 4],
    pub size: [f64; 2],
    pub origin: [f64; 2],
    /// Quarters of a turn.
    pub turned: i64,
    pub inches: bool,
    /// So many millimetres or inches of paper in so many units of the sheet.
    pub scale: [f64; 2],
    /// The whole sheet is printed, not a part of it.
    pub whole: bool,
}

impl Sheet {
    pub fn new(name: String, printing: &Printing, entities: Vec<Entity>) -> Self {
        let Printing { margins: [left, bottom, right, top], size: [w, h], origin, .. } = *printing;
        let set_up = printing.whole && [w, h].iter().all(|side| (100.0..=5000.0).contains(side)) && printing.scale.iter().all(|s| *s > 0.0);
        if !set_up {
            return Sheet { name, mm: 1.0, paper: None, entities, laid: None };
        }
        let (corner, size) = match printing.turned {
            1 => ([top, left], [h, w]),
            2 => ([right, top], [w, h]),
            3 => ([bottom, right], [h, w]),
            _ => ([left, bottom], [w, h]),
        };
        let min_mm = [0, 1].map(|k| -corner[k] - origin[k]);
        let paper = Extents { min_mm, max_mm: [0, 1].map(|k| min_mm[k] + size[k]) };
        Sheet { name, mm: if printing.inches { 25.4 } else { 1.0 } * printing.scale[0] / printing.scale[1], paper: Some(paper), entities, laid: None }
    }

    /// The place of a page in the model, in units of the model.
    pub fn in_model(&self) -> Option<Extents> {
        let (laid, paper) = (self.laid.as_ref()?, self.paper?);
        Some(Extents { min_mm: [laid.left, 0.0], max_mm: [laid.left + paper.max_mm[0] * laid.scale, paper.max_mm[1] * laid.scale] })
    }
}

#[derive(Default)]
pub struct Document {
    /// $INSUNITS.
    pub unit: i64,
    /// The layer table.
    pub layers: Vec<Layer>,
    /// By lower-case name.
    pub blocks: BTreeMap<String, Block>,
    /// A dynamic block that was stretched or switched is kept as one more block without a name: by its lower-case name,
    /// the name a person knows it by.
    pub known_as: BTreeMap<String, String>,
    /// What stands in the model beside the pages of a printed file.
    pub entities: Vec<Entity>,
    /// In the order of their tabs, without empty ones.
    pub sheets: Vec<Sheet>,
    /// Which ends of a multiline are closed, by the lower-case name of its style.
    pub caps: BTreeMap<String, [bool; 2]>,
    /// Set when the code page of the texts had to be assumed.
    pub assumed_code_page: bool,
    /// Objects of the file that could not be decoded.
    pub lost: usize,
    /// Millimetres of the building in a unit of the file, measured where the file does not declare a unit.
    pub scale: Option<f64>,
    /// A PDF or an IFC: its sheets, if there are any, are not other drawings than the model.
    pub printed: bool,
    /// The bytes of a PDF, to show a page as it is printed.
    pub pdf: Option<Vec<u8>>,
    /// Every page of the PDF is a picture without lines.
    pub scan: bool,
    /// What an IFC file says itself; its entities are only the plan of it.
    pub ifc: Option<Box<ifc::Building>>,
    /// What the reader of the file has to say about it.
    pub notes: Vec<String>,
}

/// The application under whose name a block without a name keeps the handle of its original.
pub const ORIGINAL: &str = "AcDbBlockRepBTag";

impl Document {
    /// Name and millimetres per unit, when the file declares them.
    pub fn units(&self) -> Option<(&'static str, f64)> {
        Some(match self.unit {
            1 => ("inches", 25.4),
            2 => ("feet", 304.8),
            4 => ("millimetres", 1.0),
            5 => ("centimetres", 10.0),
            6 => ("metres", 1000.0),
            10 => ("yards", 914.4),
            14 => ("decimetres", 100.0),
            _ => return self.scale.map(|mm| ("by the dimensions on the sheet, in sheet units", mm)),
        })
    }

    pub fn sheet(&self, name: &str) -> Result<&Sheet, ReadError> {
        self.sheets.iter().find(|s| s.name.to_lowercase() == name.trim().to_lowercase()).ok_or_else(|| {
            let names: Vec<_> = self.sheets.iter().take(20).map(|s| format!("'{}'", s.name)).collect();
            let known = if names.is_empty() { "the file has no sheets, everything is drawn in the model".to_owned() } else { format!("there are {}", names.join(", ")) };
            ReadError::new(format!("The file has no sheet '{name}': {known}."))
        })
    }

    /// All layers: of the table and those that only objects name, whatever part of the drawing they are in.
    pub fn layer_names(&self) -> Vec<String> {
        let mut out: BTreeMap<String, String> = BTreeMap::new();
        let mut add = |name: String| {
            out.entry(name.to_lowercase()).or_insert(name);
        };
        self.layers.iter().for_each(|l| add(l.name.clone()));
        let blocks = self.blocks.values().flat_map(|b| &b.entities).filter(|e| e.text(8).is_some_and(|l| l.trim() != "0"));
        for e in self.entities.iter().chain(self.sheets.iter().flat_map(|s| &s.entities)).chain(blocks) {
            add(layer_of(e));
        }
        out.into_values().collect()
    }

    /// Lower-case names of the layers that a person does not see.
    pub fn hidden(&self) -> BTreeSet<String> {
        self.layers.iter().filter(|l| l.off || l.frozen).map(|l| l.name.to_lowercase()).collect()
    }

    pub fn frozen(&self) -> BTreeSet<String> {
        self.layers.iter().filter(|l| l.frozen).map(|l| l.name.to_lowercase()).collect()
    }

    /// About how many bytes of memory it takes.
    pub fn weight(&self) -> usize {
        // Every piece of memory has a header of its own.
        const HEADER: usize = 16;
        fn of(entities: &[Entity]) -> usize {
            let text = |v: &Value| if let Value::Text(t) = v { t.capacity() + HEADER } else { 0 };
            let one = |e: &Entity| {
                let pairs = e.pairs.capacity() * size_of::<(i32, Value)>() + e.pairs.iter().map(|p| text(&p.1)).sum::<usize>();
                size_of::<Entity>() + e.kind.capacity() + 2 * HEADER + pairs + of(&e.children)
            };
            entities.iter().map(one).sum()
        }
        let drawn = of(&self.entities) + self.sheets.iter().map(|s| of(&s.entities)).sum::<usize>() + self.blocks.values().map(|b| of(&b.entities)).sum::<usize>();
        drawn + self.pdf.as_ref().map_or(0, Vec::len) + self.ifc.as_ref().map_or(0, |b| b.weight())
    }

    /// What was not read at all, in words; about pages only those that `seen` picks, each remark once: `pages 1, 3–5: …`.
    pub fn remarks(&self, seen: impl Fn(&Sheet) -> bool) -> Vec<String> {
        let mut about: Vec<(&str, Vec<usize>)> = Vec::new();
        for (i, page) in self.sheets.iter().enumerate().filter(|(_, s)| seen(s)) {
            for note in page.laid.iter().flat_map(|l| &l.notes) {
                match about.iter_mut().find(|(known, _)| known == note) {
                    Some((_, pages)) => pages.push(i + 1),
                    None => about.push((note, vec![i + 1])),
                }
            }
        }
        let mut out: Vec<String> = about.into_iter().map(|(note, pages)| format!("{}: {note}", numbered(&pages))).collect();
        out.extend(self.notes.iter().cloned());
        if self.assumed_code_page {
            out.push("the file does not say its code page: Windows-1251 is taken".to_owned());
        }
        if self.lost > 0 {
            out.push(format!("objects of the file that could not be decoded: {}", self.lost));
        }
        out
    }
}

/// `page 3`, `pages 1, 3–5`.
fn numbered(pages: &[usize]) -> String {
    let runs = pages.chunk_by(|a, b| a + 1 == *b).map(|run| match (run[0], run[run.len() - 1]) {
        (one, last) if one == last => one.to_string(),
        (first, last) => format!("{first}{}{last}", if run.len() > 2 { "–" } else { ", " }),
    });
    format!("{} {}", if pages.len() > 1 { "pages" } else { "page" }, runs.collect::<Vec<_>>().join(", "))
}

/// The layer an object names.
pub fn layer_of(e: &Entity) -> String {
    e.text(8).map(text::plain).filter(|l| !l.is_empty()).unwrap_or_else(|| "0".to_owned())
}

pub fn damaged(what: &str) -> ReadError {
    ReadError::new(format!("The drawing is damaged: {what}."))
}

pub fn not_opened(path: &Path, error: &std::io::Error) -> ReadError {
    ReadError::new(format!("The file {} could not be opened: {error}", path.display()))
}

pub fn load(path: &Path) -> Result<Document, ReadError> {
    let bytes = std::fs::read(path).map_err(|e| not_opened(path, &e))?;
    if bytes.starts_with(b"AC1") {
        return dwg::read(&bytes);
    }
    if ifc::is_step(&bytes) {
        return ifc::read(&bytes);
    }
    if pdf::is_pdf(&bytes) {
        return pdf::read(&bytes);
    }
    if path.extension().is_some_and(|e| e.eq_ignore_ascii_case("dwg")) {
        return Err(ReadError::new("There is no DWG drawing inside the file: it is spoilt or has the extension of another format."));
    }
    dxf::read(&bytes)
}
