//! The model space as flat geometry in millimetres, with blocks expanded.

use std::collections::{BTreeMap, BTreeSet};

use crate::art::{self, Art, Frame, Written};
use crate::chains::Span;
use crate::dxf::FROZEN_HERE;
use crate::file::{Document, Entity, LIMIT, Sheet, damaged, layer_of as named_layer};
use crate::objects::{self, Dimension, Object, Shape};
use crate::{Extents, LayerInfo, ReadError, TextItem, hatch, mline, round, strokes, text};

const MAX_DEPTH: usize = 16;
const MAX_ITEMS: usize = 1_000_000;
const SPOILT_NAMED: usize = 5;
/// A smaller circle is neither a wall nor a column: it is a pipe, a post or a sign.
const PIPE_MM: f64 = 250.0;
pub const PIPE: &str = "circle";

pub struct Segment {
    pub a: [f64; 2],
    pub b: [f64; 2],
    pub layer: String,
    /// Name of the outermost block it came from.
    pub block: Option<String>,
    /// A side of a hatched area rather than a drawn line.
    pub hatch: bool,
}

/// A hatched body on one of the layers whose hatches were asked for.
#[derive(Clone)]
pub struct Area {
    pub how: Hatched,
    pub loops: Vec<Vec<[f64; 2]>>,
    /// For a hatch drawn by its strokes: on how many lines of each layer, in lower case, they end.
    pub bounds: BTreeMap<String, usize>,
}

/// Loops of one hatch that are this close to one another are one body.
const TOUCHING_MM: f64 = 2.0;

/// How many sides of the loop are to the right of the point.
fn crossed(l: &[[f64; 2]], p: [f64; 2]) -> usize {
    let is_crossed = |i: &usize| {
        let (a, b) = (l[*i], l[(i + 1) % l.len()]);
        (a[1] > p[1]) != (b[1] > p[1]) && p[0] < a[0] + (p[1] - a[1]) / (b[1] - a[1]) * (b[0] - a[0])
    };
    (0..l.len()).filter(is_crossed).count()
}

impl Area {
    /// Its border as lines.
    pub fn sides(&self) -> Vec<Segment> {
        let sides = self.loops.iter().flat_map(|l| (0..l.len()).map(|i| [l[i], l[(i + 1) % l.len()]]));
        self.border(sides).into_iter().map(|[a, b]| Segment { a, b, layer: self.how.layer.clone(), block: None, hatch: true }).collect()
    }

    /// What of its sides is its border. An axis that crosses a wall parts what is hatched at once into several loops, and
    /// the common side of two of them lies inside the body.
    fn border(&self, sides: impl Iterator<Item = [[f64; 2]; 2]>) -> Vec<[[f64; 2]; 2]> {
        let boxes: Vec<Option<Extents>> = self.loops.iter().map(|l| Extents::of(l.iter().copied())).collect();
        let mut out = Vec::new();
        for [a, b] in sides {
            let meets = |o: &Extents| (0..2).all(|k| o.min_mm[k] <= a[k].max(b[k]) + TOUCHING_MM && o.max_mm[k] >= a[k].min(b[k]) - TOUCHING_MM);
            let near: Vec<&Vec<[f64; 2]>> = self.loops.iter().zip(&boxes).filter(|(_, o)| o.as_ref().is_some_and(meets)).map(|(l, _)| l).collect();
            let long = (b[0] - a[0]).hypot(b[1] - a[1]);
            if near.len() < 2 || long <= TOUCHING_MM {
                out.push([a, b]);
                continue;
            }
            let u = [0, 1].map(|k| (b[k] - a[k]) / long);
            let point = |t: f64, off: f64| [a[0] + u[0] * t - u[1] * off, a[1] + u[1] * t + u[0] * off];
            // Where corners of the loops lie on this side.
            let on = |p: &[f64; 2]| {
                let d = [p[0] - a[0], p[1] - a[1]];
                ((d[1] * u[0] - d[0] * u[1]).abs() <= TOUCHING_MM).then_some(d[0] * u[0] + d[1] * u[1])
            };
            let mut cuts: Vec<f64> = near.iter().copied().flatten().filter_map(on).filter(|t| *t > 0.0 && *t < long).chain([0.0, long]).collect();
            cuts.sort_by(f64::total_cmp);
            let is_hatched = |p: [f64; 2]| near.iter().map(|l| crossed(l, p)).sum::<usize>() % 2 == 1;
            let mut parts: Vec<(f64, f64)> = Vec::new();
            for w in cuts.windows(2) {
                let middle = (w[0] + w[1]) / 2.0;
                match parts.last_mut() {
                    _ if is_hatched(point(middle, TOUCHING_MM)) && is_hatched(point(middle, -TOUCHING_MM)) => {}
                    Some(last) if last.1 == w[0] => last.1 = w[1],
                    _ => parts.push((w[0], w[1])),
                }
            }
            out.extend(parts.into_iter().filter(|p| p.1 - p.0 > TOUCHING_MM).map(|(from, to)| [point(from, 0.0), point(to, 0.0)]));
        }
        out
    }

    pub fn has(&self, p: [f64; 2]) -> bool {
        self.loops.iter().map(|l| crossed(l, p)).sum::<usize>() % 2 == 1
    }

    pub fn mm2(&self) -> f64 {
        objects::area(&self.loops)
    }

    /// How wide it is, when it is much longer than that.
    pub fn width_mm(&self) -> f64 {
        let around: f64 = self.loops.iter().flat_map(|l| (0..l.len()).map(|i| (l[i], l[(i + 1) % l.len()]))).map(|(a, b)| (a[0] - b[0]).hypot(a[1] - b[1])).sum();
        2.0 * self.mm2() / around.max(1.0)
    }
}

#[derive(Clone, Debug, PartialEq, Eq, PartialOrd, Ord)]
pub struct Hatched {
    pub layer: String,
    pub pattern: String,
}

/// Geometry that walls are not built from: curves and unsupported objects.
pub struct Other {
    pub at: [f64; 2],
    pub layer: String,
    pub what: String,
    pub block: Option<String>,
}

pub struct Insert {
    pub at: [f64; 2],
    pub layer: String,
    pub name: String,
}

pub struct Note {
    pub item: TextItem,
    pub height_mm: f64,
    pub frame: Frame,
    /// Lines of a text that has several, from the top.
    pub lines: Vec<String>,
}

/// A line from the words to what they are about.
pub struct Leader {
    pub layer: String,
    /// From the arrow to the words.
    pub points: Vec<[f64; 2]>,
}

#[derive(Clone, Copy)]
pub struct Swing {
    pub centre: [f64; 2],
    pub radius: f64,
    pub ends: [[f64; 2]; 2],
}

#[derive(Default)]
pub struct Scene {
    pub segments: Vec<Segment>,
    pub others: Vec<Other>,
    pub inserts: Vec<Insert>,
    pub notes: Vec<Note>,
    pub leaders: Vec<Leader>,
    /// The boxes of what stands in the model itself; a block is one object.
    pub objects: Vec<Extents>,
    /// Lower-case names of the layers that a person does not see.
    pub hidden: BTreeSet<String>,
    /// What was not read at all, in words.
    pub remarks: Vec<String>,
    /// Objects left out for their impossible numbers, by layer.
    spoilt: BTreeMap<String, usize>,
    /// Hatched and filled areas by layer and pattern.
    hatched: BTreeMap<String, BTreeMap<String, usize>>,
    pub areas: Vec<Area>,
    /// The boxes of the hatches that are not outlined, with their layers: told only when some are.
    pub fills: Vec<(String, Extents)>,
    /// Middles and radii of the circles, with their layers.
    pub circles: Vec<([f64; 2], f64, String)>,
    /// Arcs of about a quarter of a circle, as doors swing: the middle, the radius and both ends.
    pub swings: Vec<Swing>,
    /// Linear dimensions with their layers.
    pub dimensions: Vec<(String, Dimension)>,
    /// The line of each of them, when the file keeps it.
    pub dimension_lines: Vec<Option<Span>>,
    /// What is on the layers whose objects were asked for exactly.
    pub exact: Vec<Object>,
    /// Millimetres in a unit of the model or of the sheet that was looked at.
    pub unit: f64,
    points: Vec<[f64; 2]>,
}

impl Scene {
    pub fn is_hidden(&self, layer: &str) -> bool {
        !self.hidden.is_empty() && self.hidden.contains(&layer.to_lowercase())
    }

    /// Texts that a person sees.
    pub fn texts(&self) -> Vec<TextItem> {
        let told = |t: &TextItem| TextItem { at_mm: t.at_mm.map(round), ..t.clone() };
        let mut out: Vec<TextItem> = self.notes.iter().map(|n| &n.item).filter(|t| !self.is_hidden(&t.layer)).map(told).collect();
        out.sort_by(|a, b| a.at_mm[0].total_cmp(&b.at_mm[0]).then(a.at_mm[1].total_cmp(&b.at_mm[1])).then_with(|| a.text.cmp(&b.text)));
        out
    }

    pub fn layers<'n>(&self, table: impl IntoIterator<Item = &'n str>) -> Vec<LayerInfo> {
        let mut map: BTreeMap<String, LayerInfo> = BTreeMap::new();
        fn entry<'a>(map: &'a mut BTreeMap<String, LayerInfo>, name: &str) -> &'a mut LayerInfo {
            map.entry(name.to_lowercase()).or_insert_with(|| LayerInfo { name: name.to_owned(), ..LayerInfo::default() })
        }
        for name in table {
            entry(&mut map, name);
        }
        for s in self.segments.iter().filter(|s| !s.hatch) {
            entry(&mut map, &s.layer).lines += 1;
        }
        for (layer, patterns) in &self.hatched {
            let layer = entry(&mut map, layer);
            layer.hatches = patterns.values().sum();
            layer.patterns = patterns.clone();
        }
        for t in &self.notes {
            entry(&mut map, &t.item.layer).texts += 1;
        }
        for i in &self.inserts {
            entry(&mut map, &i.layer).blocks += 1;
        }
        for o in &self.others {
            entry(&mut map, &o.layer);
        }
        for name in &self.hidden {
            if let Some(layer) = map.get_mut(name) {
                layer.hidden = true;
            }
        }
        map.into_values().collect()
    }

    pub fn extents(&self) -> Option<Extents> {
        Extents::of(self.points.iter().copied())
    }

    /// Hatches that are drawn by their strokes become hatched areas.
    fn gather(&mut self) {
        let strokes::Found { areas, is_stroke } = strokes::find(&self.segments, &|layer| self.is_hidden(layer));
        let mut is_stroke = is_stroke.into_iter();
        self.segments.retain(|_| is_stroke.next() != Some(true));
        for area in areas {
            let Hatched { layer, pattern } = area.how.clone();
            *self.hatched.entry(layer).or_default().entry(pattern).or_default() += 1;
            self.areas.push(area);
        }
    }

    fn size(&self) -> usize {
        self.segments.len() + self.notes.len() + self.inserts.len() + self.others.len() + self.leaders.len()
    }
}

/// x' = m * x + d
#[derive(Clone, Copy)]
pub struct Place {
    m: [[f64; 2]; 2],
    d: [f64; 2],
}

impl Place {
    pub fn scaled(k: f64) -> Self {
        Place { m: [[k, 0.0], [0.0, k]], d: [0.0; 2] }
    }

    fn turned_over(flip: f64) -> Self {
        Place { m: [[flip, 0.0], [0.0, 1.0]], d: [0.0; 2] }
    }

    fn determinant(&self) -> f64 {
        self.m[0][0] * self.m[1][1] - self.m[0][1] * self.m[1][0]
    }

    /// How many times lengths grow.
    pub fn growth(&self) -> f64 {
        self.determinant().abs().sqrt()
    }

    pub fn is_mirrored(&self) -> bool {
        self.determinant() < 0.0
    }

    /// Circles stay circles.
    pub fn is_even(&self) -> bool {
        let (x, y) = (self.vector([1.0, 0.0]), self.vector([0.0, 1.0]));
        let (a, b) = (x[0].hypot(x[1]), y[0].hypot(y[1]));
        (a - b).abs() <= 1e-6 * a.max(b) && (x[0] * y[0] + x[1] * y[1]).abs() <= 1e-6 * a * b
    }

    pub fn point(&self, p: [f64; 2]) -> [f64; 2] {
        let v = self.vector(p);
        [v[0] + self.d[0], v[1] + self.d[1]]
    }

    pub fn vector(&self, v: [f64; 2]) -> [f64; 2] {
        [0, 1].map(|k| self.m[k][0] * v[0] + self.m[k][1] * v[1])
    }

    fn then(&self, inner: Place) -> Place {
        let cell = |r: usize, c: usize| self.m[r][0] * inner.m[0][c] + self.m[r][1] * inner.m[1][c];
        Place { m: [[cell(0, 0), cell(0, 1)], [cell(1, 0), cell(1, 1)]], d: self.point(inner.d) }
    }
}

/// What to take from the drawing.
#[derive(Default)]
pub struct Look<'a> {
    /// Millimetres in a unit of the model.
    pub mm: f64,
    /// This sheet with its windows, in millimetres of paper, instead of the model.
    pub sheet: Option<&'a Sheet>,
    /// Only what touches this part of the model.
    pub area: Option<Extents>,
    /// Layers whose hatched areas are outlined by lines.
    pub outlined: &'a [String],
    /// Layers whose objects are told exactly, whatever the area.
    pub wanted: &'a [String],
    /// Blocks on these layers whose parts are told instead of the block itself.
    pub opened: &'a [String],
    /// A sheet without what is seen through its windows: the model itself tells that better.
    pub alone: bool,
    /// Also everything that a picture needs and a reading does not.
    pub art: bool,
    /// Hatches drawn by their strokes one by one are told as hatches.
    pub strokes: bool,
}

#[derive(Clone, Copy)]
enum Limit {
    None,
    /// Whole lines that touch it.
    Touch(Extents),
    /// What is outside is cut off.
    Cut(Extents),
}

struct Walk<'a> {
    document: &'a Document,
    mm: f64,
    limit: Limit,
    outlined: BTreeSet<String>,
    wanted: BTreeSet<String>,
    opened: BTreeSet<String>,
    /// Objects of the wanted layers in a block that is told as one object.
    inside: Option<usize>,
    scene: Scene,
    /// Collected only for drawing a picture.
    art: Option<Art>,
    /// Inside a dimension block: seen on the picture, invisible to the readings.
    ghost: bool,
    frozen: BTreeSet<String>,
    /// Frozen only in the window of the sheet that is being looked through.
    frozen_here: BTreeSet<String>,
}

/// The model or a sheet; the second part is there when it was asked for.
pub fn build(document: &Document, look: &Look) -> Result<(Scene, Art), ReadError> {
    let lower = |names: &[String]| names.iter().map(|n| n.to_lowercase()).collect();
    let mut walk = Walk {
        document,
        mm: look.mm,
        limit: look.area.map_or(Limit::None, Limit::Touch),
        outlined: lower(look.outlined),
        wanted: lower(look.wanted),
        opened: lower(look.opened),
        inside: None,
        scene: Scene { hidden: document.hidden(), unit: look.sheet.map_or(look.mm, |s| s.mm), ..Scene::default() },
        art: look.art.then(Art::default),
        ghost: false,
        frozen: document.frozen(),
        frozen_here: BTreeSet::new(),
    };
    // The pages of a printed file that lie where one looks.
    let is_seen = |page: &Sheet| {
        let there = page.in_model().map(|e| Extents { min_mm: e.min_mm.map(|v| v * look.mm), max_mm: e.max_mm.map(|v| v * look.mm) });
        there.is_some_and(|there| look.area.is_none_or(|area| (0..2).all(|k| area.min_mm[k] <= there.max_mm[k] && area.max_mm[k] >= there.min_mm[k])))
    };
    let mut left_out = 0;
    match look.sheet {
        Some(sheet) => {
            for e in &sheet.entities {
                match e.kind.as_str() {
                    "VIEWPORT" if look.alone => {}
                    "VIEWPORT" => walk.window(e, sheet.mm)?,
                    _ => walk.entity(e, Place::scaled(sheet.mm), None, None, 0)?,
                }
            }
        }
        None => {
            for page in document.sheets.iter().filter(|s| is_seen(s)) {
                let Some(laid) = &page.laid else { continue };
                // A long album is still told by the pages that fit.
                if walk.scene.size() + page.entities.len() > MAX_ITEMS {
                    left_out += 1;
                    continue;
                }
                let place = Place { d: [laid.left * look.mm, 0.0], ..Place::scaled(laid.scale * look.mm) };
                page.entities.iter().try_for_each(|e| walk.own(e, place))?;
            }
            document.entities.iter().try_for_each(|e| walk.own(e, Place::scaled(look.mm)))?;
        }
    }
    let mut scene = walk.scene;
    if look.strokes {
        scene.gather();
    }
    scene.remarks = document.remarks(|page| look.sheet.map_or_else(|| is_seen(page), |only| std::ptr::eq(only, page)));
    if left_out > 0 {
        scene.remarks.push(format!("there are too many objects for one look at the whole model, pages left out: {left_out}. Each of them can be read on its own by its area_mm or sheet"));
    }
    let total: usize = scene.spoilt.values().sum();
    if total > 0 {
        let on: Vec<_> = scene.spoilt.iter().take(SPOILT_NAMED).map(|(layer, count)| format!("'{layer}' — {count}")).collect();
        let more = if scene.spoilt.len() > SPOILT_NAMED { " and others" } else { "" };
        scene.remarks.push(format!("objects with impossible numbers were left out: {total}, on the layers {}{more}", on.join(", ")));
    }
    if look.sheet.is_none() {
        scene.remarks.extend(odd_units(&scene.notes, look.mm));
    }
    Ok((scene, walk.art.unwrap_or_default()))
}

/// People draw in millimetres in a file that says metres. The texts tell: they are written to be read, and they stand
/// where the drawing is, unlike what was lost far away from it.
fn odd_units(notes: &[Note], mm: f64) -> Option<String> {
    const READABLE_MM: std::ops::RangeInclusive<f64> = 1.0..=10_000.0;
    const MAX_SIZE_MM: f64 = 50_000_000.0;
    let sorted = |of: &dyn Fn(&Note) -> f64| {
        let mut values: Vec<f64> = notes.iter().map(of).collect();
        values.sort_by(f64::total_cmp);
        values
    };
    let heights: Vec<f64> = sorted(&|n| n.height_mm).into_iter().filter(|h| *h > 0.0).collect();
    if heights.len() < 5 {
        return None;
    }
    let height = heights[heights.len() / 2];
    // Without the tenth part on each side.
    let spread = |k: usize| {
        let at = sorted(&|n| n.item.at_mm[k]);
        at[at.len() * 9 / 10] - at[at.len() / 10]
    };
    let size = spread(0).max(spread(1));
    let odd = if !READABLE_MM.contains(&height) {
        format!("a common text comes out {} high", long(height))
    } else if size > MAX_SIZE_MM {
        format!("the texts come out scattered over {}", long(size))
    } else {
        return None;
    };
    let fits = |unit: f64| READABLE_MM.contains(&(height / mm * unit)) && size / mm * unit <= MAX_SIZE_MM;
    let better = [(1.0, "millimetres"), (1000.0, "metres")].into_iter().find(|(unit, _)| fits(*unit));
    let advice = better.map_or(". Compare with a dimension written on the drawing and set mm_per_unit".to_owned(), |(unit, name)| format!(". If it is drawn in {name}, set mm_per_unit = {unit}"));
    Some(format!("{odd}: the units look wrong{advice}"))
}

fn long(mm: f64) -> String {
    match mm {
        _ if mm >= 1_000_000.0 => format!("{:.0} km", mm / 1_000_000.0),
        _ if mm >= 1000.0 => format!("{:.0} m", mm / 1000.0),
        _ => format!("{mm:.3} mm"),
    }
}

/// A corner of a polyline and the side that begins there.
pub struct Corner {
    pub at: [f64; 2],
    pub bulge: f64,
    /// At the beginning of the side and at its end.
    widths: [f64; 2],
}

impl Corner {
    pub fn plain(at: [f64; 2]) -> Self {
        Corner { at, bulge: 0.0, widths: [0.0; 2] }
    }
}

/// The corners of a LWPOLYLINE or a POLYLINE in the plane of the object, and whether it is closed.
pub fn corners(e: &Entity) -> Result<(Vec<Corner>, bool), ReadError> {
    let mut corners: Vec<Corner> = Vec::new();
    if e.kind == "POLYLINE" {
        let widths = [e.or(40, 0.0)?, e.or(41, 0.0)?];
        // 16 marks a spline control point that is not on the line.
        for v in e.children.iter().filter(|v| v.kind == "VERTEX" && v.flags(70) & 16 == 0) {
            corners.push(Corner { at: v.point(10)?, bulge: v.or(42, 0.0)?, widths: [v.or(40, widths[0])?, v.or(41, widths[1])?] });
        }
    } else {
        let width = e.or(43, 0.0)?;
        let mut x = None;
        for (code, value) in e.pairs.iter().filter(|p| matches!(p.0, 10 | 20 | 40 | 41 | 42)) {
            let v = e.sound(value)?;
            match (code, x, corners.last_mut()) {
                (10, _, _) => x = Some(v),
                (20, Some(px), _) => {
                    corners.push(Corner { widths: [width; 2], ..Corner::plain([px, v]) });
                    x = None;
                }
                (40, None, Some(last)) => last.widths[0] = v,
                (41, None, Some(last)) => last.widths[1] = v,
                (42, None, Some(last)) => last.bulge = v,
                _ => {}
            }
        }
    }
    Ok((corners, e.flags(70) & 1 == 1))
}

fn is_mesh(e: &Entity) -> bool {
    e.flags(70) & (16 | 64) != 0
}

/// Whether a person sees the text. 1 is an invisible attribute, 2 one with the same words in every insert of its block.
fn is_seen(e: &Entity, block: Option<&str>) -> bool {
    match e.kind.as_str() {
        "ATTRIB" => e.flags(70) & 1 == 0,
        "ATTDEF" => e.flags(70) & 3 == 2 && block.is_some(),
        _ => true,
    }
}

/// The layer an object is on. Layer 0 inside a block means the layer of the insert.
fn layer_of(e: &Entity, parent: Option<&str>) -> String {
    let own = named_layer(e);
    match parent {
        Some(p) if own == "0" => p.to_owned(),
        _ => own,
    }
}

/// A window of a sheet into the model.
pub struct Window {
    /// Where it is on the sheet.
    pub on_sheet: Extents,
    /// Millimetres of the model in a millimetre of paper.
    pub scale: f64,
    /// The part of the model that is seen.
    pub area: Extents,
    /// From units of the model to the sheet.
    place: Place,
    /// Its real outline is not a rectangle.
    shaped: bool,
}

impl Window {
    /// None for a window that is switched off, empty or looks at the model not from above. The units are those of
    /// the model and of the sheet.
    pub fn of(e: &Entity, mm: f64, sheet_mm: f64) -> Option<Self> {
        let number = |code: i32| e.number(code).ok().flatten();
        let pair = |code: i32| Some([number(code)?, number(code + 10)?]);
        let on_sheet = |v: f64| v * sheet_mm;
        let (centre, width, height, seen) = (pair(10)?.map(on_sheet), number(40).map(on_sheet)?, number(41).map(on_sheet)?, number(45)?);
        let (view, target) = (pair(12).unwrap_or_default(), pair(17).unwrap_or_default());
        let aside = pair(16).unwrap_or_default();
        let above = aside.iter().all(|v| v.abs() < 1e-6) && number(36).unwrap_or(1.0) > 0.0;
        const OFF: i64 = 0x20000;
        const SHAPED: i64 = 0x10000;
        if !above || width <= 0.0 || height <= 0.0 || seen <= 0.0 || e.flags(90) & OFF != 0 {
            return None;
        }
        let k = height / seen;
        let turn = number(51).unwrap_or(0.0).to_radians();
        let (cos, sin) = (turn.cos(), turn.sin());
        let m = [[k * cos, -k * sin], [k * sin, k * cos]];
        let d = [0, 1].map(|i| centre[i] - k * view[i] - m[i][0] * target[0] - m[i][1] * target[1]);
        let half = [width / 2.0, height / 2.0];
        let back = |x: f64, y: f64| {
            let p = [view[0] + x * half[0] / k, view[1] + y * half[1] / k];
            [(target[0] + cos * p[0] + sin * p[1]) * mm, (target[1] - sin * p[0] + cos * p[1]) * mm]
        };
        Some(Window {
            on_sheet: Extents { min_mm: [0, 1].map(|i| centre[i] - half[i]), max_mm: [0, 1].map(|i| centre[i] + half[i]) },
            scale: mm / k,
            place: Place { m, d },
            area: Extents::of([back(-1.0, -1.0), back(1.0, -1.0), back(1.0, 1.0), back(-1.0, 1.0)])?,
            shaped: e.flags(90) & SHAPED != 0,
        })
    }
}

impl Walk<'_> {
    /// The model as it is seen through a window of a sheet.
    fn window(&mut self, e: &Entity, sheet_mm: f64) -> Result<(), ReadError> {
        let Some(window) = Window::of(e, self.mm, sheet_mm) else {
            self.skip("viewport that is off or does not look from above");
            return Ok(());
        };
        if window.shaped {
            self.skip("shaped edge of a viewport (it is shown as a rectangle)");
        }
        self.limit = Limit::Cut(window.on_sheet);
        self.frozen_here = e.pairs.iter().filter(|p| p.0 == FROZEN_HERE).map(|p| p.1.to_string().to_lowercase()).collect();
        if let Some(art) = &mut self.art {
            art.clip = Some(window.on_sheet);
        }
        let document = self.document;
        let done = document.entities.iter().try_for_each(|e| self.entity(e, window.place, None, None, 0));
        self.limit = Limit::None;
        self.frozen_here.clear();
        if let Some(art) = &mut self.art {
            art.clip = None;
        }
        done
    }

    fn within(&self, at: [f64; 2]) -> bool {
        match self.limit {
            Limit::None => true,
            Limit::Touch(area) | Limit::Cut(area) => area.has(at),
        }
    }

    /// An object of the model itself, with its box.
    fn own(&mut self, e: &Entity, place: Place) -> Result<(), ReadError> {
        let before = self.scene.points.len();
        self.entity(e, place, None, None, 0)?;
        self.scene.objects.extend(Extents::of(self.scene.points[before..].iter().copied()));
        Ok(())
    }

    /// One spoilt object does not spoil the drawing.
    fn entity(&mut self, e: &Entity, place: Place, parent: Option<&str>, block: Option<&str>, depth: usize) -> Result<(), ReadError> {
        match self.object(e, place, parent, block, depth) {
            Err(error) if error.single => {
                self.spoilt(&layer_of(e, parent));
                Ok(())
            }
            other => other,
        }
    }

    fn spoilt(&mut self, layer: &str) {
        *self.scene.spoilt.entry(layer.to_owned()).or_default() += 1;
    }

    fn object(&mut self, e: &Entity, place: Place, parent: Option<&str>, block: Option<&str>, depth: usize) -> Result<(), ReadError> {
        // Switched off in the present state of a dynamic block.
        if e.flags(60) == 1 {
            return Ok(());
        }
        if self.ghost
            && let Some(art) = &mut self.art
        {
            art.ghosts += 1;
        }
        if self.scene.size() > MAX_ITEMS || self.art.as_ref().is_some_and(|a| a.ghosts > MAX_ITEMS) {
            return Err(ReadError::new("The drawing is too large: more than a million objects after the blocks are opened."));
        }
        let layer = layer_of(e, parent);
        if !self.frozen_here.is_empty() && self.frozen_here.contains(&layer.to_lowercase()) {
            return Ok(());
        }
        // Planar entities drawn "from below" have their X axis mirrored.
        let normal = [e.or(210, 0.0)?, e.or(220, 0.0)?, e.or(230, 1.0)?];
        let tilted = normal[0].abs() > 1e-6 || normal[1].abs() > 1e-6;
        let flip = if normal[2] < 0.0 { -1.0 } else { 1.0 };
        let ocs = |p: [f64; 2]| [flip * p[0], p[1]];
        let flat = matches!(e.kind.as_str(), "LINE" | "MTEXT" | "3DFACE");
        if tilted && !flat {
            self.skip("object out of the plane of the plan");
            self.unread(place.d, &layer, format!("an object {} lies out of the plane of the plan", e.kind), block);
            return Ok(());
        }
        self.exact(e, &layer, block, place, place.then(Place::turned_over(flip)))?;
        match e.kind.as_str() {
            "LINE" => self.segment(place.point(e.point(10)?), place.point(e.point(11)?), &layer, block),
            "POLYLINE" if is_mesh(e) => {
                self.skip("spatial mesh");
                self.unread(place.d, &layer, "a spatial mesh is not read".to_owned(), block);
            }
            "LWPOLYLINE" | "POLYLINE" => {
                let (mut corners, closed) = corners(e)?;
                for c in &mut corners {
                    (c.at, c.bulge) = (ocs(c.at), c.bulge * flip);
                }
                self.polyline(&corners, closed, place, &layer, block);
            }
            "MLINE" => self.mline(e, place, &layer, block),
            "ARC" | "CIRCLE" => {
                let (centre, radius) = (e.point(10)?, e.or(40, 0.0)?);
                let (from, to) = if e.kind == "ARC" { (e.or(50, 0.0)?, e.or(51, 360.0)?) } else { (0.0, 360.0) };
                let sweep = match (to - from).rem_euclid(360.0) {
                    0.0 => 360.0,
                    s => s,
                };
                let at = |angle: f64| {
                    let a = angle.to_radians();
                    place.point(ocs([centre[0] + radius * a.cos(), centre[1] + radius * a.sin()]))
                };
                self.reach(&layer, std::array::from_fn::<_, 17, _>(|i| at(from + sweep * i as f64 / 16.0)));
                if let Some(art) = &mut self.art {
                    let steps = art::steps(sweep);
                    art.line(&layer, (0..=steps).map(|i| at(from + sweep * i as f64 / steps as f64)));
                }
                let middle = place.point(ocs(centre));
                if (75.0..=105.0).contains(&sweep) && !self.ghost && self.within(middle) && !self.scene.is_hidden(&layer) {
                    self.scene.swings.push(Swing { centre: middle, radius: radius * place.growth(), ends: [at(from), at(from + sweep)] });
                }
                if sweep == 360.0 && !self.ghost && self.within(middle) {
                    self.scene.circles.push((middle, radius * place.growth(), layer.clone()));
                }
                let what = match e.kind.as_str() {
                    "ARC" => "arc: curved walls are not read",
                    _ if 2.0 * radius * place.growth() < PIPE_MM => PIPE,
                    _ => "circle: curved walls are not read",
                };
                self.other(at(from + sweep / 2.0), &layer, what.to_owned(), block);
            }
            "ELLIPSE" => {
                self.other(place.point(e.point(10)?), &layer, "ellipse: curved walls are not read".to_owned(), block);
                if let Some(art) = &mut self.art {
                    art.curve("ellipse", &layer, art::ellipse(e), |p| place.point(p));
                }
            }
            "SPLINE" => {
                let at = if e.has(10) { e.point(10)? } else { e.point(11)? };
                self.other(place.point(at), &layer, "spline: curved walls are not read".to_owned(), block);
                if let Some(art) = &mut self.art {
                    art.curve("spline", &layer, art::spline(e), |p| place.point(p));
                }
            }
            "TEXT" | "ATTRIB" | "ATTDEF" => {
                if is_seen(e, block) {
                    let value = text::plain(e.text(1).unwrap_or_default());
                    let at = place.point(ocs(e.point(10)?));
                    let written = art::written(e, &layer, value.clone(), |p| place.point(ocs(p)), flip);
                    self.note(at, &layer, value, e.or(40, 0.0)? * place.growth(), written);
                }
            }
            "MTEXT" => {
                let raw = e.long_text();
                let written = art::paragraph(e, &layer, &raw, |p| place.point(p));
                self.note(place.point(e.point(10)?), &layer, text::mtext(&raw), e.or(40, 0.0)? * place.growth(), written);
            }
            "INSERT" => self.insert(e, place, &layer, block, depth, flip)?,
            // Annotations and fills carry no wall lines.
            "DIMENSION" if self.art.is_some() => self.dimension(e, place, &layer, block, depth)?,
            "LEADER" => {
                let points: Vec<_> = art::vertices(e, 10).into_iter().map(|p| place.point(p)).collect();
                if let Some(art) = &mut self.art {
                    art.line(&layer, points.iter().copied());
                }
                let real = points.iter().flatten().all(|v| v.is_finite() && v.abs() <= LIMIT);
                if !self.ghost && real && points.len() > 1 && points.iter().any(|&p| self.within(p)) {
                    self.scene.leaders.push(Leader { layer, points });
                }
            }
            "HATCH" => self.hatch(e, place, &layer, block, flip),
            "WIPEOUT" => self.skip("mask that covers what is under it"),
            "IMAGE" => {
                if let Some(art) = &mut self.art {
                    let (at, u, v, size) = (e.point(10)?, e.point(11)?, e.point(12)?, e.point(13)?);
                    let corner = |x: f64, y: f64| place.point([0, 1].map(|k| at[k] + u[k] * size[0] * x + v[k] * size[1] * y));
                    art.line(&layer, [corner(0.0, 0.0), corner(1.0, 0.0), corner(1.0, 1.0), corner(0.0, 1.0), corner(0.0, 0.0)]);
                    art.skip("contents of a placed picture");
                }
                self.unread(place.point(e.point(10)?), &layer, "a placed picture is not read".to_owned(), block);
            }
            "DIMENSION" | "POINT" | "VIEWPORT" => {}
            // Leaders, tables, objects of add-ons: seen as the simple objects they are drawn by.
            _ if !e.children.is_empty() => {
                for child in &e.children {
                    self.entity(child, place, Some(&layer), block, depth)?;
                }
            }
            kind => {
                if let Some(art) = &mut self.art {
                    match kind {
                        "SOLID" | "TRACE" | "3DFACE" => {
                            let mirrored = |p| if kind == "3DFACE" { p } else { ocs(p) };
                            let outline: Vec<_> = art::outline(e).into_iter().map(|p| place.point(mirrored(p))).collect();
                            if kind != "3DFACE" {
                                art.fill(&layer, vec![outline.clone()], true);
                            }
                            art.line(&layer, outline);
                        }
                        _ => art.skip(&format!("object {kind}")),
                    }
                }
                let at = match (e.number(10)?, e.number(20)?) {
                    (Some(x), Some(y)) => place.point([x, y]),
                    _ => place.d,
                };
                let what = format!("an object {kind} is not read");
                if matches!(kind, "SOLID" | "TRACE" | "3DFACE") { self.other(at, &layer, what, block) } else { self.unread(at, &layer, what, block) }
            }
        }
        Ok(())
    }

    fn wants(&self, layer: &str) -> bool {
        !self.ghost && !self.wanted.is_empty() && self.wanted.contains(&layer.to_lowercase())
    }

    /// Tells an object as it is; those made of others are told by their parts, and blocks where they are opened.
    fn exact(&mut self, e: &Entity, layer: &str, block: Option<&str>, place: Place, own: Place) -> Result<(), ReadError> {
        if self.ghost {
            return Ok(());
        }
        let shape = match e.kind.as_str() {
            "DIMENSION" => {
                let Some(dimension) = objects::dimension(e, place, own, self.written(e)) else { return Ok(()) };
                if !self.scene.is_hidden(layer) && (self.within(dimension.from_mm) || self.within(dimension.to_mm)) {
                    self.scene.dimensions.push((layer.to_owned(), dimension.clone()));
                    self.scene.dimension_lines.push(objects::dimension_line(e, place));
                }
                Some(Shape::Dimension(dimension))
            }
            _ if !self.wants(layer) || !is_seen(e, block) => None,
            "POLYLINE" if is_mesh(e) => None,
            "ELLIPSE" | "SPLINE" | "HATCH" => {
                let at_mm = e.point(10).map_or(own.d, |p| own.point(p)).map(round);
                Some(objects::shape(e, place, own)?.unwrap_or_else(|| Shape::Unread { at_mm, what: format!("an object {} with incomplete data", e.kind) }))
            }
            _ => objects::shape(e, place, own)?,
        };
        if let Some(shape) = shape.filter(|_| self.wants(layer)) {
            self.tell(shape, layer, block);
        }
        Ok(())
    }

    fn tell(&mut self, shape: Shape, layer: &str, block: Option<&str>) {
        match &mut self.inside {
            Some(count) => *count += 1,
            None => self.scene.exact.push(Object { layer: layer.to_owned(), shape, in_block: block.map(str::to_owned), about: None }),
        }
    }

    /// The text of a dimension as it is drawn, or as it was typed in.
    fn written(&self, e: &Entity) -> String {
        let drawn = self.document.blocks.get(&text::plain(e.text(2).unwrap_or_default()).to_lowercase());
        let words = |t: &Entity| match t.kind.as_str() {
            "MTEXT" => text::mtext(&t.long_text()),
            "TEXT" => text::plain(t.text(1).unwrap_or_default()),
            _ => String::new(),
        };
        let drawn = drawn.into_iter().flat_map(|b| &b.entities).map(words).find(|w| !w.is_empty());
        drawn.unwrap_or_else(|| text::mtext(e.text(1).unwrap_or_default()).replace("<>", ""))
    }

    fn insert(&mut self, e: &Entity, place: Place, layer: &str, block: Option<&str>, depth: usize, flip: f64) -> Result<(), ReadError> {
        let document = self.document;
        let kept = text::plain(e.text(2).unwrap_or_default()).to_lowercase();
        let name = document.known_as.get(&kept).cloned().unwrap_or_else(|| text::plain(e.text(2).unwrap_or_default()));
        let raw = e.point(10)?;
        let at = [flip * raw[0], raw[1]];
        if !self.ghost && self.within(place.point(at)) {
            self.scene.inserts.push(Insert { at: place.point(at), layer: layer.to_owned(), name: name.clone() });
        }
        if self.frozen.contains(&layer.to_lowercase()) {
            return Ok(());
        }
        // A block that is told as one object has its attributes in it.
        let told = self.inside.is_none() && self.wants(layer) && !self.opened.contains(&name.to_lowercase());
        let counted = self.inside;
        self.inside = if told { Some(0) } else { counted };
        for child in &e.children {
            self.entity(child, place, Some(layer), block, depth)?;
        }
        self.inside = counted;
        let Some(definition) = document.blocks.get(&kept) else {
            self.skip("insert of a block that is not in the file");
            self.unread(place.point(at), layer, format!("the block '{name}' is not in the file"), block);
            return Ok(());
        };
        if definition.external {
            self.skip("external reference");
            self.unread(place.point(at), layer, format!("the external reference '{name}' is not read"), block);
            return Ok(());
        }
        if depth >= MAX_DEPTH {
            return Err(damaged("blocks are nested too deeply"));
        }
        let (sx, sy) = (e.or(41, 1.0)?, e.or(42, 1.0)?);
        let turn = e.or(50, 0.0)?.to_radians();
        let (cos, sin) = (turn.cos(), turn.sin());
        let columns = e.flags(70).clamp(1, 1000);
        let rows = e.flags(71).clamp(1, 1000);
        let (dx, dy) = (e.or(44, 0.0)?, e.or(45, 0.0)?);
        let outer = block.unwrap_or(&name).to_owned();
        // The mirroring of an insert drawn "from below" applies to everything inside it.
        let outside = place.then(Place::turned_over(flip));
        let linear = [[cos * sx, -sin * sy], [sin * sx, cos * sy]];
        let base = definition.base;
        let shift = [0, 1].map(|k| raw[k] - linear[k][0] * base[0] - linear[k][1] * base[1]);
        for column in 0..columns {
            for row in 0..rows {
                let (ox, oy) = (column as f64 * dx, row as f64 * dy);
                let d = [shift[0] + cos * ox - sin * oy, shift[1] + sin * ox + cos * oy];
                let inner = outside.then(Place { m: linear, d });
                if told {
                    self.inside = Some(0);
                }
                let before = self.scene.points.len();
                for child in &definition.entities {
                    self.entity(child, inner, Some(layer), Some(&outer), depth + 1)?;
                }
                if told {
                    let inside = self.inside.take().unwrap_or(0);
                    let box_mm = Extents::of(self.scene.points[before..].iter().copied()).map(Extents::rounded);
                    self.tell(objects::block(e, &name, inner, inner.point(base), self.scene.unit, box_mm, inside), layer, block);
                }
                if self.scene.size() > MAX_ITEMS {
                    return Err(ReadError::new("The drawing is too large: more than a million objects after the blocks are opened."));
                }
            }
        }
        Ok(())
    }

    /// A dimension is drawn by its own block, whose objects already stand in the coordinates of the drawing.
    fn dimension(&mut self, e: &Entity, place: Place, layer: &str, block: Option<&str>, depth: usize) -> Result<(), ReadError> {
        let document = self.document;
        let name = text::plain(e.text(2).unwrap_or_default()).to_lowercase();
        // A dimension read from a printed sheet: its lines and number are drawn there by themselves.
        if document.printed {
            return Ok(());
        }
        let Some(definition) = document.blocks.get(&name).filter(|_| depth < MAX_DEPTH) else {
            self.skip("dimension without its block");
            return Ok(());
        };
        let outer = self.ghost;
        self.ghost = true;
        let base = definition.base;
        let inner = place.then(Place { m: [[1.0, 0.0], [0.0, 1.0]], d: [-base[0], -base[1]] });
        let done = definition.entities.iter().try_for_each(|child| self.entity(child, inner, Some(layer), block, depth + 1));
        self.ghost = outer;
        done
    }

    fn polyline(&mut self, corners: &[Corner], closed: bool, place: Place, layer: &str, block: Option<&str>) {
        let count = if closed { corners.len() } else { corners.len().saturating_sub(1) };
        for i in 0..count {
            let Corner { at: a, bulge, widths } = corners[i];
            let b = corners[(i + 1) % corners.len()].at;
            let (pa, pb) = (place.point(a), place.point(b));
            let curved = bulge.abs() > 1e-9;
            if let Some(art) = &mut self.art {
                let side = if curved { art::bulge(a, b, bulge) } else { vec![a, b] };
                art.thick(layer, &side, widths, |p| place.point(p));
                if curved {
                    art.line(layer, side.into_iter().map(|p| place.point(p)));
                }
            }
            if curved {
                self.reach(layer, [pa, pb]);
                let middle = [(pa[0] + pb[0]) / 2.0, (pa[1] + pb[1]) / 2.0];
                self.other(middle, layer, "arc in a polyline: curved walls are not read".to_owned(), block);
            } else {
                self.segment(pa, pb, layer, block);
            }
        }
    }

    /// The outer lines are the faces of what is drawn; the inner ones are only seen.
    fn mline(&mut self, e: &Entity, place: Place, layer: &str, block: Option<&str>) {
        let caps = self.document.caps.get(&text::plain(e.text(2).unwrap_or_default()).to_lowercase());
        let Some(drawn) = mline::read(e, caps.copied().unwrap_or_default()) else {
            self.skip("multiline with incomplete data");
            let at = e.point(10).map_or(place.d, |p| place.point(p));
            self.unread(at, layer, "a multiline with incomplete data is not read".to_owned(), block);
            return;
        };
        if self.wants(layer) {
            for [a, b] in drawn.lines.iter().flatten().chain(&drawn.ends) {
                self.tell(Shape::Line { from_mm: place.point(*a).map(round), to_mm: place.point(*b).map(round) }, layer, block);
            }
        }
        let last = drawn.lines.len() - 1;
        for (i, pieces) in drawn.lines.iter().enumerate() {
            for piece in pieces {
                let [a, b] = piece.map(|p| place.point(p));
                if i == 0 || i == last {
                    self.segment(a, b, layer, block);
                } else if let Some(art) = &mut self.art {
                    art.line(layer, [a, b]);
                }
            }
        }
        for [a, b] in drawn.ends {
            self.segment(place.point(a), place.point(b), layer, block);
        }
        if let Some(piece) = drawn.lines[0].first().filter(|_| drawn.layered) {
            self.other(place.point(piece[0]), layer, format!("a multiline of {} lines: the outer ones are taken as the faces", last + 1), block);
        }
    }

    /// Its straight sides may be faces of a wall.
    fn hatch(&mut self, e: &Entity, place: Place, layer: &str, block: Option<&str>, flip: f64) {
        let place = |p: [f64; 2]| place.point([flip * p[0], p[1]]);
        if !self.ghost {
            let outlined = !self.outlined.is_empty() && self.outlined.contains(&layer.to_lowercase());
            let loops = if !self.outlined.is_empty() || !matches!(self.limit, Limit::None) { hatch::read(e).ok().map(|h| h.loops) } else { None };
            let seen = loops.as_ref().is_none_or(|loops| loops.iter().flatten().flatten().any(|&p| self.within(place(p))));
            let pattern = e.text(2).unwrap_or_default().to_owned();
            if seen {
                *self.scene.hatched.entry(layer.to_owned()).or_default().entry(pattern.clone()).or_default() += 1;
            }
            let loops = loops.filter(|_| seen && !self.outlined.is_empty());
            if !outlined && let Some(around) = loops.as_ref().and_then(|l| Extents::of(l.iter().flatten().flatten().map(|&p| place(p)))) {
                self.scene.fills.push((layer.to_owned(), around));
            }
            if let Some(loops) = loops.filter(|_| outlined) {
                let straight: Vec<[[f64; 2]; 2]> = loops.iter().flatten().filter(|side| side.len() == 2).map(|side| [place(side[0]), place(side[1])]).collect();
                let loops = loops.into_iter().map(|l| hatch::joined(l).into_iter().map(place).collect()).collect();
                let area = Area { how: Hatched { layer: layer.to_owned(), pattern }, loops, bounds: BTreeMap::new() };
                for [a, b] in area.border(straight.into_iter()) {
                    self.straight(a, b, layer, block, true);
                }
                self.scene.areas.push(area);
            }
        }
        if let Some(art) = &mut self.art {
            art.hatch(e, layer, place);
        }
    }

    fn segment(&mut self, a: [f64; 2], b: [f64; 2], layer: &str, block: Option<&str>) {
        if self.ghost {
            if let Some(art) = &mut self.art {
                art.line(layer, [a, b]);
            }
            return;
        }
        self.straight(a, b, layer, block, false);
    }

    fn straight(&mut self, a: [f64; 2], b: [f64; 2], layer: &str, block: Option<&str>, hatch: bool) {
        let seen = match self.limit {
            Limit::None => Some((a, b)),
            Limit::Touch(area) => area.segment(a, b).map(|_| (a, b)),
            Limit::Cut(area) => area.segment(a, b),
        };
        let Some((a, b)) = seen else { return };
        if !self.reach(layer, [a, b]) {
            return;
        }
        self.scene.segments.push(Segment { a, b, layer: layer.to_owned(), block: block.map(str::to_owned), hatch });
    }

    /// The size of the drawing is measured by these points. False when they cannot be real.
    fn reach<const N: usize>(&mut self, layer: &str, points: [[f64; 2]; N]) -> bool {
        if points.iter().flatten().any(|v| !v.is_finite() || v.abs() > LIMIT) {
            self.spoilt(layer);
            return false;
        }
        if !self.ghost && !self.scene.is_hidden(layer) {
            self.scene.points.extend(points);
        }
        true
    }

    /// `written` is missing when the text has no real size or direction.
    fn note(&mut self, at: [f64; 2], layer: &str, value: String, height_mm: f64, written: Option<Written>) {
        if !value.is_empty() && !self.ghost && self.within(at) && self.reach(layer, [at]) {
            let frame = written.as_ref().map_or(Frame { middle: at, along: [1.0, 0.0], width_mm: 0.0, height_mm: 0.0 }, Written::frame);
            let lines = match &written {
                Some(w) if w.text.contains('\n') => w.text.split('\n').map(|l| l.trim().to_owned()).collect(),
                _ => Vec::new(),
            };
            self.scene.notes.push(Note { item: TextItem { at_mm: at, layer: layer.to_owned(), text: value }, height_mm, frame, lines });
        }
        if let Some((art, written)) = self.art.as_mut().zip(written) {
            art.text(written);
        }
    }

    /// Something that is there but cannot be read.
    fn unread(&mut self, at: [f64; 2], layer: &str, what: String, block: Option<&str>) {
        if self.wants(layer) {
            self.tell(Shape::Unread { at_mm: at.map(round), what: what.clone() }, layer, block);
        }
        self.other(at, layer, what, block);
    }

    fn other(&mut self, at: [f64; 2], layer: &str, what: String, block: Option<&str>) {
        if !self.ghost && self.within(at) {
            self.scene.others.push(Other { at, layer: layer.to_owned(), what, block: block.map(str::to_owned) });
        }
    }

    fn skip(&mut self, what: &str) {
        if let Some(art) = &mut self.art {
            art.skip(what);
        }
    }
}
