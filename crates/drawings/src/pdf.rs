//! A printed sheet in PDF brought to the same form as a DWG: lines, filled areas, texts and dimensions in millimetres of
//! paper. The scale is not believed from a label: it is measured by the numbers written on the dimension lines.

use hayro::hayro_interpret::font::Glyph;
use hayro::hayro_interpret::hayro_cmap::BfString;
use hayro::hayro_interpret::hayro_syntax::Pdf;
use hayro::hayro_interpret::hayro_syntax::object::{Dict, String as PdfString};
use hayro::hayro_interpret::hayro_syntax::page::Page;
use hayro::hayro_interpret::{ClipPath, Context, Device, DrawMode, DrawProps, Image, ImageDrawProps, InterpreterCache, InterpreterSettings, Paint, SoftMask, TransformExt, BlendMode, font::GlyphRun, interpret_page};
use hayro::kurbo::{Affine, BezPath, PathEl, Point, Rect, Shape as _};
use hayro::vello_cpu::color::palette::css::WHITE;
use hayro::{PixmapSettings, RenderCache, RenderSettings, render};

use crate::file::{Document, Entity, Laid, Sheet};
use crate::{Extents, ReadError};

const MM: f64 = 25.4 / 72.0;
const MAX_ENTITIES: usize = 400_000;
/// The pages after so many objects are not read: they would not fit into the memory.
const MOST_IN_FILE: usize = 4_000_000;
/// Between pages laid side by side, millimetres of paper.
const PAGE_GAP: f64 = 100.0;
/// Scales that drawings are printed in.
// 12, 24, 48, 96 and 192 are the scales of feet and inches.
const USUAL: [f64; 28] = [
    1.0, 2.0, 5.0, 10.0, 12.0, 15.0, 20.0, 24.0, 25.0, 30.0, 40.0, 48.0, 50.0, 75.0, 96.0, 100.0, 125.0, 150.0, 192.0, 200.0, 250.0, 300.0, 400.0, 500.0, 800.0, 1000.0, 2000.0, 5000.0,
];
/// Usual too, but when they are written they are rather a part of cement in a mortar.
const SELDOM: [f64; 2] = [2.5, 4.0];
/// So many dimensions must agree before the scale is believed without a label.
const AGREE: usize = 3;
const AGREE_WITHIN: f64 = 0.007;
/// Nothing in a building is drawn larger than it is; numbers in the cells of a table say so.
const LEAST_RATIO: f64 = 0.9;
/// Fewer pieces than these are a polygon that was meant.
const ROUND_PIECES: usize = 12;
const ARC_PIECES: usize = 6;

type P = [f64; 2];

struct Line {
    a: P,
    b: P,
    layer: std::string::String,
}

struct Text {
    at: P,
    dir: P,
    height: f64,
    width: f64,
    value: std::string::String,
    layer: std::string::String,
}

/// What one page draws, in millimetres of paper with Y up.
#[derive(Default)]
struct Drawn {
    lines: Vec<Line>,
    other: Vec<Entity>,
    texts: Vec<Text>,
    size: P,
    images_mm2: f64,
    unknown_glyphs: usize,
    cut_short: bool,
}

struct Glued {
    text: Text,
    end: P,
}

struct Collector {
    out: Drawn,
    /// Names of the optional content groups that are open, the innermost last.
    groups: Vec<Option<std::string::String>>,
    clips: Vec<Rect>,
    word: Option<Glued>,
}

impl Collector {
    fn point(&self, p: Point) -> P {
        [p.x * MM, self.out.size[1] - p.y * MM]
    }

    fn full(&mut self) -> bool {
        let full = self.out.lines.len() + self.out.other.len() + self.out.texts.len() >= MAX_ENTITIES;
        self.out.cut_short |= full;
        full
    }

    fn layer(&self, look: std::string::String) -> std::string::String {
        self.groups.iter().rev().flatten().next().cloned().unwrap_or(look)
    }

    fn visible(&self) -> Option<Extents> {
        let all = Rect::new(0.0, 0.0, self.out.size[0] / MM, self.out.size[1] / MM);
        let seen = self.clips.last().map_or(all, |c| c.intersect(all));
        (seen.width() > 0.0 && seen.height() > 0.0).then(|| {
            let (a, b) = (self.point(Point::new(seen.x0, seen.y1)), self.point(Point::new(seen.x1, seen.y0)));
            Extents { min_mm: a, max_mm: b }
        })
    }

    fn straight(&mut self, a: P, b: P, layer: &str) {
        let Some((a, b)) = self.visible().and_then(|v| v.segment(a, b)) else { return };
        if (a[0] - b[0]).hypot(a[1] - b[1]) > 1e-4 && !self.full() {
            self.out.lines.push(Line { a, b, layer: layer.to_owned() });
        }
    }

    fn stroke(&mut self, path: &BezPath, layer: &str) {
        let mut start = Point::ZERO;
        let mut at = Point::ZERO;
        let mut curves: Vec<[Point; 4]> = Vec::new();
        for element in path.elements() {
            let next = match *element {
                PathEl::MoveTo(p) => {
                    self.curve(&mut curves, layer);
                    start = p;
                    p
                }
                PathEl::LineTo(p) => {
                    self.curve(&mut curves, layer);
                    self.straight(self.point(at), self.point(p), layer);
                    p
                }
                PathEl::QuadTo(c, p) => {
                    curves.push([at, at.lerp(c, 2.0 / 3.0), p.lerp(c, 2.0 / 3.0), p]);
                    p
                }
                PathEl::CurveTo(c, d, p) => {
                    curves.push([at, c, d, p]);
                    p
                }
                PathEl::ClosePath => {
                    self.curve(&mut curves, layer);
                    self.straight(self.point(at), self.point(start), layer);
                    start
                }
            };
            at = next;
        }
        self.curve(&mut curves, layer);
    }

    /// A run of Bezier pieces: an arc or a circle when they lie on one, as door swings do.
    fn curve(&mut self, curves: &mut Vec<[Point; 4]>, layer: &str) {
        if curves.is_empty() {
            return;
        }
        let pieces = std::mem::take(curves);
        let halves = |c: &[Point; 4], t: f64| {
            let u = 1.0 - t;
            let p = c[0].to_vec2() * (u * u * u) + c[1].to_vec2() * (3.0 * u * u * t) + c[2].to_vec2() * (3.0 * u * t * t) + c[3].to_vec2() * (t * t * t);
            self.point(p.to_point())
        };
        let samples: Vec<P> = pieces.iter().flat_map(|c| [0.0, 0.25, 0.5, 0.75].map(|t| halves(c, t))).chain([self.point(pieces[pieces.len() - 1][3])]).collect();
        let shown = self.visible();
        if !samples.iter().any(|&p| shown.is_some_and(|v| v.has(p))) || self.full() {
            return;
        }
        let (first, last, middle) = (samples[0], samples[samples.len() - 1], samples[samples.len() / 2]);
        let closed = (first[0] - last[0]).hypot(first[1] - last[1]) < 0.05;
        let third = if closed { samples[samples.len() / 4] } else { last };
        if let Some((centre, radius)) = circle(first, middle, third)
            && radius < 20_000.0
            && samples.iter().all(|p| ((p[0] - centre[0]).hypot(p[1] - centre[1]) - radius).abs() <= (radius * 0.003).max(0.05))
        {
            let entity = if closed {
                Entity::new("CIRCLE").with(8, layer).at(10, &centre).with(40, radius)
            } else {
                let angle = |p: P| (p[1] - centre[1]).atan2(p[0] - centre[0]).to_degrees().rem_euclid(360.0);
                let counter = (middle[0] - first[0]) * (last[1] - first[1]) - (middle[1] - first[1]) * (last[0] - first[0]) > 0.0;
                let (from, to) = if counter { (first, last) } else { (last, first) };
                Entity::new("ARC").with(8, layer).at(10, &centre).with(40, radius).with(50, angle(from)).with(51, angle(to))
            };
            self.out.other.push(entity);
            return;
        }
        // Not a part of a circle: kept for the eyes on a layer of its own, so that walls are not built of its chords.
        let bent = format!("{layer} (curves)");
        for pair in samples.windows(2) {
            self.straight(pair[0], pair[1], &bent);
        }
    }

    /// A filled area is a hatched body.
    fn fill(&mut self, path: &BezPath, layer: &str, pattern: &str) {
        let mut loops: Vec<Vec<P>> = Vec::new();
        hayro::kurbo::flatten(path.iter(), 0.1, |element| match element {
            PathEl::MoveTo(p) => loops.push(vec![self.point(p)]),
            PathEl::LineTo(p) => {
                if let Some(last) = loops.last_mut() {
                    last.push(self.point(p));
                }
            }
            _ => {}
        });
        for l in &mut loops {
            if l.len() > 1 && (l[0][0] - l[l.len() - 1][0]).hypot(l[0][1] - l[l.len() - 1][1]) < 1e-4 {
                l.pop();
            }
        }
        loops.retain(|l| l.len() > 2);
        let shown = self.visible();
        // Arrow heads, dots and letters drawn as outlines are no areas of a building.
        let big = loops.iter().flatten().fold([f64::MAX, f64::MAX, f64::MIN, f64::MIN], |b, p| [b[0].min(p[0]), b[1].min(p[1]), b[2].max(p[0]), b[3].max(p[1])]);
        if loops.is_empty() || (big[2] - big[0]).max(big[3] - big[1]) < 2.5 || !loops.iter().flatten().any(|&p| shown.is_some_and(|v| v.has(p))) || self.full() {
            return;
        }
        let mut entity = Entity::new("HATCH").with(8, layer).with(2, pattern).with(70, 1.0).with(91, loops.len() as f64);
        for l in &loops {
            entity = entity.with(92, 2.0).with(93, l.len() as f64);
            for p in l {
                entity = entity.at(10, p);
            }
        }
        self.out.other.push(entity);
    }

    fn flush(&mut self) {
        if let Some(word) = self.word.take() {
            let mut text = word.text;
            text.width = (word.end[0] - text.at[0]).hypot(word.end[1] - text.at[1]);
            text.value = text.value.trim_end().to_owned();
            if !text.value.is_empty() && !self.full() {
                self.out.texts.push(text);
            }
        }
    }

    fn glyph(&mut self, value: &str, at: P, end: P, height: f64, dir: P) {
        if let Some(word) = &mut self.word {
            let t = &word.text;
            let (along, across) = (dot(sub(at, word.end), t.dir), cross(t.dir, sub(at, word.end)));
            if dot(dir, t.dir) > 0.999 && (height - t.height).abs() < 0.05 * t.height && across.abs() < 0.2 * t.height && (-0.5..1.2).contains(&(along / t.height)) {
                if along > 0.3 * t.height && !word.text.value.ends_with(' ') {
                    word.text.value.push(' ');
                }
                word.text.value.push_str(value);
                word.end = end;
                return;
            }
        }
        self.flush();
        if !value.trim().is_empty() {
            let text = Text { at, dir, height, width: 0.0, value: value.to_owned(), layer: self.layer("texts".to_owned()) };
            self.word = Some(Glued { text, end });
        }
    }
}

fn colour(paint: &Paint) -> Option<[u8; 3]> {
    match paint {
        Paint::Color(c) => {
            let [r, g, b, a] = c.to_rgba().to_rgba8();
            // White is the paper: masks and backgrounds.
            (a > 0 && (r, g, b) < (250, 250, 250)).then_some([r, g, b])
        }
        Paint::Pattern(_) => Some([0, 0, 0]),
    }
}

fn tinted(name: std::string::String, rgb: [u8; 3]) -> std::string::String {
    if rgb == [0; 3] { name } else { format!("{name} #{:02x}{:02x}{:02x}", rgb[0], rgb[1], rgb[2]) }
}

impl<'a> Device<'a> for Collector {
    fn draw_path(&mut self, path: &BezPath, props: DrawProps<'a>, mode: &DrawMode) {
        self.flush();
        let (fill, stroke) = match mode {
            DrawMode::Fill(_) => (true, None),
            DrawMode::Stroke(s) => (false, Some(s)),
            DrawMode::FillAndStroke(_, s) => (true, Some(s)),
            DrawMode::Invisible => (false, None),
        };
        let Some(rgb) = colour(&props.paint) else { return };
        let device = props.transform * path.clone();
        if fill {
            let pattern = if matches!(props.paint, Paint::Pattern(_)) { "pattern" } else { "SOLID" };
            let layer = self.layer(tinted("fill".to_owned(), rgb));
            self.fill(&device, &layer, pattern);
        }
        if let Some(s) = stroke {
            let width = f64::from(s.line_width) * props.transform.determinant().abs().sqrt() * MM;
            let layer = self.layer(tinted(format!("pen {width:.2}"), rgb));
            self.stroke(&device, &layer);
        }
    }

    fn draw_glyph_run(&mut self, run: &GlyphRun<'_, 'a>, props: DrawProps<'a>, _mode: &DrawMode) {
        for glyph in run.glyphs() {
            let place: Affine = props.transform * glyph.transform();
            let origin = place * Point::ZERO;
            let (up, right) = ((place * Point::new(0.0, 1000.0)) - origin, (place * Point::new(1000.0, 0.0)) - origin);
            let em = up.hypot() * MM;
            if em <= 0.0 || right.hypot() <= 0.0 {
                continue;
            }
            let value = match glyph.as_unicode() {
                Some(BfString::Char(c)) => c.to_string(),
                Some(BfString::String(s)) => s,
                None => {
                    self.out.unknown_glyphs += 1;
                    continue;
                }
            };
            let advance = match &**glyph {
                Glyph::Outline(g) => g.advance_width().map(f64::from),
                Glyph::Type3(_) => None,
            };
            let along = right.normalize();
            let end = origin + right * (advance.unwrap_or(500.0) / 1000.0);
            let shown = self.visible();
            let at = self.point(origin);
            if shown.is_some_and(|v| v.has(at)) {
                self.glyph(&value, at, self.point(end), em * 0.7, [along.x, -along.y]);
            }
        }
    }

    fn draw_image(&mut self, image: Image<'a, '_>, props: ImageDrawProps<'a>) {
        let dict = match &image {
            Image::Raster(r) => r.stream().dict(),
            Image::Stencil(s) => s.stream().dict(),
        };
        let side = |full: &[u8], short: &[u8]| f64::from(dict.get::<u32>(full).or_else(|| dict.get::<u32>(short)).unwrap_or(1));
        // The transform is that of one pixel.
        self.out.images_mm2 += props.transform.determinant().abs() * side(b"Width", b"W") * side(b"Height", b"H") * MM * MM;
    }

    fn push_clip_path(&mut self, clip: &ClipPath) {
        let inner = clip.path.bounding_box();
        let next = self.clips.last().map_or(inner, |c| c.intersect(inner));
        self.clips.push(next);
    }

    fn pop_clip(&mut self) {
        self.clips.pop();
    }

    fn push_transparency_group(&mut self, _opacity: f32, _mask: Option<SoftMask<'a>>, _blend: BlendMode, _isolated: bool, _knockout: bool) {}

    fn pop_transparency_group(&mut self) {}

    fn begin_marked_content(&mut self, tag: &[u8], properties: Option<&Dict<'_>>) {
        let name = properties.filter(|_| tag == b"OC").and_then(|d| d.get::<PdfString>(b"Name" as &[u8]));
        self.groups.push(name.map(|n| pdf_text(n.as_bytes())).filter(|n| !n.is_empty()));
    }

    fn end_marked_content(&mut self) {
        self.groups.pop();
    }
}

/// Texts of a PDF outside its pages: UTF-16 with a mark, else close enough to Latin-1.
fn pdf_text(bytes: &[u8]) -> std::string::String {
    match bytes {
        [0xFE, 0xFF, rest @ ..] => std::string::String::from_utf16_lossy(&rest.as_chunks::<2>().0.iter().map(|&c| u16::from_be_bytes(c)).collect::<Vec<_>>()),
        [0xEF, 0xBB, 0xBF, rest @ ..] => std::string::String::from_utf8_lossy(rest).into_owned(),
        _ => bytes.iter().map(|&b| char::from(b)).collect(),
    }
}

fn sub(a: P, b: P) -> P {
    [a[0] - b[0], a[1] - b[1]]
}

fn dot(a: P, b: P) -> f64 {
    a[0] * b[0] + a[1] * b[1]
}

fn cross(a: P, b: P) -> f64 {
    a[0] * b[1] - a[1] * b[0]
}

fn circle(a: P, b: P, c: P) -> Option<(P, f64)> {
    let (u, v) = (sub(b, a), sub(c, a));
    let d = 2.0 * cross(u, v);
    if d.abs() < 1e-6 * dot(u, u).max(dot(v, v)) {
        return None;
    }
    let (uu, vv) = (dot(u, u), dot(v, v));
    let centre = [a[0] + (v[1] * uu - u[1] * vv) / d, a[1] + (u[0] * vv - v[0] * uu) / d];
    Some((centre, (centre[0] - a[0]).hypot(centre[1] - a[1])))
}

/// Circles and door swings that are printed as many short straight pieces, as CAD programs often do: pieces of one
/// length drawn one after another with every corner on one circle.
fn rounds(lines: &[Line]) -> Vec<Entity> {
    let meet = |a: P, b: P| (a[0] - b[0]).hypot(a[1] - b[1]) < 0.01;
    let long = |l: &Line| (l.a[0] - l.b[0]).hypot(l.a[1] - l.b[1]);
    let mut out = Vec::new();
    let mut start = 0;
    for (i, line) in lines.iter().enumerate() {
        let goes_on = lines.get(i + 1).is_some_and(|next| next.layer == line.layer && meet(line.b, next.a) && (long(next) / long(line) - 1.0).abs() < 0.1);
        let closed = meet(line.b, lines[start].a);
        if goes_on && !closed {
            continue;
        }
        let run = &lines[start..=i];
        start = i + 1;
        if run.len() < ARC_PIECES {
            continue;
        }
        let Some((centre, radius)) = circle(run[0].a, run[run.len() / 2].a, run[run.len() - 1].b) .or_else(|| circle(run[0].a, run[run.len() / 3].a, run[run.len() * 2 / 3].a)) else { continue };
        let on = |p: P| ((p[0] - centre[0]).hypot(p[1] - centre[1]) - radius).abs() <= (radius * 0.005).max(0.05);
        if !run.iter().all(|l| on(l.a) && on(l.b) && long(l) < radius / 2.0) {
            continue;
        }
        let entity = |kind: &str| Entity::new(kind).with(8, line.layer.as_str()).at(10, &centre).with(40, radius);
        if closed && run.len() >= ROUND_PIECES {
            out.push(entity("CIRCLE"));
            continue;
        }
        let angle = |p: P| (p[1] - centre[1]).atan2(p[0] - centre[0]).to_degrees().rem_euclid(360.0);
        let turn = cross(sub(run[0].a, centre), sub(run[0].b, centre));
        let (from, to) = if turn > 0.0 { (run[0].a, line.b) } else { (line.b, run[0].a) };
        // A door swings a quarter of a circle; other arcs are left as they are drawn.
        if (75.0..=105.0).contains(&(angle(to) - angle(from)).rem_euclid(360.0)) {
            out.push(entity("ARC").with(50, angle(from)).with(51, angle(to)));
        }
    }
    out
}

/// Arcs of one circle have centres and radii so close on paper.
const SAME_ROUND_MM: f64 = 0.02;

/// Circles that are printed as a few arcs one after another, as Revit prints them: by quarters.
fn closed_rounds(other: Vec<Entity>) -> Vec<Entity> {
    let number = |e: &Entity, code: i32| e.number(code).ok().flatten().unwrap_or(0.0);
    let sweep = |e: &Entity| (number(e, 51) - number(e, 50)).rem_euclid(360.0);
    let same = |a: &Entity, b: &Entity| a.text(8) == b.text(8) && [10, 20, 40].iter().all(|&code| (number(a, code) - number(b, code)).abs() <= SAME_ROUND_MM);
    let mut out: Vec<Entity> = Vec::with_capacity(other.len());
    // The arcs at the end that lie on one circle, and how much of it they take.
    let (mut arcs, mut taken) = (0, 0.0);
    for entity in other {
        if entity.kind != "ARC" {
            arcs = 0;
            out.push(entity);
            continue;
        }
        if arcs == 0 || !same(&out[out.len() - 1], &entity) {
            (arcs, taken) = (0, 0.0);
        }
        (arcs, taken) = (arcs + 1, taken + sweep(&entity));
        out.push(entity);
        if arcs > 1 && (taken - 360.0).abs() <= 1.0 {
            let one = out.split_off(out.len() - arcs).swap_remove(0);
            let whole = Entity::new("CIRCLE").with(8, one.text(8).unwrap_or_default()).at(10, &[number(&one, 10), number(&one, 20)]).with(40, number(&one, 40));
            out.push(whole);
            arcs = 0;
        }
    }
    out
}

/// The layer of what belongs to the sheet and not to the building.
const SHEET_LAYER: &str = "frame and title block";

/// Moves the frame of the sheet, its title block and all outside them to a layer of their own, so that walls are not
/// made of them.
fn sheet_apart(lines: &mut [Line], size: P) {
    let edge = |a: f64, b: f64, of: f64| (a - b).abs() < 1e-3 && (a < 1.0 || a > of - 1.0);
    let real = |l: &&Line| !edge(l.a[0], l.b[0], size[0]) && !edge(l.a[1], l.b[1], size[1]);
    // Lines right across the sheet make its frame.
    let across = |k: usize| {
        let other = 1 - k;
        let at = lines.iter().filter(real).filter(|l| (l.a[k] - l.b[k]).abs() < 0.01 && (l.a[other] - l.b[other]).abs() > 0.6 * size[other]).map(|l| l.a[k]);
        at.fold(None, |r: Option<(f64, f64)>, v| Some(r.map_or((v, v), |(low, high)| (low.min(v), high.max(v))))).filter(|r| r.1 - r.0 > 0.5 * size[k])
    };
    let (Some(x), Some(y)) = (across(0), across(1)) else { return };
    let (wide, high) = (x.1 - x.0, y.1 - y.0);
    // A strip with the title down the right side, as American sheets have it.
    let strip = lines
        .iter()
        .filter(|l| (l.a[0] - l.b[0]).abs() < 0.01 && (l.a[1] - l.b[1]).abs() > 0.95 * high && l.a[0] > x.0 + 0.75 * wide && l.a[0] < x.1 - 1.0)
        .map(|l| l.a[0])
        .fold(x.1, f64::min);
    // A table in the lower right corner, as the title block of GOST 21.101: rules that end on the frame.
    let rules: Vec<(f64, f64)> = lines
        .iter()
        .filter(|l| (l.a[1] - l.b[1]).abs() < 0.01 && (l.a[0].max(l.b[0]) - x.1).abs() < 0.5 && l.a[1] > y.0 + 1.0 && l.a[1] < y.0 + 0.3 * high)
        .filter(|l| (l.a[0] - l.b[0]).abs() < 0.65 * wide)
        .map(|l| (l.a[0].min(l.b[0]), l.a[1]))
        .collect();
    let table = (rules.len() >= 3).then(|| rules.iter().fold((f64::MAX, f64::MIN), |r, p| (r.0.min(p.0), r.1.max(p.1))));
    for line in lines {
        let of_sheet = |p: P| {
            p[0] <= x.0 + 0.5 || p[0] >= strip - 0.5 || p[1] <= y.0 + 0.5 || p[1] >= y.1 - 0.5 || table.is_some_and(|(left, top)| p[0] >= left - 0.5 && p[1] <= top + 0.5)
        };
        if of_sheet(line.a) && of_sheet(line.b) {
            line.layer = SHEET_LAYER.to_owned();
        }
    }
}

fn collect<'a>(pdf: &'a Pdf, page: &Page<'a>, cache: &InterpreterCache<'a>) -> Drawn {
    let (width, height) = page.render_dimensions();
    let size = [f64::from(width) * MM, f64::from(height) * MM];
    let mut device = Collector { out: Drawn { size, ..Drawn::default() }, groups: Vec::new(), clips: Vec::new(), word: None };
    let bounds = Rect::new(0.0, 0.0, f64::from(width), f64::from(height));
    let mut context = Context::new(page.initial_transform(true).to_kurbo(), bounds, cache, pdf.xref(), InterpreterSettings::default());
    interpret_page(page, &mut context, &mut device);
    device.flush();
    let rounds = rounds(&device.out.lines);
    device.out.other = closed_rounds(std::mem::take(&mut device.out.other));
    device.out.other.extend(rounds);
    sheet_apart(&mut device.out.lines, size);
    device.out
}

/// A number on a dimension line and the length between its marks.
struct Measured {
    from: P,
    to: P,
    at: P,
    written: std::string::String,
    /// Millimetres of the building in a millimetre of paper.
    ratio: f64,
    /// Both ends are marks across the line, not merely its ends.
    marked: bool,
}

/// Only a number: `3600`, `3 600`, `3,60`, `12' - 6"`. The second is its value in millimetres.
fn size_mm(text: &str) -> Option<f64> {
    if let Some(mm) = crate::dimensions::feet_mm(text) {
        return Some(mm);
    }
    let text: std::string::String = text.chars().filter(|c| !c.is_whitespace()).map(|c| if c == ',' { '.' } else { c }).collect();
    if text.is_empty() || !text.chars().all(|c| c.is_ascii_digit() || c == '.') {
        return None;
    }
    let value: f64 = text.parse().ok().filter(|v| *v > 0.0)?;
    // `3.60` is in metres.
    Some(if text.split_once('.').is_some_and(|(_, d)| d.len() >= 2) && value < 1000.0 { value * 1000.0 } else { value })
}

fn measured(drawn: &Drawn) -> Vec<Measured> {
    let mut out = Vec::new();
    for t in &drawn.texts {
        let Some(value) = size_mm(&t.value).filter(|_| t.value.len() <= 16) else { continue };
        let middle = [t.at[0] + t.dir[0] * t.width / 2.0, t.at[1] + t.dir[1] * t.width / 2.0];
        let normal = [-t.dir[1], t.dir[0]];
        // The dimension line runs just under its number.
        let under = drawn.lines.iter().filter_map(|l| {
            let way = sub(l.b, l.a);
            let long = way[0].hypot(way[1]);
            let rise = dot(sub(middle, l.a), normal);
            let along = dot(sub(middle, l.a), way) / long;
            (cross(way, t.dir).abs() < 0.01 * long && (-0.1 * t.height..=1.6 * t.height).contains(&rise) && (0.0..=long).contains(&along)).then_some((rise, l))
        });
        let Some((rise, _)) = under.min_by(|a, b| a.0.total_cmp(&b.0)) else { continue };
        let base = [middle[0] - normal[0] * rise, middle[1] - normal[1] * rise];
        // Stations along the line, from the middle of the number: slanted ticks first, then any marks across it, for axes and
        // lines of other dimensions cross it too, then ends of its pieces.
        let mut ticks: [Option<f64>; 2] = [None; 2];
        let mut marks: [Option<f64>; 2] = [None; 2];
        let mut ends: [Option<f64>; 2] = [None; 2];
        let nearer = |slot: &mut [Option<f64>; 2], s: f64| {
            let side = usize::from(s > 0.0);
            if s.abs() > 0.2 && slot[side].is_none_or(|old: f64| s.abs() < old.abs()) {
                slot[side] = Some(s);
            }
        };
        for l in &drawn.lines {
            let (a, b) = (sub(l.a, base), sub(l.b, base));
            let (oa, ob) = (cross(t.dir, a), cross(t.dir, b));
            if oa.abs() < 0.05 && ob.abs() < 0.05 {
                nearer(&mut ends, dot(a, t.dir));
                nearer(&mut ends, dot(b, t.dir));
            } else if oa.min(ob) <= 0.05 && oa.max(ob) >= -0.05 && (oa - ob).abs() > 0.2 * (a[0] - b[0]).hypot(a[1] - b[1]) {
                let k = oa / (oa - ob);
                let station = dot(a, t.dir) + (dot(b, t.dir) - dot(a, t.dir)) * k;
                nearer(&mut marks, station);
                let (long, rise) = ((a[0] - b[0]).hypot(a[1] - b[1]), (oa - ob).abs());
                if (0.35..=0.65).contains(&k) && long <= TICK * t.height && (0.4..=0.92).contains(&(rise / long)) {
                    nearer(&mut ticks, station);
                }
            }
        }
        if ticks.iter().all(Option::is_some) {
            marks = ticks;
        }
        let (Some(low), Some(high)) = (marks[0].or(ends[0]), marks[1].or(ends[1])) else { continue };
        let at = |s: f64| [base[0] + t.dir[0] * s, base[1] + t.dir[1] * s];
        let long = high - low;
        if long > 0.5 {
            let marked = marks.iter().all(Option::is_some);
            out.push(Measured { from: at(low), to: at(high), at: middle, written: t.value.clone(), ratio: value / long, marked });
        }
    }
    out
}

/// A tick is not longer than so many heights of the number.
const TICK: f64 = 2.5;

/// The ratio that most dimensions agree on, made a usual scale when it is one, and how many agree.
fn agreed(all: &[Measured], labels: &[f64]) -> Option<(f64, usize)> {
    let all: Vec<&Measured> = all.iter().filter(|m| m.ratio >= LEAST_RATIO).collect();
    // A sheet in feet and inches writes its lengths so; its bare numbers are marks, counts and the like.
    let imperial: Vec<&Measured> = all.iter().copied().filter(|m| crate::dimensions::feet_mm(&m.written).is_some()).collect();
    let all = if imperial.len() >= AGREE { imperial } else { all };
    let near = |a: f64, b: f64| (a / b - 1.0).abs() <= AGREE_WITHIN;
    let count = |ratio: f64| all.iter().filter(|m| near(m.ratio, ratio)).count();
    let best = all.iter().map(|m| (all.iter().filter(|o| near(o.ratio, m.ratio)).count(), m.ratio)).max_by_key(|b| b.0)?;
    // Sections stand larger on a sheet than what it is about: the label is right when some dimensions prove it.
    if let [label] = *labels
        && count(label) >= AGREE.max(best.0 / 8)
    {
        return Some((label, count(label)));
    }
    // Two are enough when the label of the sheet says the same.
    let labelled = best.0 >= 2 && labels.iter().any(|l| (best.1 / l - 1.0).abs() <= 0.01);
    // Between the walls of a plan many numbers are measured to a wrong line, each to its own.
    let other = all.iter().filter(|m| !near(m.ratio, best.1)).map(|m| all.iter().filter(|o| near(o.ratio, m.ratio)).count()).max().unwrap_or(0);
    let many = best.0 >= 3 * AGREE && best.0 >= 3 * other;
    if !labelled && !many && (best.0 < AGREE || best.0 * 3 < all.len()) {
        return None;
    }
    let mut same: Vec<f64> = all.iter().map(|m| m.ratio).filter(|r| near(*r, best.1)).collect();
    same.sort_by(f64::total_cmp);
    let middle = same[same.len() / 2];
    let usual = USUAL.into_iter().chain(SELDOM).find(|u| (middle / u - 1.0).abs() <= 0.01);
    Some((usual.unwrap_or(middle), best.0))
}

/// Another scale of the same sheet, that of its details, and how many dimensions agree on it.
fn second(all: &[Measured], scale: f64) -> Option<(f64, usize)> {
    let near = |a: f64, b: f64| (a / b - 1.0).abs() <= AGREE_WITHIN;
    let usual = USUAL.into_iter().filter(|u| !near(*u, scale)).map(|u| (u, all.iter().filter(|m| near(m.ratio, u)).count()));
    usual.max_by_key(|u| u.1).filter(|u| u.1 >= 2 * AGREE && 4 * u.1 >= all.len())
}

/// The scales that the sheet itself claims: `1:100`, `1 : 50`.
fn labelled(texts: &[Text]) -> Vec<f64> {
    let mut out: Vec<f64> = texts
        .iter()
        .filter_map(|t| {
            let rest = t.value.split_once("1:").or_else(|| t.value.split_once("1 :"))?.1.trim_start();
            let number: std::string::String = rest.replace(',', ".").chars().take_while(|c| c.is_ascii_digit() || *c == '.').collect();
            number.trim_end_matches('.').parse::<f64>().ok().filter(|v| USUAL.contains(v))
        })
        .collect();
    out.sort_by(f64::total_cmp);
    out.dedup();
    out
}

fn open(bytes: &[u8]) -> Result<Pdf, ReadError> {
    Pdf::new(bytes.to_vec()).map_err(|e| ReadError::new(format!("The PDF did not open: the file is spoilt or protected by a password ({e:?}).")))
}

/// A page as it was read, before the unit of the file is known.
struct Read {
    size: P,
    /// In millimetres of paper.
    entities: Vec<Entity>,
    dimensions: Vec<Measured>,
    /// Millimetres of the building in one of paper and how many dimensions agree on it.
    scale: Option<(f64, usize)>,
    /// The scales written on the page.
    labels: Vec<f64>,
    is_scan: bool,
    /// What else is to be said about it.
    notes: Vec<std::string::String>,
}

impl Read {
    fn new(page: Drawn) -> Self {
        let (dimensions, labels) = (measured(&page), labelled(&page.texts));
        let is_scan = page.images_mm2 > 0.5 * page.size[0] * page.size[1] && page.lines.len() < 50;
        let mut notes = Vec::new();
        if page.unknown_glyphs > 0 {
            notes.push(format!("letters that have no code in the font and cannot be read: {}", page.unknown_glyphs));
        }
        if page.images_mm2 > 0.0 && !is_scan {
            notes.push("the sheet has pictures placed on it, nothing is read from them".to_owned());
        }
        if page.cut_short {
            notes.push(format!("the sheet is too large, the first {MAX_ENTITIES} objects were read"));
        }
        let scale = agreed(&dimensions, &labels);
        if let Some((main, (other, agree))) = scale.and_then(|(main, _)| Some((main, second(&dimensions, main)?))) {
            let way = if main > other { ("larger", main / other) } else { ("smaller", other / main) };
            notes.push(format!("a part of the sheet is drawn at 1:{} (dimensions that agree: {agree}), in the model it is {} times {} than in reality", short(other), short(way.1), way.0));
        }
        Read { size: page.size, scale, entities: entities(page), dimensions, labels, is_scan, notes }
    }

    /// The only scale that is written on it.
    fn label(&self) -> Option<f64> {
        if let [one] = self.labels[..] { Some(one) } else { None }
    }
}

pub fn read(bytes: &[u8]) -> Result<Document, ReadError> {
    let pdf = open(bytes)?;
    let cache = InterpreterCache::new();
    if pdf.pages().is_empty() {
        return Err(ReadError::new("The PDF has no pages."));
    }
    let mut pages: Vec<Read> = Vec::new();
    let mut objects = 0;
    for page in pdf.pages().iter() {
        if objects > MOST_IN_FILE {
            break;
        }
        pages.push(Read::new(collect(&pdf, page, &cache)));
        objects += pages.last().map_or(0, |p| p.entities.len());
    }
    let (all, count) = (pdf.pages().len(), pages.len());
    // Nobody draws in 1:1.28: a few numbers agree on it by chance, unless the whole set was printed to fit its paper.
    let is_usual = |ratio: f64| USUAL.into_iter().chain(SELDOM).any(|u| (ratio / u - 1.0).abs() <= 0.01);
    let by_chance = |ratio: f64, agree: usize| agree < 3 * AGREE && !is_usual(ratio);
    // The page with the most agreeing dimensions gives the unit of the file; others are brought to it.
    let main = pages.iter().enumerate().rev().filter_map(|(i, p)| Some((i, p.scale?))).max_by_key(|(_, s)| (!by_chance(s.0, s.1), s.1)).map(|(i, s)| (i, s.0));
    // A set that was printed smaller than it was drawn is so on every page.
    let printed = main.map_or(1.0, |(i, ratio)| pages[i].label().map_or(1.0, |label| ratio / label));
    if main.is_some_and(|(_, ratio)| is_usual(ratio / printed)) {
        pages.iter_mut().filter(|p| p.scale.is_some_and(|(ratio, agree)| by_chance(ratio / printed, agree))).for_each(|p| p.scale = None);
    }
    let mut document = Document { scale: main.map(|m| m.1), printed: true, pdf: Some(bytes.to_vec()), scan: pages.iter().all(|p| p.is_scan), ..Document::default() };
    let mut x = 0.0;
    for (i, page) in pages.into_iter().enumerate() {
        let mut notes = Vec::new();
        let of_label = page.label().filter(|_| page.scale.is_none() && !page.is_scan).zip(main).map(|(label, _)| label * printed);
        if page.is_scan {
            notes.push("this is a scan, a picture without drawing lines: walls and dimensions cannot be read from it, look at it with drawing_view".to_owned());
        } else if let Some((ratio, agree)) = page.scale {
            let how_many = if count == 1 { format!(": {agree} of {} agree", page.dimensions.len()) } else { std::string::String::new() };
            notes.push(format!("scale 1:{} by the dimensions on the sheet{how_many}", short(ratio)));
            if !page.labels.is_empty() && !page.labels.iter().any(|l| (l / ratio - 1.0).abs() < 0.01) {
                let written: Vec<_> = page.labels.iter().map(|l| format!("1:{}", short(*l))).collect();
                notes.push(format!("the sheet says {}, but the dimensions give 1:{}", written.join(", "), short(ratio)));
            }
        } else if let Some(ratio) = of_label {
            notes.push(format!("the scale 1:{} is taken from the words on the sheet: the dimensions do not prove it", short(ratio)));
        } else if let Some((m, ratio)) = main {
            notes.push(format!("the dimensions do not prove the scale, 1:{} is taken as on page {}", short(ratio), m + 1));
        } else {
            let hint = match page.label() {
                Some(one) => format!("The sheet says 1:{0}: if the words are right, set mm_per_unit = {0}", short(one)),
                None => "Set mm_per_unit: how many millimetres of the building are in one millimetre of the sheet".to_owned(),
            };
            notes.push(format!("the dimensions do not prove the scale (dimensions written on lines: {}). {hint}", page.dimensions.len()));
        }
        notes.extend(page.notes);

        let own = page.scale.map(|s| s.0).or(of_label);
        let factor = own.zip(main).map_or(1.0, |(own, (_, main))| own / main);
        let marked = page.dimensions.iter().filter(|m| m.marked && page.scale.is_some_and(|s| (0.7..1.4).contains(&(m.ratio / s.0))));
        for m in marked {
            let place = |p: P| [p[0] * factor + x, p[1] * factor];
            let dimension = Entity::new("DIMENSION").with(8, "dimensions").with(70, 1.0).at(13, &place(m.from)).at(14, &place(m.to)).at(11, &place(m.at)).with(1, m.written.as_str());
            document.entities.push(dimension);
        }
        let edges = Extents { min_mm: [0.0, 0.0], max_mm: page.size };
        document.sheets.push(Sheet { name: format!("Page {}", i + 1), mm: 1.0, paper: Some(edges), entities: page.entities, laid: Some(Laid { scale: factor, left: x, notes }) });
        x += page.size[0] * factor + PAGE_GAP;
    }
    if all > count {
        document.notes.push(format!("the file has {all} pages, the first {count} were read: there are too many objects further on, split the file"));
    }
    if count > 1 {
        document.notes.push("the pages stand side by side in the model, from left to right; take the one you need by area_mm from parts or look at the sheet 'Page N'".to_owned());
    }
    Ok(document)
}

fn short(ratio: f64) -> std::string::String {
    if (ratio - ratio.round()).abs() < 1e-6 { format!("{ratio:.0}") } else { format!("{ratio:.2}") }
}

/// All that the page draws, in millimetres of paper.
fn entities(page: Drawn) -> Vec<Entity> {
    let mut out = page.other;
    out.reserve_exact(page.lines.len() + page.texts.len());
    // There are many of them: no more memory than they need.
    out.extend(page.lines.into_iter().map(|l| Entity { kind: "LINE".to_owned(), pairs: vec![(8, l.layer.as_str().into()), (10, l.a[0].into()), (20, l.a[1].into()), (11, l.b[0].into()), (21, l.b[1].into())], children: Vec::new() }));
    out.extend(page.texts.into_iter().map(|t| {
        let turn = t.dir[1].atan2(t.dir[0]).to_degrees();
        Entity::new("TEXT").with(8, t.layer.as_str()).with(1, t.value.as_str()).at(10, &t.at).with(40, t.height).with(50, turn)
    }));
    out
}

/// The page as it is printed, in RGBA; `scale` is pixels in a millimetre of paper.
pub fn page_image(bytes: &[u8], page: usize, scale: f64) -> Result<(u32, u32, Vec<u8>), ReadError> {
    let pdf = open(bytes)?;
    let page = pdf.pages().get(page).ok_or_else(|| ReadError::new("There is no such page."))?;
    let k = (scale * MM) as f32;
    let settings = PixmapSettings { x_scale: k, y_scale: k, bg_color: WHITE };
    let map = render(page, &RenderCache::new(), &InterpreterSettings::default(), &RenderSettings::default(), &settings);
    Ok((u32::from(map.width()), u32::from(map.height()), map.data_as_u8_slice().to_vec()))
}

pub fn is_pdf(bytes: &[u8]) -> bool {
    bytes[..bytes.len().min(1024)].windows(5).any(|w| w == b"%PDF-")
}
