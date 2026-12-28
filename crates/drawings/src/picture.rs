//! The drawing as a PNG, and over it what the program recognised, so that the two can be compared by eye.

use std::collections::{BTreeMap, BTreeSet, HashMap};
use std::path::Path;

use archi_core::model::{LayerRole, Side, Wall, WallLine};
use serde::{Deserialize, Serialize};
use tiny_skia::{Color, FillRule, Paint, PathBuilder, Pixmap, Stroke, Transform};
use ttf_parser::{Face, GlyphId, OutlineBuilder};

use crate::art::{Art, LINE_SPACING, Vertical, Written};
use crate::hatch::MAX_STROKES;
use crate::rooms::Room;
use crate::scene::{self, Look, Scene};
use crate::{Extents, ReadError, Reading, Request, Unclear, file, kept, pdf};

const FONTS: [&str; 5] = [
    "C:\\Windows\\Fonts\\arial.ttf",
    "C:\\Windows\\Fonts\\segoeui.ttf",
    "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
    "/usr/share/fonts/TTF/DejaVuSans.ttf",
    "/usr/share/fonts/dejavu/DejaVuSans.ttf",
];
/// Free space around the whole drawing, as a share of its larger side.
const MARGIN: f64 = 0.03;
const MIN_HEIGHT_PX: f64 = 100.0;
/// Smaller texts of the drawing are only smudges.
const MIN_TEXT_PX: f64 = 4.0;
/// Characters of drawing texts on one picture.
const MAX_CHARS: usize = 100_000;
/// Lines of a pattern closer than this many pixels are shown as a tint.
const MIN_PATTERN_PX: f64 = 3.0;
const HIDDEN_NAMED: usize = 12;

const WALL: [u8; 3] = [30, 100, 235];
const OPENING: [u8; 3] = [240, 140, 0];
const UNCLEAR: [u8; 3] = [220, 20, 30];
const COLUMN: [u8; 3] = [130, 50, 170];
const LAYERS: [[u8; 3]; 10] = [[25, 25, 25], [0, 125, 60], [140, 40, 180], [150, 85, 20], [0, 130, 150], [200, 30, 130], [105, 115, 0], [30, 45, 140], [110, 110, 110], [130, 20, 40]];

/// The place of a layer in the file and its colour.
type Ink = (usize, [u8; 3]);

#[derive(Clone, Debug, PartialEq, Deserialize)]
#[serde(default, deny_unknown_fields)]
pub struct PictureRequest {
    /// Empty means all.
    pub layers: Vec<String>,
    /// What to show. None means the part that `walls` are read in, else the whole drawing with a small margin.
    pub area_mm: Option<Extents>,
    /// This sheet as it is printed; its areas are in millimetres of paper.
    pub sheet: Option<String>,
    pub width_px: u32,
    /// Overrides the units of the file.
    pub mm_per_unit: Option<f64>,
    /// Also draw what `read_walls` recognises.
    pub walls: Option<Request>,
}

impl Default for PictureRequest {
    fn default() -> Self {
        Self { layers: Vec::new(), area_mm: None, sheet: None, width_px: 1600, mm_per_unit: None, walls: None }
    }
}

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Picture {
    #[serde(skip)]
    pub png: Vec<u8>,
    pub width_px: u32,
    pub height_px: u32,
    /// The part of the drawing that is shown.
    pub area_mm: Extents,
    pub mm_per_px: f64,
    pub colours: Vec<LayerColour>,
    /// What could not be drawn.
    pub notes: Vec<String>,
    pub walls: usize,
    pub unclear: Vec<Unclear>,
}

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct LayerColour {
    pub layer: String,
    pub colour: String,
}

pub fn picture(path: impl AsRef<Path>, request: &PictureRequest) -> Result<Picture, ReadError> {
    render(path.as_ref(), request, &FONTS)
}

fn render(path: &Path, request: &PictureRequest, fonts: &[&str]) -> Result<Picture, ReadError> {
    check(request)?;
    let document = kept::open(path)?;
    // A page of a PDF, and a scan which has nothing else, are shown as they are printed.
    let scan = document.printed && document.sheets.iter().flat_map(|s| &s.entities).chain(&document.entities).all(|e| e.kind == "TEXT");
    if let (Some(bytes), None) = (&document.pdf, &request.walls)
        && (request.sheet.is_some() || scan)
    {
        return printed(&document, bytes, request);
    }
    let mut notes = Vec::new();
    let asked = request.mm_per_unit.or_else(|| request.walls.as_ref().and_then(|w| w.mm_per_unit));
    let mm = asked.or_else(|| document.units().map(|u| u.1)).unwrap_or_else(|| {
        notes.push("The file does not name the drawing units: one unit is taken as one millimetre.".to_owned());
        1.0
    });
    let walls = match &request.walls {
        Some(walls) => {
            let walls = Request { mm_per_unit: request.mm_per_unit.or(walls.mm_per_unit), ..walls.clone() };
            crate::check(&walls)?;
            if walls.mm_per_unit.is_none() && document.units().is_none() {
                return Err(crate::no_units());
            }
            Some(walls)
        }
        None => None,
    };
    let sheet = request.sheet.as_deref().map(|name| document.sheet(name)).transpose()?;
    let paper = sheet.and_then(|s| s.paper);
    let shown_area = request.area_mm.or(walls.as_ref().and_then(|w| w.area_mm)).or(paper);
    let (scene, art) = scene::build(&document, &Look { mm, sheet, area: shown_area.filter(|_| sheet.is_none()), art: true, ..Look::default() })?;
    let known = crate::layers(&document, &scene);
    crate::known_layers(&known, request.layers.iter())?;
    let reading = match &walls {
        Some(walls) => {
            let (scene, _) = scene::build(&document, &Look { mm, area: walls.area_mm, outlined: &crate::outlined(&document, walls), strokes: true, ..Look::default() })?;
            let plan = crate::plan_of(path, &document, &scene, walls)?;
            Some(plan.reading)
        }
        None => None,
    };

    // The colour of a layer depends on its place among all layers of the file, not on what is asked for.
    let wanted: BTreeSet<String> = request.layers.iter().map(|l| l.to_lowercase()).collect();
    let colour_of: BTreeMap<String, (usize, [u8; 3])> = known.iter().enumerate().map(|(i, l)| (l.name.to_lowercase(), (i, layer_colour(i)))).collect();
    let shown = |layer: &str| {
        let key = layer.to_lowercase();
        let seen = if wanted.is_empty() { !scene.hidden.contains(&key) } else { wanted.contains(&key) };
        seen.then(|| colour_of.get(&key).map_or((usize::MAX, LAYERS[0]), |c| *c))
    };

    let font_file = fonts.iter().find_map(|p| std::fs::read(p).ok().filter(|d| Face::parse(d, 0).is_ok()));
    let font = font_file.as_deref().and_then(|d| Face::parse(d, 0).ok()).map(Font::new);
    if font.is_none() {
        notes.push("No system font was found: the picture has no texts and no numbers.".to_owned());
    }

    let area = match shown_area {
        Some(area) => area,
        None => whole(&scene, &art, reading.as_ref(), font.as_ref(), &shown)?,
    };
    let view = View::new(area, request.width_px);
    let mut canvas = Canvas { pixmap: Pixmap::new(view.width, view.height).ok_or_else(|| ReadError::new("There is not enough memory for the picture."))?, view, font };
    canvas.pixmap.fill(Color::WHITE);

    let used = canvas.drawing(&scene, &art, &shown, &mut notes);
    let colours = known.iter().filter(|l| used.contains(&l.name.to_lowercase())).map(|l| {
        let c = colour_of[&l.name.to_lowercase()].1;
        LayerColour { layer: l.name.clone(), colour: format!("#{:02x}{:02x}{:02x}", c[0], c[1], c[2]) }
    });
    let colours = colours.collect();
    if let Some(reading) = &reading {
        canvas.recognised(reading, &mut notes);
        canvas.rooms(&reading.rooms);
    }
    for (what, count) in &art.skipped {
        notes.push(format!("Not drawn: {what}: {count}."));
    }
    let hidden: Vec<_> = known.iter().filter(|l| wanted.is_empty() && l.hidden && l.lines + l.texts + l.blocks > 0).map(|l| format!("'{}'", l.name)).collect();
    if !hidden.is_empty() {
        let more = hidden.len().saturating_sub(HIDDEN_NAMED);
        let named = hidden[..hidden.len() - more].join(", ");
        notes.push(format!("Layers that are off in the drawing are not shown: {named}{}. To see them, name them in layers.", if more > 0 { format!(" and {more} more") } else { String::new() }));
    }
    // Designers keep drafts beside a sheet.
    if let (None, Some(paper), Some(all)) = (request.area_mm, paper, scene.extents()) {
        let beyond = (0..2).any(|k| all.min_mm[k] < paper.min_mm[k] - 5.0 || all.max_mm[k] > paper.max_mm[k] + 5.0);
        if beyond {
            let r = |v: [f64; 2]| format!("[{:.0}, {:.0}]", v[0], v[1]);
            notes.push(format!("There are objects beyond the edge of the sheet too, from {} to {} mm: name this area in area_mm to see them.", r(all.min_mm), r(all.max_mm)));
        }
    }
    notes.extend(scene.remarks.iter().map(|r| format!("In the drawing: {r}.")));

    let png = encode(&canvas.pixmap)?;
    let view = canvas.view;
    Ok(Picture {
        png,
        width_px: view.width,
        height_px: view.height,
        area_mm: view.area(),
        mm_per_px: 1.0 / view.scale,
        colours,
        notes,
        walls: reading.as_ref().map_or(0, |r| r.model.walls.len()),
        unclear: reading.map(|r| r.unclear).unwrap_or_default(),
    })
}

mod shades;

use shades::encode;


/// The longer side of a whole page that is drawn to cut a part out of it.
const PAGE_PX: f64 = 8000.0;

fn printed(document: &file::Document, bytes: &[u8], request: &PictureRequest) -> Result<Picture, ReadError> {
    let sheet = match &request.sheet {
        Some(name) => document.sheet(name)?,
        None => document.sheets.first().ok_or_else(|| ReadError::new("The PDF has no pages."))?,
    };
    let page = document.sheets.iter().position(|s| std::ptr::eq(s, sheet)).unwrap_or(0);
    let paper = sheet.paper.ok_or_else(|| ReadError::new("The page has no size."))?;
    let area = request.area_mm.unwrap_or(paper);
    let size = |k: usize| area.max_mm[k] - area.min_mm[k];
    let scale = (f64::from(request.width_px) / size(0)).min(PAGE_PX / paper.max_mm[0].max(paper.max_mm[1]));
    let (wide, high, pixels) = pdf::page_image(bytes, page, scale)?;
    let (width, height) = ((size(0) * scale).round().max(1.0) as u32, (size(1) * scale).round().max(1.0) as u32);
    let height = height.min(8000);
    let mut cut = Pixmap::new(width, height).ok_or_else(|| ReadError::new("There is not enough memory for the picture."))?;
    cut.fill(Color::WHITE);
    // The page has Y down from its top edge.
    let (left, top) = ((area.min_mm[0] * scale).round() as i64, ((paper.max_mm[1] - area.max_mm[1]) * scale).round() as i64);
    let data = cut.data_mut();
    for y in 0..height {
        let from = i64::from(y) + top;
        if !(0..i64::from(high)).contains(&from) {
            continue;
        }
        let (first, last) = (left.max(0), (left + i64::from(width)).min(i64::from(wide)));
        if first < last {
            let source = ((from * i64::from(wide) + first) * 4) as usize;
            let target = ((i64::from(y) * i64::from(width) + first - left) * 4) as usize;
            let long = ((last - first) * 4) as usize;
            data[target..target + long].copy_from_slice(&pixels[source..source + long]);
        }
    }
    let mut notes = vec!["The page is shown as it is printed, not by layers.".to_owned()];
    notes.extend(document.remarks(|s| std::ptr::eq(s, sheet)).iter().map(|n| format!("In the drawing: {n}.")));
    let (png, less) = shades::encode_page(&cut)?;
    let [width_px, height_px] = less.unwrap_or([width, height]);
    if less.is_some() {
        notes.push(format!("The picture is heavy: to keep its colours it was reduced to {width_px} pixels in width. For more detail look at a part of the sheet with area_mm."));
    }
    Ok(Picture { png, width_px, height_px, area_mm: area, mm_per_px: f64::from(width) / f64::from(width_px) / scale, colours: Vec::new(), notes, walls: 0, unclear: Vec::new() })
}

fn check(request: &PictureRequest) -> Result<(), ReadError> {
    if !(200..=4000).contains(&request.width_px) {
        return Err(ReadError::new("The width of the picture has to be from 200 to 4000 pixels."));
    }
    if request.sheet.is_some() && request.walls.is_some() {
        return Err(ReadError::new("Walls are read in the model and not on a sheet: in place of sheet give area_mm from the window of this sheet."));
    }
    crate::check_unit(request.mm_per_unit)?;
    crate::check_area(request.area_mm)
}

fn layer_colour(index: usize) -> [u8; 3] {
    if let Some(&colour) = LAYERS.get(index) {
        return colour;
    }
    // Further hues by the golden angle, dark enough for white paper.
    let hue = (index as f64 * 137.508).rem_euclid(360.0);
    let value = if index.is_multiple_of(2) { 0.7 } else { 0.52 };
    [5.0, 3.0, 1.0].map(|n: f64| {
        let k = (n + hue / 60.0).rem_euclid(6.0);
        (255.0 * value * (1.0 - 0.85 * k.min(4.0 - k).clamp(0.0, 1.0))) as u8
    })
}

/// Everything that will be drawn, with a margin.
fn whole(scene: &Scene, art: &Art, reading: Option<&Reading>, font: Option<&Font>, shown: &impl Fn(&str) -> Option<Ink>) -> Result<Extents, ReadError> {
    let mut low = [f64::INFINITY; 2];
    let mut high = [f64::NEG_INFINITY; 2];
    let mut add = |p: [f64; 2]| {
        if p.iter().all(|v| v.is_finite() && v.abs() <= 1e12) {
            for k in 0..2 {
                low[k] = low[k].min(p[k]);
                high[k] = high[k].max(p[k]);
            }
        }
    };
    for s in scene.segments.iter().filter(|s| shown(&s.layer).is_some()) {
        add(s.a);
        add(s.b);
    }
    art.curves.iter().filter(|c| shown(&c.layer).is_some()).flat_map(|c| &c.points).for_each(|&p| add(p));
    art.fills.iter().filter(|f| shown(&f.layer).is_some()).flat_map(|f| f.loops.iter().flatten()).for_each(|&p| add(p));
    art.hatches.iter().filter(|h| shown(&h.layer).is_some()).flat_map(|h| h.loops.iter().flatten()).for_each(|&p| add(p));
    for t in art.texts.iter().filter(|t| shown(&t.layer).is_some()) {
        text_corners(t, font).into_iter().for_each(&mut add);
    }
    if let Some(r) = reading {
        r.model.walls.iter().flat_map(|w| [w.start_mm, w.end_mm]).for_each(&mut add);
        Body::all(&r.model.walls).iter().flatten().flat_map(|b| b.outline(0.0, b.length)).for_each(&mut add);
        // What was not understood may be what cannot be drawn either: its ring must still be seen.
        r.unclear.iter().flat_map(|u| &u.at_mm).for_each(|&p| add(p));
    }
    if low[0] > high[0] {
        return Err(ReadError::new("The drawing has nothing to show on the chosen layers."));
    }
    let pad = (high[0] - low[0]).max(high[1] - low[1]).max(100.0) * MARGIN;
    Ok(Extents { min_mm: low.map(|v| v - pad), max_mm: high.map(|v| v + pad) })
}

/// The rough box of a text of the drawing.
fn text_corners(t: &Written, font: Option<&Font>) -> [[f64; 2]; 4] {
    let lines: Vec<&str> = t.text.lines().collect();
    let widest = lines.iter().map(|l| match font {
        Some(f) => f.width(l, t.height_mm / f.cap),
        None => 0.7 * t.height_mm * l.chars().count() as f64,
    });
    let width = widest.fold(0.0, f64::max);
    let first = first_baseline(t, lines.len());
    let (top, bottom) = (first + t.height_mm, first - lines.len().saturating_sub(1) as f64 * LINE_SPACING * t.height_mm);
    let up = [-t.along[1], t.along[0]];
    let at = |x: f64, y: f64| [0, 1].map(|k| t.at[k] + t.along[k] * (x - t.across * width) + up[k] * y);
    [at(0.0, bottom), at(width, bottom), at(width, top), at(0.0, top)]
}

/// How far above the anchor the first baseline stands.
fn first_baseline(t: &Written, lines: usize) -> f64 {
    let below = lines.saturating_sub(1) as f64 * LINE_SPACING * t.height_mm;
    match t.vertical {
        Vertical::Baseline => 0.0,
        Vertical::Bottom => below + 0.2 * t.height_mm,
        Vertical::Middle => (below + t.height_mm) / 2.0 - t.height_mm,
        Vertical::Top => -t.height_mm,
    }
}

/// Millimetres to pixels, Y up in the drawing and down on the picture.
#[derive(Clone, Copy)]
struct View {
    width: u32,
    height: u32,
    /// Pixels per millimetre.
    scale: f64,
    centre: [f64; 2],
}

impl View {
    fn new(area: Extents, width: u32) -> Self {
        let size = [0, 1].map(|k| area.max_mm[k] - area.min_mm[k]);
        let wanted = f64::from(width) * size[1] / size[0];
        let height = wanted.round().clamp(MIN_HEIGHT_PX, 2.0 * f64::from(width));
        let scale = (f64::from(width) / size[0]).min(height / size[1]);
        let centre = [0, 1].map(|k| (area.min_mm[k] + area.max_mm[k]) / 2.0);
        Self { width, height: height as u32, scale, centre }
    }

    fn area(&self) -> Extents {
        let half = [self.width, self.height].map(|v| f64::from(v) / 2.0 / self.scale);
        Extents { min_mm: [0, 1].map(|k| self.centre[k] - half[k]), max_mm: [0, 1].map(|k| self.centre[k] + half[k]) }
    }

    fn px(&self, p: [f64; 2]) -> [f64; 2] {
        [f64::from(self.width) / 2.0 + (p[0] - self.centre[0]) * self.scale, f64::from(self.height) / 2.0 - (p[1] - self.centre[1]) * self.scale]
    }

    /// Does the box of these pixel points touch the picture?
    fn sees(&self, points: &[[f64; 2]], around: f64) -> bool {
        let size = [self.width, self.height];
        (0..2).all(|k| points.iter().any(|p| p[k] >= -around) && points.iter().any(|p| p[k] <= f64::from(size[k]) + around))
    }

    /// The picture itself in pixels, a little wider.
    fn sheet(&self) -> Extents {
        Extents { min_mm: [-2.0; 2], max_mm: [f64::from(self.width) + 2.0, f64::from(self.height) + 2.0] }
    }

    /// The part of a pixel segment that is on the picture.
    fn clip(&self, a: [f64; 2], b: [f64; 2]) -> Option<([f64; 2], [f64; 2])> {
        self.sheet().segment(a, b)
    }

    /// A filled polygon cut to the picture.
    fn clip_polygon(&self, points: &[[f64; 2]]) -> Vec<[f64; 2]> {
        self.sheet().polygon(points)
    }
}

struct Font<'a> {
    face: Face<'a>,
    /// Height of a capital letter in ems: the height of a CAD text is this one.
    cap: f64,
}

impl<'a> Font<'a> {
    fn new(face: Face<'a>) -> Self {
        let cap = f64::from(face.capital_height().filter(|&h| h > 0).unwrap_or(0));
        let cap = if cap > 0.0 { cap / f64::from(face.units_per_em()) } else { 0.72 };
        Self { face, cap }
    }

    fn glyph(&self, c: char) -> GlyphId {
        // Few fonts have the sign of a diameter itself.
        let like = if matches!(c, '⌀' | '∅') { 'Ø' } else { '?' };
        self.face.glyph_index(c).or_else(|| self.face.glyph_index(like)).unwrap_or(GlyphId(0))
    }

    fn width(&self, text: &str, em: f64) -> f64 {
        let units: f64 = text.chars().map(|c| f64::from(self.face.glyph_hor_advance(self.glyph(c)).unwrap_or(0))).sum();
        units * em / f64::from(self.face.units_per_em())
    }

    /// Glyph outlines; `origin` is the left end of the baseline and `along` its direction, both in pixels.
    fn path(&self, text: &str, em: f64, origin: [f64; 2], along: [f64; 2]) -> Option<tiny_skia::Path> {
        let k = em / f64::from(self.face.units_per_em());
        let mut pen = Pen { path: PathBuilder::new(), origin, along, k, advance: 0.0 };
        for c in text.chars() {
            let glyph = self.glyph(c);
            self.face.outline_glyph(glyph, &mut pen);
            pen.advance += f64::from(self.face.glyph_hor_advance(glyph).unwrap_or(0));
        }
        pen.path.finish()
    }
}

struct Pen {
    path: PathBuilder,
    origin: [f64; 2],
    along: [f64; 2],
    k: f64,
    advance: f64,
}

impl Pen {
    fn at(&self, x: f32, y: f32) -> (f32, f32) {
        let (x, y) = ((f64::from(x) + self.advance) * self.k, f64::from(y) * self.k);
        // "Up" on a picture with Y down is (along.y, -along.x).
        ((self.origin[0] + self.along[0] * x + self.along[1] * y) as f32, (self.origin[1] + self.along[1] * x - self.along[0] * y) as f32)
    }
}

impl OutlineBuilder for Pen {
    fn move_to(&mut self, x: f32, y: f32) {
        let p = self.at(x, y);
        self.path.move_to(p.0, p.1);
    }

    fn line_to(&mut self, x: f32, y: f32) {
        let p = self.at(x, y);
        self.path.line_to(p.0, p.1);
    }

    fn quad_to(&mut self, x1: f32, y1: f32, x: f32, y: f32) {
        let (a, p) = (self.at(x1, y1), self.at(x, y));
        self.path.quad_to(a.0, a.1, p.0, p.1);
    }

    fn curve_to(&mut self, x1: f32, y1: f32, x2: f32, y2: f32, x: f32, y: f32) {
        let (a, b, p) = (self.at(x1, y1), self.at(x2, y2), self.at(x, y));
        self.path.cubic_to(a.0, a.1, b.0, b.1, p.0, p.1);
    }

    fn close(&mut self) {
        self.path.close();
    }
}

/// The body of a wall in plan: a stretch along its line, between two offsets to the left of it.
struct Body {
    /// The wall itself: it may go by an arc.
    wall: Wall,
    u: [f64; 2],
    length: f64,
    offs: [f64; 2],
    /// Where each face begins and ends along the line; a corner with another wall cuts them on a slant.
    cuts: [[f64; 2]; 2],
    /// The side of an unsymmetrical wall was not known.
    guessed: bool,
}

impl Body {
    /// None when the thickness is not known.
    fn of(wall: &Wall) -> Option<Self> {
        let total = wall.thickness_mm().filter(|&t| t > 0.0)?;
        let length = wall.length_mm();
        let u = [0, 1].map(|k| (wall.end_mm[k] - wall.start_mm[k]) / length);
        // Distances from the outer face.
        let sum = |count: usize| wall.layers[..count].iter().filter_map(|l| l.thickness_mm).sum::<f64>();
        let bearing = |l: &archi_core::model::Layer| l.role == LayerRole::Bearing;
        let core_from = wall.layers.iter().position(bearing).map_or(0.0, sum);
        let core_to = wall.layers.iter().rposition(bearing).map_or(total, |i| sum(i + 1));
        let line = match wall.line {
            WallLine::Outside => 0.0,
            WallLine::CoreOutside => core_from,
            WallLine::CoreCenter => (core_from + core_to) / 2.0,
            WallLine::Center => total / 2.0,
            WallLine::CoreInside => core_to,
            WallLine::Inside => total,
        };
        let guessed = wall.outside.is_none() && (line - total / 2.0).abs() > 0.01;
        let offs = match wall.outside {
            Some(Side::Left) => [line - total, line],
            Some(Side::Right) => [-line, total - line],
            None => [-total / 2.0, total / 2.0],
        };
        length.is_normal().then_some(Self { wall: wall.clone(), u, length, offs, cuts: [[0.0; 2], [length; 2]], guessed })
    }

    /// The bodies of all walls, joined where two of them end at one point, as CAD and Revit show a corner.
    fn all(walls: &[Wall]) -> Vec<Option<Self>> {
        let mut bodies: Vec<_> = walls.iter().map(Self::of).collect();
        let key = |p: [f64; 2]| (p[0].round() as i64, p[1].round() as i64);
        let mut joints: HashMap<(i64, i64), Vec<(usize, usize)>> = HashMap::new();
        // Faces of arcs are not cut on a slant.
        for (i, w) in walls.iter().enumerate().filter(|(i, w)| bodies[*i].is_some() && w.arc().is_none()) {
            joints.entry(key(w.start_mm)).or_default().push((i, 0));
            joints.entry(key(w.end_mm)).or_default().push((i, 1));
        }
        for joint in joints.values() {
            let &[first, second] = &joint[..] else { continue };
            for ((i, end), (j, other_end)) in [(first, second), (second, first)] {
                let cut = bodies[i].as_ref().zip(bodies[j].as_ref()).and_then(|(a, b)| a.corner(end, b, other_end));
                if let (Some(cut), Some(body)) = (cut, &mut bodies[i]) {
                    body.cuts[end] = cut;
                }
            }
        }
        bodies
    }

    /// Where the faces of this wall meet those of the other one: outer with outer, inner with inner.
    fn corner(&self, end: usize, other: &Body, other_end: usize) -> Option<[f64; 2]> {
        let away = |u: [f64; 2], end: usize| if end == 0 { u } else { [-u[0], -u[1]] };
        let (a, b) = (away(self.u, end), away(other.u, other_end));
        let turn = a[0] * b[1] - a[1] * b[0];
        if turn.abs() < 0.17 {
            return None;
        }
        let normals = [self.u, other.u].map(|u| [-u[1], u[0]]);
        // Which face of each wall looks towards the other one.
        let inward = |n: [f64; 2], towards: [f64; 2], along: [f64; 2]| {
            let dot = |a: [f64; 2], b: [f64; 2]| a[0] * b[0] + a[1] * b[1];
            usize::from(dot(n, towards) - dot(n, along) * dot(towards, along) > 0.0)
        };
        let (mine, theirs) = (inward(normals[0], b, a), inward(normals[1], a, b));
        Some([0, 1].map(|face| {
            let their = if face == mine { theirs } else { 1 - theirs };
            let gap = [0, 1].map(|k| normals[1][k] * other.offs[their] - normals[0][k] * self.offs[face]);
            let along = (gap[0] * b[1] - gap[1] * b[0]) / turn;
            if end == 0 { along } else { self.length - along }
        }))
    }

    fn point(&self, along: f64, off: f64) -> [f64; 2] {
        self.wall.point_mm(along, off)
    }

    /// Corners always go round the same way, so that bodies that overlap join into one.
    fn outline(&self, from: f64, to: f64) -> Vec<[f64; 2]> {
        let steps = self.wall.arc().map_or(1, |a| (((to - from) / a.radius_mm).to_degrees() / 5.0).ceil().max(1.0) as usize);
        let face = |face: usize| {
            (0..=steps).map(move |i| {
                let along = from + (to - from) * i as f64 / steps as f64;
                let along = if along <= 0.0 { self.cuts[0][face] } else if along >= self.length { self.cuts[1][face] } else { along };
                self.point(along, self.offs[face])
            })
        };
        face(0).chain(face(1).rev()).collect()
    }

    fn middle(&self, along: f64) -> [f64; 2] {
        self.point(along, (self.offs[0] + self.offs[1]) / 2.0)
    }
}

fn paint(colour: [u8; 3], alpha: u8) -> Paint<'static> {
    let mut paint = Paint::default();
    paint.set_color_rgba8(colour[0], colour[1], colour[2], alpha);
    paint
}

struct Canvas<'a> {
    pixmap: Pixmap,
    view: View,
    font: Option<Font<'a>>,
}

/// A number to be written at a point; `along` is the direction in which it may slide, in pixels.
struct Label {
    /// The place it names.
    of: [f64; 2],
    at: [f64; 2],
    along: [f64; 2],
    text: String,
    colour: [u8; 3],
    /// How long is what it names, in pixels. Among many labels those of what is shorter than its plate are left out.
    long: f64,
}

/// More labels than this are many.
const CROWDED: usize = 80;

const ROOM: [u8; 3] = [0, 120, 60];

impl Canvas<'_> {
    /// The rooms of a plan over its drawing, by the names of the reading.
    fn rooms(&mut self, rooms: &[Room]) {
        let size = (f64::from(self.view.width) / 100.0).clamp(12.0, 22.0);
        let label = |r: &Room| {
            let at = self.view.px(r.at_mm);
            let area = r.area_m2.map_or(String::new(), |v| format!("{v:.1} m²"));
            Label { of: at, at, along: [1.0, 0.0], text: format!("{} {area}", r.id).trim().to_owned(), colour: ROOM, long: f64::MAX }
        };
        let labels: Vec<Label> = rooms.iter().map(label).collect();
        self.labels(&labels, size);
    }

    fn stroke(&mut self, path: PathBuilder, colour: [u8; 3], width: f32) {
        if let Some(path) = path.finish() {
            let stroke = Stroke { width, ..Stroke::default() };
            self.pixmap.stroke_path(&path, &paint(colour, 255), &stroke, Transform::identity(), None);
        }
    }

    fn fill(&mut self, path: Option<tiny_skia::Path>, colour: [u8; 3], alpha: u8) {
        if let Some(path) = path {
            self.pixmap.fill_path(&path, &paint(colour, alpha), FillRule::Winding, Transform::identity(), None);
        }
    }

    /// Lines and texts of the drawing itself; returns the layers that have something on them.
    fn drawing(&mut self, scene: &Scene, art: &Art, shown: &impl Fn(&str) -> Option<Ink>, notes: &mut Vec<String>) -> BTreeSet<String> {
        let view = self.view;
        let mut used = BTreeSet::new();
        self.areas(art, shown, &mut used, notes);
        // Paths by layer, in the order of the layers; long ones are drawn in parts to stay fast.
        let mut paths: BTreeMap<usize, ([u8; 3], PathBuilder, usize)> = BTreeMap::new();
        let mut last: Option<(&str, Option<Ink>)> = None;
        let segments = scene.segments.iter().map(|s| (s.layer.as_str(), s.a, s.b));
        let curves = art.curves.iter().flat_map(|c| c.points.windows(2).map(|w| (c.layer.as_str(), w[0], w[1])));
        for (layer, a, b) in segments.chain(curves) {
            let known = match last {
                Some((name, known)) if name == layer => known,
                _ => {
                    let known = shown(layer);
                    if known.is_some() {
                        used.insert(layer.to_lowercase());
                    }
                    last = Some((layer, known));
                    known
                }
            };
            let Some((order, colour)) = known else { continue };
            let Some((a, b)) = view.clip(view.px(a), view.px(b)) else { continue };
            let (_, path, count) = paths.entry(order).or_insert_with(|| (colour, PathBuilder::new(), 0));
            // Consecutive pieces of one polyline join up.
            let from = (a[0] as f32, a[1] as f32);
            if path.last_point().is_none_or(|p| (p.x, p.y) != from) {
                path.move_to(from.0, from.1);
            }
            path.line_to(b[0] as f32, b[1] as f32);
            *count += 1;
            if *count >= 512 {
                let full = std::mem::replace(path, PathBuilder::new());
                *count = 0;
                self.stroke(full, colour, 1.0);
            }
        }
        for (colour, path, _) in paths.into_values() {
            self.stroke(path, colour, 1.0);
        }

        let Some(font) = self.font.take() else { return used };
        let (mut small, mut chars, mut cut) = (0, 0, 0);
        for t in &art.texts {
            let Some((_, colour)) = shown(&t.layer) else { continue };
            used.insert(t.layer.to_lowercase());
            let corners = text_corners(t, Some(&font)).map(|p| view.px(p));
            if !view.sees(&corners, 2.0) {
                continue;
            }
            let height = t.height_mm * view.scale;
            if height < MIN_TEXT_PX {
                small += 1;
                continue;
            }
            // A letter many times larger than the picture is a mistake in the drawing, not something to read.
            if chars > MAX_CHARS || height > 4.0 * f64::from(view.width) {
                cut += 1;
                continue;
            }
            let along = [t.along[0], -t.along[1]];
            let up = [along[1], -along[0]];
            let at = view.px(t.at);
            let lines: Vec<&str> = t.text.lines().collect();
            let first = first_baseline(t, lines.len()) * view.scale;
            for (i, line) in lines.iter().enumerate() {
                let line: String = line.chars().take(500).collect();
                chars += line.chars().count();
                let em = height / font.cap;
                let lift = first - i as f64 * LINE_SPACING * height;
                let back = t.across * font.width(&line, em);
                let origin = [0, 1].map(|k| at[k] + up[k] * lift - along[k] * back);
                let path = font.path(&line, em, origin, along);
                self.fill(path, colour, 255);
            }
        }
        self.font = Some(font);
        if small > 0 {
            notes.push(format!("{small} texts are too small for this scale and were left out: choose a smaller area."));
        }
        if cut > 0 {
            notes.push(format!("{cut} texts are not drawn: they are too large, or there are too many of them."));
        }
        used
    }

    /// Hatches and thick lines, under everything else.
    fn areas(&mut self, art: &Art, shown: &impl Fn(&str) -> Option<Ink>, used: &mut BTreeSet<String>, notes: &mut Vec<String>) {
        let view = self.view;
        let window = view.area();
        let finest = MIN_PATTERN_PX / view.scale;
        let (mut strokes, mut cut) = (0, 0);
        for h in &art.hatches {
            let Some((_, colour)) = shown(&h.layer) else { continue };
            used.insert(h.layer.to_lowercase());
            if strokes > MAX_STROKES {
                cut += 1;
                continue;
            }
            let mut path = PathBuilder::new();
            let clear = h.strokes(window, finest, &mut |a, b| {
                if let Some((a, b)) = view.clip(view.px(a), view.px(b)).filter(|_| strokes <= MAX_STROKES) {
                    strokes += 1;
                    path.move_to(a[0] as f32, a[1] as f32);
                    path.line_to(b[0] as f32, b[1] as f32);
                }
            });
            if clear {
                if let Some(path) = path.finish() {
                    self.pixmap.stroke_path(&path, &paint(colour, 130), &Stroke::default(), Transform::identity(), None);
                }
            } else {
                self.area(&h.loops, colour, 50);
            }
        }
        for f in &art.fills {
            let Some((_, colour)) = shown(&f.layer) else { continue };
            used.insert(f.layer.to_lowercase());
            self.area(&f.loops, colour, if f.strong { 210 } else { 90 });
        }
        if cut > 0 {
            notes.push(format!("{cut} hatches are not drawn: there are too many of them. Choose a smaller area."));
        }
    }

    /// What is inside two loops is a hole.
    fn area(&mut self, loops: &[Vec<[f64; 2]>], colour: [u8; 3], alpha: u8) {
        let mut path = PathBuilder::new();
        for outline in loops {
            self.polygon(&mut path, outline);
        }
        if let Some(path) = path.finish() {
            self.pixmap.fill_path(&path, &paint(colour, alpha), FillRule::EvenOdd, Transform::identity(), None);
        }
    }

    fn polygon(&self, path: &mut PathBuilder, points: &[[f64; 2]]) {
        let pixels: Vec<_> = points.iter().map(|&p| self.view.px(p)).collect();
        for (i, p) in self.view.clip_polygon(&pixels).iter().enumerate() {
            match i {
                0 => path.move_to(p[0] as f32, p[1] as f32),
                _ => path.line_to(p[0] as f32, p[1] as f32),
            }
        }
        path.close();
    }

    fn circle(&mut self, at: [f64; 2], radius: f64, colour: [u8; 3], ring: Option<f32>) {
        let mut path = PathBuilder::new();
        path.push_circle(at[0] as f32, at[1] as f32, radius as f32);
        match ring {
            Some(width) => self.stroke(path, colour, width),
            None => self.fill(path.finish(), colour, 255),
        }
    }

    fn recognised(&mut self, reading: &Reading, notes: &mut Vec<String>) {
        let view = self.view;
        let size = (f64::from(view.width) / 100.0).clamp(12.0, 22.0);
        let mut bodies = PathBuilder::new();
        let mut openings = PathBuilder::new();
        let mut street = PathBuilder::new();
        let mut labels = Vec::new();
        let mut dots = Vec::new();
        let (mut thin, mut guessed) = (Vec::new(), Vec::new());
        for (wall, body) in reading.model.walls.iter().zip(Body::all(&reading.model.walls)) {
            let (start, end) = (view.px(wall.start_mm), view.px(wall.end_mm));
            let long = (end[0] - start[0]).hypot(end[1] - start[1]).max(1e-9);
            let along = [(end[0] - start[0]) / long, (end[1] - start[1]) / long];
            let Some(body) = body else {
                thin.push(wall.id.clone());
                if let Some((a, b)) = view.clip(start, end) {
                    let mut path = PathBuilder::new();
                    path.move_to(a[0] as f32, a[1] as f32);
                    path.line_to(b[0] as f32, b[1] as f32);
                    self.stroke(path, WALL, 3.0);
                    let at = [(a[0] + b[0]) / 2.0, (a[1] + b[1]) / 2.0];
                    labels.push(Label { of: at, at, along, text: wall.id.clone(), colour: WALL, long: f64::MAX });
                }
                continue;
            };
            if body.guessed {
                guessed.push(wall.id.clone());
            }
            let mut holes: Vec<_> = wall.openings.iter().map(|o| (o.left_mm, o.left_mm + o.width_mm, &o.id)).collect();
            holes.sort_by(|a, b| a.0.total_cmp(&b.0));
            let mut solid = Vec::new();
            let mut from = 0.0;
            for &(a, b, id) in &holes {
                solid.push((from, a));
                from = b;
                self.polygon(&mut openings, &body.outline(a, b));
                let at = view.px(body.middle((a + b) / 2.0));
                labels.push(Label { of: at, at, along, text: id.clone(), colour: OPENING, long: f64::MAX });
            }
            solid.push((from, body.length));
            if let Some(side) = wall.outside.filter(|_| wall.external != Some(false)) {
                let face = usize::from(side == Side::Left);
                let [a, b] = [0, 1].map(|end| view.px(body.point(body.cuts[end][face], body.offs[face])));
                if let Some((a, b)) = view.clip(a, b) {
                    street.move_to(a[0] as f32, a[1] as f32);
                    street.line_to(b[0] as f32, b[1] as f32);
                }
            }
            for &(a, b) in solid.iter().filter(|s| s.1 - s.0 > 0.01) {
                self.polygon(&mut bodies, &body.outline(a, b));
            }
            // The wall number goes to the longest solid piece that is seen.
            let pieces = solid.iter().map(|&(a, b)| [view.px(body.middle(a)), view.px(body.middle(b))]);
            let seen = pieces.filter_map(|[a, b]| view.clip(a, b)).max_by(|(a, b), (c, d)| (b[0] - a[0]).hypot(b[1] - a[1]).total_cmp(&(d[0] - c[0]).hypot(d[1] - c[1])));
            if let Some((a, b)) = seen {
                let at = [(a[0] + b[0]) / 2.0, (a[1] + b[1]) / 2.0];
                labels.push(Label { of: at, at, along, text: wall.id.clone(), colour: WALL, long: (b[0] - a[0]).hypot(b[1] - a[1]) });
            }
            // A little inside the wall, so that walls starting at one corner keep their own dots.
            let inside = view.px(body.middle((body.length / 2.0).min(7.0 / view.scale)));
            dots.push(inside);
        }
        let bodies = bodies.finish();
        self.fill(bodies, WALL, 90);
        let mut columns = PathBuilder::new();
        for column in &reading.columns {
            self.polygon(&mut columns, &column.outline());
            let at = view.px(column.at_mm);
            labels.push(Label { of: at, at, along: [1.0, 0.0], text: column.id.clone(), colour: COLUMN, long: column.size_mm[0].max(column.size_mm[1]) * view.scale });
        }
        self.fill(columns.finish(), COLUMN, 150);
        if let Some(path) = openings.finish() {
            self.fill(Some(path.clone()), OPENING, 90);
            self.pixmap.stroke_path(&path, &paint(OPENING, 255), &Stroke { width: 1.5, ..Stroke::default() }, Transform::identity(), None);
        }
        self.stroke(street, WALL, 3.0);
        for dot in dots {
            if view.sees(&[dot], 5.0) {
                self.circle(dot, 3.5, WALL, None);
            }
        }

        let mut nowhere = Vec::new();
        for (i, u) in reading.unclear.iter().enumerate() {
            if u.at_mm.is_empty() {
                nowhere.push(format!("{} — {}", i + 1, u.what));
            }
            for at in u.at_mm.iter().map(|&p| view.px(p)).filter(|&at| view.sees(&[at], size)) {
                self.circle(at, size * 0.7, UNCLEAR, Some(2.5));
                labels.push(Label { of: at, at: [at[0] + size, at[1] - size], along: [1.0, 0.0], text: (i + 1).to_string(), colour: UNCLEAR, long: f64::MAX });
            }
        }
        notes.extend(self.labels(&labels, size));

        if !thin.is_empty() {
            notes.push(format!("The thickness is not known, these walls are shown as a line: {}.", thin.join(", ")));
        }
        if !guessed.is_empty() {
            notes.push(format!("The outer side is not known, the body of an asymmetric wall is shown with its line in the middle: {}.", guessed.join(", ")));
        }
        if !nowhere.is_empty() {
            notes.push(format!("Unclear, without a place on the plan: {}.", nowhere.join("; ")));
        }
    }

    /// Numbers on white plates, moved along and across until they do not cover one another. One that had to go away from
    /// its place is tied to it by a line. Returns what is not shown, in words.
    fn labels(&mut self, labels: &[Label], size: f64) -> Option<String> {
        let font = self.font.take()?;
        let view = self.view;
        let mut taken: Vec<[f64; 4]> = Vec::new();
        let near = || labels.iter().filter(|l| view.sees(&[l.at], 0.0));
        let all = near().count();
        let seen = || near().filter(|l| all <= CROWDED || l.long >= font.width(&l.text, size) + 6.0);
        for label in seen() {
            let (w, h) = (font.width(&label.text, size) + 6.0, size + 2.0);
            let across = [-label.along[1], label.along[0]];
            // A plate is wide and low, so along a wall that goes up the step is a small one.
            let step = |way: [f64; 2]| way[0].abs() * w + way[1].abs() * h;
            let (far, aside) = (step(label.along), step(across));
            let place = |along: f64, side: f64| {
                let c = [0, 1].map(|k| label.at[k] + label.along[k] * along * far + across[k] * side * aside);
                [c[0] - w / 2.0, c[1] - h / 2.0, c[0] + w / 2.0, c[1] + h / 2.0]
            };
            let free = |r: &[f64; 4]| taken.iter().all(|t| r[0] >= t[2] || t[0] >= r[2] || r[1] >= t[3] || t[1] >= r[3]);
            let tries = [(0.0, 0.0), (1.1, 0.0), (-1.1, 0.0), (0.0, 1.1), (0.0, -1.1), (2.2, 0.0), (-2.2, 0.0), (1.1, 1.1), (-1.1, -1.1), (0.0, 2.2), (0.0, -2.2)];
            taken.push(tries.iter().map(|&(a, s)| place(a, s)).find(free).unwrap_or_else(|| place(0.0, 0.0)));
        }
        for (label, r) in seen().zip(&taken) {
            let away = |k: usize| label.of[k] < r[k] - size || label.of[k] > r[k + 2] + size;
            if away(0) || away(1) {
                let mut line = PathBuilder::new();
                line.move_to(label.of[0] as f32, label.of[1] as f32);
                line.line_to(((r[0] + r[2]) / 2.0) as f32, ((r[1] + r[3]) / 2.0) as f32);
                self.stroke(line, label.colour, 1.0);
            }
        }
        for (label, r) in seen().zip(&taken) {
            let Some(plate) = tiny_skia::Rect::from_ltrb(r[0] as f32, r[1] as f32, r[2] as f32, r[3] as f32) else { continue };
            let plate = PathBuilder::from_rect(plate);
            self.fill(Some(plate.clone()), [255, 255, 255], 225);
            self.pixmap.stroke_path(&plate, &paint(label.colour, 255), &Stroke::default(), Transform::identity(), None);
            let baseline = (r[1] + r[3]) / 2.0 + font.cap * size / 2.0;
            let path = font.path(&label.text, size, [r[0] + 3.0, baseline], [1.0, 0.0]);
            self.fill(path, label.colour, 255);
        }
        let left = all - seen().count();
        self.font = Some(font);
        (left > 0).then(|| format!("It is crowded: the numbers of the shortest walls and columns are left out, {left} of them. They are visible on a larger view of a part of the plan."))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn drawing(name: &str) -> std::path::PathBuf {
        Path::new(env!("CARGO_MANIFEST_DIR")).join("../../testbed/drawings").join(name)
    }

    /// A file for one test, removed after it.
    struct Temp(std::path::PathBuf);

    impl AsRef<Path> for Temp {
        fn as_ref(&self) -> &Path {
            &self.0
        }
    }

    impl Drop for Temp {
        fn drop(&mut self) {
            let _ = std::fs::remove_file(&self.0);
        }
    }

    fn saved(name: &str, text: &str) -> Temp {
        let file = std::env::temp_dir().join(format!("archi_picture_{name}_{}.dxf", std::process::id()));
        std::fs::write(&file, text).unwrap();
        Temp(file)
    }

    /// A DXF in millimetres from its entities, each written as "code value" pairs separated by `|`.
    fn made(name: &str, entities: &[&str]) -> Temp {
        let body: String = entities.iter().flat_map(|e| e.split('|')).map(|p| p.replacen(' ', "\n", 1) + "\n").collect();
        let text = format!("0\nSECTION\n2\nHEADER\n9\n$INSUNITS\n70\n4\n0\nENDSEC\n0\nSECTION\n2\nENTITIES\n{body}0\nENDSEC\n0\nEOF\n");
        saved(name, &text)
    }

    fn pixels(picture: &Picture) -> Pixmap {
        Pixmap::decode_png(&picture.png).unwrap()
    }

    /// The colour at a point of the drawing.
    fn at(picture: &Picture, map: &Pixmap, mm: [f64; 2]) -> [u8; 3] {
        let x = (mm[0] - picture.area_mm.min_mm[0]) / picture.mm_per_px;
        let y = (picture.area_mm.max_mm[1] - mm[1]) / picture.mm_per_px;
        let p = map.pixel(x as u32, y as u32).unwrap();
        [p.red(), p.green(), p.blue()]
    }

    /// Is there anything but white within two pixels of the point?
    fn inked(picture: &Picture, map: &Pixmap, mm: [f64; 2]) -> bool {
        let step = picture.mm_per_px;
        (-2..=2).any(|i| (-2..=2).any(|j| at(picture, map, [mm[0] + f64::from(i) * step, mm[1] + f64::from(j) * step]) != [255; 3]))
    }

    fn square(x: f64, y: f64) -> Option<Extents> {
        Some(Extents { min_mm: [0.0, 0.0], max_mm: [x, y] })
    }

    #[test]
    fn size_and_proportions_follow_the_area() {
        let file = made("size", &["0 LINE|8 a|10 0|20 0|11 1000|21 0"]);
        let asked = |area| picture(&file, &PictureRequest { area_mm: area, width_px: 400, ..PictureRequest::default() }).unwrap();
        let wide = asked(square(2000.0, 1000.0));
        assert_eq!((wide.width_px, wide.height_px, wide.mm_per_px), (400, 200, 5.0));
        let tall = asked(square(100.0, 1000.0));
        assert_eq!((tall.width_px, tall.height_px), (400, 800), "no more than twice the width");
        assert_eq!(tall.area_mm, Extents { min_mm: [-200.0, 0.0], max_mm: [300.0, 1000.0] });
        let map = pixels(&wide);
        assert_eq!((map.width(), map.height()), (400, 200));
        let flat = asked(None);
        assert!(flat.height_px >= 100 && flat.area_mm.min_mm[0] < 0.0 && flat.area_mm.max_mm[0] > 1000.0, "{flat:?}");
    }

    #[test]
    fn a_line_has_the_colour_of_its_layer_where_it_is() {
        // Pixel centres are at 5 mm, 15 mm and so on, so the lines go through them.
        let file = made("colour", &["0 LINE|8 a|10 0|20 205|11 4000|21 205", "0 LINE|8 b|10 0|20 1505|11 4000|21 1505"]);
        let request = PictureRequest { area_mm: square(4000.0, 2000.0), width_px: 400, ..PictureRequest::default() };
        let both = picture(&file, &request).unwrap();
        let map = pixels(&both);
        assert_eq!(both.colours.iter().map(|c| (c.layer.as_str(), c.colour.as_str())).collect::<Vec<_>>(), [("a", "#191919"), ("b", "#007d3c")]);
        for (mm, colour) in [([1000.0, 205.0], LAYERS[0]), ([1000.0, 1505.0], LAYERS[1]), ([1000.0, 800.0], [255; 3])] {
            let got = at(&both, &map, mm);
            assert!((0..3).all(|k| got[k].abs_diff(colour[k]) < 40), "{mm:?}: {got:?}");
        }
        let only = picture(&file, &PictureRequest { layers: vec!["B".into()], ..request }).unwrap();
        assert_eq!(only.colours, [LayerColour { layer: "b".into(), colour: "#007d3c".into() }], "the colour does not depend on the choice");
        assert_eq!(at(&only, &pixels(&only), [1000.0, 205.0]), [255; 3]);
    }

    #[test]
    fn curves_of_every_kind_are_drawn() {
        let file = made(
            "curves",
            &[
                "0 ARC|8 a|10 1000|20 1000|40 500|50 0|51 90",
                "0 CIRCLE|8 a|10 3000|20 1000|40 500",
                "0 ELLIPSE|8 a|10 5000|20 1000|11 600|21 0|40 0.5|41 0|42 6.283185307",
                // A quadratic Bezier curve written as a spline: its top is at y = 1000.
                "0 SPLINE|8 a|71 2|40 0|40 0|40 0|40 1|40 1|40 1|10 6500|20 500|10 7000|20 1500|10 7500|20 500",
                // A half circle of a polyline side bulging downwards.
                "0 LWPOLYLINE|8 a|90 2|70 0|10 8000|20 1000|42 1|10 9000|20 1000",
            ],
        );
        let seen = picture(&file, &PictureRequest { area_mm: square(10000.0, 2000.0), width_px: 1000, ..PictureRequest::default() }).unwrap();
        let map = pixels(&seen);
        let d = 500.0 / 2f64.sqrt();
        for on in [[1000.0 + d, 1000.0 + d], [3000.0 - d, 1000.0 - d], [3000.0 - d, 1000.0 + d], [5000.0, 1300.0], [4400.0, 1000.0], [7000.0, 1000.0], [8500.0, 500.0]] {
            assert!(inked(&seen, &map, on), "nothing at {on:?}");
        }
        for off in [[1000.0 - d, 1000.0 - d], [3000.0, 1000.0], [8500.0, 1500.0], [8500.0, 1000.0]] {
            assert!(!inked(&seen, &map, off), "something at {off:?}");
        }
        assert!(seen.notes.is_empty(), "{:?}", seen.notes);
    }

    #[test]
    fn dimension_blocks_are_drawn_and_do_not_change_the_reading() {
        let text = std::fs::read_to_string(drawing("wall.dxf")).unwrap().replace("\r\n", "\n");
        let block = "0\nSECTION\n2\nBLOCKS\n0\nBLOCK\n2\n*D1\n10\n0\n20\n0\n0\nLINE\n8\n0\n10\n0\n20\n900\n11\n6000\n21\n900\n0\nENDBLK\n0\nENDSEC\n";
        let text = text.replacen("0\nSECTION\n2\nENTITIES\n", &format!("{block}0\nSECTION\n2\nENTITIES\n"), 1).replace("0\nDIMENSION\n", "0\nDIMENSION\n2\n*D1\n");
        let file = saved("dim", &text);
        let walls = Request { wall_layers: vec!["Walls".into()], ..Request::default() };
        let seen = picture(&file, &PictureRequest { walls: Some(walls.clone()), ..PictureRequest::default() }).unwrap();
        assert!(inked(&seen, &pixels(&seen), [3000.0, 900.0]), "the dimension line");
        assert!(seen.notes.is_empty(), "{:?}", seen.notes);
        assert_eq!(crate::read_walls(&file, &walls).unwrap().texts, crate::read_walls(drawing("wall.dxf"), &walls).unwrap().texts);
        let read = |file: &Path| crate::overview(file, &crate::Scope::default()).unwrap();
        assert_eq!(read(file.as_ref()), read(&drawing("wall.dxf")));
    }

    #[test]
    fn walls_cover_what_the_model_says() {
        let walls = Request { wall_layers: vec!["Walls".into()], opening_layers: vec!["Windows".into()], ..Request::default() };
        let seen = picture(drawing("wall.dxf"), &PictureRequest { walls: Some(walls), width_px: 800, ..PictureRequest::default() }).unwrap();
        assert_eq!((seen.walls, seen.unclear.len()), (1, 0));
        let map = pixels(&seen);
        let tinted = |mm, colour: [u8; 3]| {
            let got = at(&seen, &map, mm);
            let mixed = colour.map(|c| (255.0 - (255.0 - f64::from(c)) * 90.0 / 255.0) as u8);
            assert!((0..3).all(|k| got[k].abs_diff(mixed[k]) < 6), "{mm:?}: {got:?}, expected {mixed:?}");
        };
        // The wall lies between y = 0 and y = -200 and has its opening at x 2000..3500.
        for mm in [[1000.0, -40.0], [1000.0, -180.0], [5000.0, -100.0]] {
            tinted(mm, WALL);
        }
        tinted([2300.0, -40.0], OPENING);
        assert_eq!(at(&seen, &map, [1000.0, 80.0]), [255; 3]);
        assert_eq!(at(&seen, &map, [1000.0, -280.0]), [255; 3]);
    }

    #[test]
    fn the_side_of_the_street_has_a_thick_line() {
        let walls = Request { wall_layers: vec!["Walls".into()], opening_layers: ["Windows", "Doors", "Openings"].map(Into::into).into(), ..Request::default() };
        let seen = picture(drawing("plan.dxf"), &PictureRequest { walls: Some(walls), ..PictureRequest::default() }).unwrap();
        let map = pixels(&seen);
        let blue = |mm| (0..3).all(|k| at(&seen, &map, mm)[k].abs_diff(WALL[k]) < 10);
        for street in [[4000.0, 0.0], [0.0, 1000.0], [8000.0, 2500.0], [4000.0, 5000.0]] {
            assert!(blue(street), "{street:?}");
        }
        for inside in [[4000.0, 300.0], [300.0, 1000.0], [7700.0, 2500.0], [4000.0, 4700.0], [5000.0, 3500.0], [5120.0, 3500.0]] {
            assert!(!blue(inside), "{inside:?}");
        }
    }

    #[test]
    fn a_wall_that_is_seen_has_its_number() {
        // The longest piece of the lower wall is right of the window; only the piece left of it is in the picture.
        let walls = Request { wall_layers: vec!["Walls".into()], opening_layers: vec!["Windows".into()], ..Request::default() };
        let zoom = Extents { min_mm: [400.0, -300.0], max_mm: [1500.0, 500.0] };
        let plate = |names: bool| {
            let fonts: &[&str] = if names { &FONTS } else { &["no/such/font.ttf"] };
            let request = PictureRequest { walls: Some(walls.clone()), layers: vec!["Windows".into()], area_mm: Some(zoom), width_px: 1100, ..PictureRequest::default() };
            let seen = render(&drawing("plan.dxf"), &request, fonts).unwrap();
            let map = pixels(&seen);
            (900..1000).any(|x| at(&seen, &map, [f64::from(x), 150.0]).iter().all(|c| *c > 240))
        };
        assert!(plate(true) && !plate(false), "the number stands in the middle of what is seen");
    }

    #[test]
    fn corners_are_joined_at_any_angle() {
        for (name, corners) in [("plan.dxf", vec![[20.0, 20.0], [7980.0, 4980.0]]), ("triangle.dxf", vec![[60.0, 20.0], [3000.0, 5160.0]])] {
            let walls = Request { wall_layers: vec!["Walls".into()], ..Request::default() };
            let seen = picture(drawing(name), &PictureRequest { walls: Some(walls), ..PictureRequest::default() }).unwrap();
            let map = pixels(&seen);
            for corner in corners {
                let got = at(&seen, &map, corner);
                assert!(got[2] > got[0].saturating_add(40), "{name} {corner:?}: {got:?}");
            }
        }
    }

    #[test]
    fn unclear_places_are_ringed_in_red() {
        let walls = Request { wall_layers: vec!["Walls".into()], ..Request::default() };
        let seen = picture(drawing("single_line.dxf"), &PictureRequest { walls: Some(walls), ..PictureRequest::default() }).unwrap();
        assert_eq!((seen.walls, seen.unclear.len()), (0, 1));
        let map = pixels(&seen);
        let at_mm = seen.unclear[0].at_mm[0];
        let radius = 1600.0 / 100.0 * 0.7 * seen.mm_per_px;
        let got = at(&seen, &map, [at_mm[0] - radius, at_mm[1]]);
        assert!(got[0] > 180 && got[1] < 90, "{got:?}");
    }

    #[test]
    fn what_cannot_be_asked_is_refused() {
        let ask = |request: PictureRequest| picture(drawing("wall.dxf"), &request).unwrap_err().message;
        assert_eq!(ask(PictureRequest { layers: vec!["No such".into()], ..PictureRequest::default() }), "The file has no layer 'No such'.");
        for width_px in [0, 199, 4001] {
            assert!(ask(PictureRequest { width_px, ..PictureRequest::default() }).contains("width"));
        }
        for area in [square(0.0, 100.0), square(f64::NAN, 100.0), square(1e300, 100.0)] {
            assert!(ask(PictureRequest { area_mm: area, ..PictureRequest::default() }).contains("area"));
        }
    }

    #[test]
    fn without_a_font_the_picture_has_no_texts_and_says_so() {
        let walls = Request { wall_layers: vec!["Walls".into()], ..Request::default() };
        let seen = render(&drawing("plan.dxf"), &PictureRequest { walls: Some(walls), ..PictureRequest::default() }, &["no/such/font.ttf"]).unwrap();
        assert!(seen.notes.iter().any(|n| n.contains("font")), "{:?}", seen.notes);
        assert_eq!(seen.walls, 5);
    }

    #[test]
    fn far_and_huge_geometry_does_no_harm() {
        let file = made("far", &["0 LINE|8 a|10 -900000000000|20 -900000000000|11 900000000000|21 900000000000", "0 CIRCLE|8 a|10 0|20 0|40 800000000000", "0 TEXT|8 a|10 500|20 500|40 900000000|1 huge", "0 SPLINE|8 a|71 3|10 1|20 1|10 2|20 2"]);
        let seen = picture(&file, &PictureRequest { area_mm: square(1000.0, 1000.0), width_px: 200, ..PictureRequest::default() }).unwrap();
        assert!(inked(&seen, &pixels(&seen), [200.0, 200.0]));
        assert!(seen.notes.iter().any(|n| n.contains("spline")) && seen.notes.iter().any(|n| n.contains("too large")), "{:?}", seen.notes);
    }

    #[test]
    #[ignore = "timing, run in release"]
    fn a_hundred_thousand_segments() {
        let lines: Vec<String> = (0..100_000).map(|i| {
            let (x, y) = (f64::from(i % 400) * 100.0, f64::from(i / 400) * 120.0);
            format!("0 LINE|8 l{}|10 {x}|20 {y}|11 {}|21 {}", i % 8, x + 90.0, y + f64::from(i % 7) * 15.0)
        }).collect();
        let file = made("big", &lines.iter().map(String::as_str).collect::<Vec<_>>());
        for width_px in [1600, 4000] {
            let start = std::time::Instant::now();
            let seen = picture(&file, &PictureRequest { width_px, ..PictureRequest::default() }).unwrap();
            println!("{width_px} px: {:?}, {} bytes, {}x{}", start.elapsed(), seen.png.len(), seen.width_px, seen.height_px);
            pixels(&seen);
        }
    }
}
