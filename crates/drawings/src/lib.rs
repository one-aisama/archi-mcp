//! Reads DWG, DXF and PDF floor plans and IFC models into the shared data form. What cannot be understood is listed, never guessed.

mod art;
mod assemble;
mod axes;
mod cached;
mod chains;
mod clip;
mod columns;
mod cyrillic;
mod dimensions;
mod dwg;
mod dxf;
mod file;
mod hatch;
mod heights;
mod ifc;
mod kept;
mod label;
mod labels;
mod legend;
mod marks;
mod mline;
mod objects;
mod outline;
mod parts;
mod pdf;
mod picture;
mod railings;
mod rooms;
mod scene;
mod strokes;
mod tables;
mod text;
mod walls;

pub use dimensions::feet_mm;

use std::collections::BTreeMap;
use std::path::{Path, PathBuf};
use std::sync::Arc;

use archi_core::model::Model;
use scene::Look;
use serde::{Deserialize, Serialize};

pub use axes::Axis;
pub use chains::{Chain, Proved, Step};
pub use columns::Column;
pub use dimensions::{Differs, Dimensions};
pub use heights::{Height, Section, Slab};
pub use objects::{ArcSide, Dimension, Object, Shape};
pub use picture::{LayerColour, Picture, PictureRequest, picture};
pub use rooms::Room;
pub use tables::{Kind as TableKind, Person, Stamp, Table};

pub const DEFAULT_MIN_THICKNESS_MM: f64 = 50.0;
pub const DEFAULT_MAX_THICKNESS_MM: f64 = 800.0;

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Overview {
    pub units: Units,
    pub layers: Vec<LayerInfo>,
    /// Missing when the drawing has no geometry at all.
    pub extents: Option<Extents>,
    /// Only those that a person sees: not on hidden layers.
    pub texts: Vec<TextItem>,
    /// What was not read.
    pub notes: Vec<String>,
    /// The file is a scanned picture: it can only be looked at.
    #[serde(skip_serializing_if = "std::ops::Not::not")]
    pub scan: bool,
    /// The drawings that lie apart from one another in the model, in the order of reading. One is not listed.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub parts: Vec<Part>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub sheets: Vec<SheetInfo>,
    /// Axes of the building, each once for every plan where they are drawn.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub axes: Vec<Axis>,
    /// Distances between neighbouring axes.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub steps: Vec<Step>,
    pub dimensions: Dimensions,
    /// Chains of dimensions whose sum is not the size over them.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub broken_chains: Vec<Chain>,
    /// The unit that the dimensions prove, when the file says another one or none.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub proved_unit: Option<Proved>,
    /// Tables in short; `tables` gives their rows.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub tables: Vec<TableInfo>,
}

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct TableInfo {
    pub title: String,
    pub kind: TableKind,
    pub area_mm: Extents,
    pub rows: usize,
}

/// Where to look in the file; by default at the whole model.
#[derive(Clone, Debug, Default, PartialEq, Deserialize)]
#[serde(default, deny_unknown_fields)]
pub struct Scope {
    /// Only what touches this part of the model.
    pub area_mm: Option<Extents>,
    /// A sheet as it is printed, in millimetres of paper, instead of the model.
    pub sheet: Option<String>,
    /// Overrides the units of the file.
    pub mm_per_unit: Option<f64>,
}

/// A group of objects that stands apart from the others: a plan, a facade, a sheet with its frame.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct Part {
    pub area_mm: Extents,
    /// The page of a printed file that it is.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub sheet: Option<String>,
    /// 100 means that this page is printed at 1:100.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub scale: Option<f64>,
    /// The largest texts in it.
    pub titles: Vec<String>,
    pub lines: usize,
    pub texts: usize,
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct SheetInfo {
    pub name: String,
    /// Edges of the paper, when the printing is set up.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub paper_mm: Option<Extents>,
    /// Windows into the model; a sheet without them holds the whole drawing itself.
    pub windows: Vec<WindowInfo>,
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct WindowInfo {
    /// 100 means 1:100.
    pub scale: f64,
    /// The part of the model that is seen.
    pub area_mm: Extents,
}

/// When the file declares no units, one drawing unit is taken as one millimetre for the overview only.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct Units {
    pub name: String,
    pub mm_per_unit: f64,
    pub declared: bool,
}

#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
pub struct LayerInfo {
    pub name: String,
    /// Straight segments, polyline sides included, blocks expanded.
    #[serde(default, skip_serializing_if = "is_zero")]
    pub lines: usize,
    #[serde(default, skip_serializing_if = "is_zero")]
    pub texts: usize,
    #[serde(default, skip_serializing_if = "is_zero")]
    pub blocks: usize,
    /// Hatched and filled areas.
    #[serde(default, skip_serializing_if = "is_zero")]
    pub hatches: usize,
    /// How many of them have each pattern.
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    pub patterns: BTreeMap<String, usize>,
    /// Off or frozen: a person who opens the drawing does not see it.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub hidden: bool,
}

#[derive(Clone, Copy, Debug, PartialEq, Serialize, Deserialize)]
pub struct Extents {
    pub min_mm: [f64; 2],
    pub max_mm: [f64; 2],
}

impl Extents {
    fn rounded(self) -> Self {
        Extents { min_mm: self.min_mm.map(round), max_mm: self.max_mm.map(round) }
    }
}

/// Places whose left edges differ by less stand one over another.
const ALIGNED_MM: f64 = 50.0;

/// The order in which things of a plan are numbered: from the left, those that stand one over another from the bottom.
fn from_the_left(points: &[[f64; 2]]) -> Vec<usize> {
    let mut order: Vec<usize> = (0..points.len()).collect();
    order.sort_by(|&a, &b| points[a][0].total_cmp(&points[b][0]));
    let mut column = vec![0; points.len()];
    for pair in order.windows(2) {
        column[pair[1]] = column[pair[0]] + usize::from(points[pair[1]][0] - points[pair[0]][0] > ALIGNED_MM);
    }
    order.sort_by(|&a, &b| column[a].cmp(&column[b]).then(points[a][1].total_cmp(&points[b][1])));
    order
}

/// To a hundredth, for what is told.
fn round(v: f64) -> f64 {
    let r = (v * 100.0).round() / 100.0;
    if r == 0.0 { 0.0 } else { r }
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct TextItem {
    pub at_mm: [f64; 2],
    pub layer: String,
    pub text: String,
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(default, deny_unknown_fields)]
pub struct Request {
    pub wall_layers: Vec<String>,
    /// Bodies hatched like this are walls too, though much else stands on their layer.
    pub wall_hatches: Vec<HatchKind>,
    pub opening_layers: Vec<String>,
    /// Overrides the units of the file.
    pub mm_per_unit: Option<f64>,
    pub min_thickness_mm: f64,
    pub max_thickness_mm: f64,
    /// Only what touches this part of the model.
    pub area_mm: Option<Extents>,
    /// The level of the plan, when its own words do not say it.
    pub elevation_mm: Option<f64>,
    /// The number of its storey, for the section.
    pub storey: Option<i32>,
    /// Where the heights of the building are drawn.
    pub section: Option<SectionPlace>,
}

/// Hatches of one pattern on one layer.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct HatchKind {
    pub layer: String,
    pub pattern: String,
}

/// A section or a facade with level marks.
#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
#[serde(default, deny_unknown_fields)]
pub struct SectionPlace {
    /// Another file; the file of the plan by default.
    pub path: Option<PathBuf>,
    /// The part of its model with the section.
    pub area_mm: Option<Extents>,
}

fn is_zero(count: &usize) -> bool {
    *count == 0
}

impl Default for Request {
    fn default() -> Self {
        Self {
            wall_layers: Vec::new(),
            wall_hatches: Vec::new(),
            opening_layers: Vec::new(),
            mm_per_unit: None,
            min_thickness_mm: DEFAULT_MIN_THICKNESS_MM,
            max_thickness_mm: DEFAULT_MAX_THICKNESS_MM,
            area_mm: None,
            elevation_mm: None,
            storey: None,
            section: None,
        }
    }
}

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Reading {
    pub model: Model,
    pub unclear: Vec<Unclear>,
    pub axes: Vec<Axis>,
    pub texts: Vec<TextItem>,
    /// Rooms of a drawn plan; an IFC file gives its rooms as objects.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub rooms: Vec<Room>,
    /// Which way the doors with a drawn swing open.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub doors: Vec<Door>,
    /// Columns that are drawn on the plan; the shared data form has no place for them.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub columns: Vec<Column>,
}

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Door {
    pub wall: String,
    pub opening: String,
    /// Where the leaf hangs.
    pub hinge_mm: [f64; 2],
    /// The side of the wall the leaf swings to, looking from its start to its end.
    pub opens_to: archi_core::model::Side,
}

/// Everything that a floor plan says: what the shared data form holds and what it has no place for.
#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Plan {
    #[serde(flatten)]
    pub reading: Reading,
    /// Openings with something written about them.
    pub openings: Vec<Marked>,
}

/// Tables and stamps of the model and of the sheets.
#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Papers {
    pub tables: Vec<Table>,
    pub stamps: Vec<Stamp>,
    /// What was not read.
    pub notes: Vec<String>,
}

/// What is written about an opening: at it, or in a schedule under its mark.
#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Marked {
    /// Its name in the model.
    pub opening: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub mark: Option<String>,
    /// As it is written, which may differ from what is drawn.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub width_mm: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub height_mm: Option<f64>,
    /// Of the lower edge above the floor.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub bottom_mm: Option<f64>,
    /// The size is from a schedule.
    #[serde(skip_serializing_if = "std::ops::Not::not")]
    pub schedule: bool,
    /// The other words: at the opening, and the name in the schedule.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub written: Vec<String>,
}

/// What was not understood, told once for all the places where it is so.
#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Unclear {
    pub what: String,
    /// Empty when it is about several layers or about the whole file.
    #[serde(skip_serializing_if = "String::is_empty")]
    pub layer: String,
    /// Empty when it is about the whole file.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub at_mm: Vec<[f64; 2]>,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
pub struct ReadError {
    pub message: String,
    /// Only one object is bad; the rest of the drawing can be read.
    #[serde(skip)]
    single: bool,
}

impl ReadError {
    fn new(message: impl Into<String>) -> Self {
        Self { message: message.into(), single: false }
    }
}

impl std::fmt::Display for ReadError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(&self.message)
    }
}

impl std::error::Error for ReadError {}

/// The drawing, its units and the sheet that is asked for.
fn opened<'a>(document: &'a file::Document, scope: &Scope) -> Result<(Units, Option<&'a file::Sheet>), ReadError> {
    let units = match (scope.mm_per_unit, document.units()) {
        (Some(mm), _) => Units { name: "given for the reading".to_owned(), mm_per_unit: mm, declared: true },
        (None, Some((name, mm))) => Units { name: name.to_owned(), mm_per_unit: mm, declared: true },
        (None, None) => Units { name: "not given".to_owned(), mm_per_unit: 1.0, declared: false },
    };
    Ok((units, scope.sheet.as_deref().map(|name| document.sheet(name)).transpose()?))
}

pub fn overview(path: impl AsRef<Path>, scope: &Scope) -> Result<Overview, ReadError> {
    check_scope(scope)?;
    let document = kept::open(path.as_ref())?;
    let (units, sheet) = opened(&document, scope)?;
    let mm = units.mm_per_unit;
    let (scene, _) = scene::build(&document, &Look { mm, sheet, area: scope.area_mm, strokes: true, ..Look::default() })?;
    let whole = sheet.is_none() && scope.area_mm.is_none();
    // A sheet shows the model in many scales at once.
    let unit = if sheet.is_none() { chains::unit(&scene.dimensions, mm) } else { None };
    let proved_unit = unit.filter(|p| !units.declared || p.against(mm).is_some());
    let mut notes = scene.remarks.clone();
    let differs = proved_unit.and_then(|p| p.against(mm));
    let (dimensions, details) = match differs {
        // By the right unit only the wrong numbers differ.
        Some(proved) => dimensions::check(&rescaled(&scene.dimensions, proved.mm_per_unit / mm), proved.mm_per_unit),
        None => dimensions::check(&scene.dimensions, scene.unit),
    };
    notes.extend(differs.map(|p| p.told(mm)));
    notes.extend(details);
    let axes = document.ifc.as_ref().map_or_else(|| axes::find(&scene), |b| b.axes.clone());
    Ok(Overview {
        units,
        layers: layers(&document, &scene),
        extents: scene.extents().map(Extents::rounded),
        texts: scene.texts(),
        parts: if whole { parts::find(&document, &scene) } else { Vec::new() },
        sheets: if whole { document.sheets.iter().map(|s| sheet_info(s, mm)).collect() } else { Vec::new() },
        steps: chains::steps(&axes, &scene.dimensions, &scene.dimension_lines),
        axes,
        notes,
        scan: document.scan,
        dimensions,
        broken_chains: chains::find(&scene.dimensions, &scene.dimension_lines).into_iter().filter(Chain::is_broken).collect(),
        proved_unit,
        tables: tables::find(&scene).tables.into_iter().map(|t| TableInfo { title: t.title, kind: t.kind, area_mm: t.area_mm, rows: t.rows.len() }).collect(),
    })
}

/// The same dimensions with their lengths counted by another unit. Places stay as they are told everywhere else.
fn rescaled(all: &[(String, Dimension)], times: f64) -> Vec<(String, Dimension)> {
    all.iter().map(|(layer, d)| (layer.clone(), Dimension { measured_mm: round(d.measured_mm * times), ..d.clone() })).collect()
}

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Heights {
    pub sections: Vec<Section>,
    /// What was not read.
    pub notes: Vec<String>,
}

/// Levels and slabs of every section and facade in the model, or only where the scope says.
pub fn heights(path: impl AsRef<Path>, scope: &Scope) -> Result<Heights, ReadError> {
    check_scope(scope)?;
    let document = kept::open(path.as_ref())?;
    let (units, sheet) = opened(&document, scope)?;
    let (scene, _) = scene::build(&document, &Look { mm: units.mm_per_unit, sheet, area: scope.area_mm, alone: true, ..Look::default() })?;
    Ok(Heights { sections: sections(&scene), notes: scene.remarks })
}

fn sections(scene: &scene::Scene) -> Vec<Section> {
    let tables = tables::find(scene);
    let axes = axes::find(scene);
    let mut out = heights::find(scene, &|note| tables.hold(note));
    for section in &mut out {
        section.axes = heights::axes_under(section, &axes, scene);
    }
    out
}

/// A text that was searched for.
#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Found {
    #[serde(flatten)]
    pub item: TextItem,
    /// The sheet it stands on when it is not in the model.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub sheet: Option<String>,
}

/// Texts and numbers of dimensions that hold all these words or parts of words: in the model and on every sheet, or
/// only where the scope says.
pub fn find(path: impl AsRef<Path>, words: &str, scope: &Scope) -> Result<Vec<Found>, ReadError> {
    check_scope(scope)?;
    let folded = |text: &str| cyrillic::lower(text);
    let words: Vec<String> = folded(words).split_whitespace().map(str::to_owned).collect();
    if words.is_empty() {
        return Err(ReadError::new("There is nothing to look for: the text is empty."));
    }
    let document = kept::open(path.as_ref())?;
    let (units, sheet) = opened(&document, scope)?;
    let mut places = vec![sheet];
    if sheet.is_none() && scope.area_mm.is_none() && !document.printed {
        places.extend(document.sheets.iter().map(Some));
    }
    let mut out = Vec::new();
    for sheet in places {
        let (scene, _) = scene::build(&document, &Look { mm: units.mm_per_unit, sheet, area: scope.area_mm, alone: true, ..Look::default() })?;
        let sizes = scene.dimensions.iter().map(|(layer, d)| TextItem { at_mm: d.at_mm, layer: layer.clone(), text: d.written.clone() });
        let fits = |t: &TextItem| {
            let text = folded(&t.text);
            words.iter().all(|w| text.contains(w))
        };
        out.extend(scene.texts().into_iter().chain(sizes).filter(fits).map(|item| Found { item, sheet: sheet.map(|s| s.name.clone()) }));
    }
    Ok(out)
}

/// Tables and stamps: in the model and on every sheet, or only where the scope says.
pub fn tables(path: impl AsRef<Path>, scope: &Scope) -> Result<Papers, ReadError> {
    check_scope(scope)?;
    let document = kept::open(path.as_ref())?;
    let (units, sheet) = opened(&document, scope)?;
    let mut out = Papers { tables: Vec::new(), stamps: Vec::new(), notes: document.remarks(|s| sheet.is_none_or(|only| std::ptr::eq(only, s))) };
    let found = match (sheet, scope.area_mm) {
        (Some(sheet), _) => on_sheets(&document, units.mm_per_unit, Some(sheet))?,
        (None, Some(_)) => tables::find(&scene::build(&document, &Look { mm: units.mm_per_unit, area: scope.area_mm, ..Look::default() })?.0),
        (None, None) => all_tables(&document, units.mm_per_unit, None)?.as_ref().clone(),
    };
    (out.tables, out.stamps) = (found.tables, found.stamps);
    Ok(out)
}

/// The tables of the whole file: those of the model, unless they are known already, and then those of the sheets.
fn all_tables(document: &kept::Opened, mm: f64, of_model: Option<&tables::Tables>) -> Result<Arc<tables::Tables>, ReadError> {
    document.tables(mm, || {
        let mut out = match of_model {
            Some(known) => known.clone(),
            None => tables::find(&scene::build(document, &Look { mm, ..Look::default() })?.0),
        };
        let sheets = on_sheets(document, mm, None)?;
        out.tables.extend(sheets.tables);
        out.stamps.extend(sheets.stamps);
        Ok(out)
    })
}

/// The tables of one sheet or of all of them. What a sheet shows of the model stands in the model itself.
fn on_sheets(document: &file::Document, mm: f64, only: Option<&file::Sheet>) -> Result<tables::Tables, ReadError> {
    let mut out = tables::Tables::default();
    // The sheets of a printed file are its model.
    let all = document.sheets.iter().filter(|s| if let Some(only) = only { std::ptr::eq(*s, only) } else { !document.printed });
    for sheet in all {
        let (scene, _) = scene::build(document, &Look { mm, sheet: Some(sheet), alone: true, ..Look::default() })?;
        let found = tables::find(&scene);
        out.tables.extend(found.tables.into_iter().map(|t| Table { sheet: Some(sheet.name.clone()), ..t }));
        out.stamps.extend(found.stamps.into_iter().map(|s| Stamp { sheet: Some(sheet.name.clone()), ..s }));
    }
    Ok(out)
}

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Objects {
    pub objects: Vec<Object>,
    /// What was not read.
    pub notes: Vec<String>,
}

/// Everything on these layers exactly as it is drawn. A block is one object unless it is named in `opened`.
pub fn objects(path: impl AsRef<Path>, layers: &[String], opened: &[String], scope: &Scope) -> Result<Objects, ReadError> {
    check_scope(scope)?;
    let document = kept::open(path.as_ref())?;
    let (units, sheet) = self::opened(&document, scope)?;
    if let Some(building) = document.ifc.as_ref().filter(|_| sheet.is_none()) {
        let mut objects = building.objects(layers)?;
        if let Some(area) = scope.area_mm {
            objects.retain(|o| o.touches(&area));
        }
        return Ok(Objects { objects, notes: document.remarks(|_| true) });
    }
    // The units of the model say nothing about the paper.
    if !units.declared && sheet.is_none() {
        return Err(no_units());
    }
    if let Some(name) = opened.iter().find(|name| !document.blocks.contains_key(&name.to_lowercase())) {
        return Err(ReadError::new(format!("The file has no block '{name}'.")));
    }
    let (scene, _) = scene::build(&document, &Look { mm: units.mm_per_unit, sheet, wanted: layers, opened, alone: true, ..Look::default() })?;
    known_layers(&self::layers(&document, &scene), layers.iter())?;
    let mut objects = scene.exact;
    if let Some(area) = scope.area_mm {
        objects.retain(|o| o.touches(&area));
    }
    Ok(Objects { objects, notes: scene.remarks })
}

fn no_units() -> ReadError {
    ReadError::new("The file does not name the drawing units. Say how many millimetres are in one unit.")
}

fn sheet_info(sheet: &file::Sheet, mm: f64) -> SheetInfo {
    let windows = sheet.entities.iter().filter(|e| e.kind == "VIEWPORT").filter_map(|e| scene::Window::of(e, mm, sheet.mm));
    // A page of a printed file is a part of its model.
    let page = sheet.laid.as_ref().zip(sheet.in_model()).map(|(laid, place)| (laid.scale * mm, Extents { min_mm: place.min_mm.map(|v| v * mm), max_mm: place.max_mm.map(|v| v * mm) }));
    let windows = windows.map(|w| (w.scale, w.area)).chain(page).map(|(scale, area)| WindowInfo { scale: round(scale), area_mm: area.rounded() }).collect();
    SheetInfo { name: sheet.name.clone(), paper_mm: sheet.paper.map(Extents::rounded), windows }
}

/// Only what the shared data form holds.
pub fn read_walls(path: impl AsRef<Path>, request: &Request) -> Result<Reading, ReadError> {
    Ok(read_plan(path, request)?.reading)
}

pub fn read_plan(path: impl AsRef<Path>, request: &Request) -> Result<Plan, ReadError> {
    let path = path.as_ref();
    check(request)?;
    let document = kept::open(path)?;
    let known = request.mm_per_unit.or_else(|| document.units().map(|u| u.1));
    let mm = match known {
        Some(mm) => mm,
        None => {
            let (scene, _) = scene::build(&document, &Look { mm: 1.0, ..Look::default() })?;
            chains::unit(&scene.dimensions, 1.0).ok_or_else(no_units)?.mm_per_unit
        }
    };
    let (scene, _) = scene::build(&document, &Look { mm, area: request.area_mm, outlined: &outlined(&document, request), strokes: true, ..Look::default() })?;
    plan_of(path, &document, &scene, request)
}

/// Layers whose hatches are read as bodies: those of walls and of columns.
fn outlined(document: &file::Document, request: &Request) -> Vec<String> {
    let columns = document.layer_names().into_iter().filter(|l| columns::by_name(l));
    request.wall_layers.iter().cloned().chain(request.wall_hatches.iter().map(|h| h.layer.clone())).chain(columns).collect()
}

fn layers(document: &file::Document, scene: &scene::Scene) -> Vec<LayerInfo> {
    scene.layers(document.layer_names().iter().map(String::as_str))
}

fn plan_of(path: &Path, document: &kept::Opened, scene: &scene::Scene, request: &Request) -> Result<Plan, ReadError> {
    let name = path.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default();
    if let Some(building) = &document.ifc {
        return Ok(Plan { reading: building.reading(request, &name, scene.texts())?, openings: Vec::new() });
    }
    if document.scan {
        return Err(ReadError::new("This is a scan: the file holds only a picture and no drawing lines, so walls cannot be read from it. drawing_view shows the sheet."));
    }
    known_layers(&layers(document, scene), request.wall_layers.iter().chain(&request.opening_layers).chain(request.wall_hatches.iter().map(|h| &h.layer)))?;
    let here = tables::find(scene);
    // A schedule stands apart from the plan: beside it in the model or on a sheet.
    let all = all_tables(document, scene.unit, request.area_mm.is_none().then_some(&here))?;
    let section = request.section.as_ref().map(|place| section(place, document, scene.unit, &name)).transpose()?;
    let proved = request.mm_per_unit.is_none() && document.units().is_none();
    assemble::plan(scene, request, &name, &assemble::Around { here: &here, all: &all.tables, proved, section: section.as_ref().map(|(s, file)| (s, file.as_str())) })
}

/// The section with the most levels, and the name of its file.
fn section(place: &SectionPlace, document: &file::Document, mm: f64, name: &str) -> Result<(Section, String), ReadError> {
    let look = |document: &file::Document, mm: f64| -> Result<Vec<Section>, ReadError> { Ok(sections(&scene::build(document, &Look { mm, area: place.area_mm, ..Look::default() })?.0)) };
    let (found, name) = match &place.path {
        Some(path) => {
            let other = kept::open(path)?;
            let mm = other.units().map_or(1.0, |u| u.1);
            (look(&other, mm)?, path.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default())
        }
        None => (look(document, mm)?, name.to_owned()),
    };
    let best = found.into_iter().max_by_key(|s| s.levels.iter().filter(|l| l.slab.is_some()).count() * 100 + s.levels.len());
    best.map(|s| (s, name)).ok_or_else(|| ReadError::new("Where the section was said to be, there are no level marks that agree with the drawing."))
}

fn known_layers<'a>(known: &[LayerInfo], mut wanted: impl Iterator<Item = &'a String>) -> Result<(), ReadError> {
    match wanted.find(|w| !known.iter().any(|l| l.name.to_lowercase() == w.to_lowercase())) {
        Some(wanted) => Err(ReadError::new(format!("The file has no layer '{wanted}'."))),
        None => Ok(()),
    }
}

fn check(request: &Request) -> Result<(), ReadError> {
    let positive = |v: f64| v.is_finite() && v > 0.0;
    if request.wall_layers.is_empty() && request.wall_hatches.is_empty() {
        return Err(ReadError::new("The wall layers are not named."));
    }
    if !positive(request.min_thickness_mm) || !positive(request.max_thickness_mm) || request.min_thickness_mm > request.max_thickness_mm {
        return Err(ReadError::new("The limits of the wall thickness are wrong."));
    }
    check_area(request.area_mm)?;
    check_area(request.section.as_ref().and_then(|s| s.area_mm))?;
    if request.elevation_mm.is_some_and(|v| !v.is_finite() || v.abs() > 1e6) {
        return Err(ReadError::new("The elevation of the level is wrong."));
    }
    check_unit(request.mm_per_unit)
}

fn check_scope(scope: &Scope) -> Result<(), ReadError> {
    check_area(scope.area_mm)?;
    check_unit(scope.mm_per_unit)
}

fn check_unit(mm_per_unit: Option<f64>) -> Result<(), ReadError> {
    match mm_per_unit {
        Some(v) if !(v.is_finite() && v > 0.0) => Err(ReadError::new("The drawing unit has to be more than zero.")),
        _ => Ok(()),
    }
}

fn check_area(area: Option<Extents>) -> Result<(), ReadError> {
    let sound = |a: Extents| (0..2).all(|k| a.min_mm[k].abs() <= file::LIMIT && a.max_mm[k].abs() <= file::LIMIT && a.max_mm[k] - a.min_mm[k] >= 1.0);
    match area {
        Some(area) if !sound(area) => Err(ReadError::new("The area of the drawing is empty or wrong: min_mm has to be less than max_mm by at least 1 mm.")),
        _ => Ok(()),
    }
}
