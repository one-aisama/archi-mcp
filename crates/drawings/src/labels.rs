//! Which opening a mark, a size or a height belongs to: by where it is written, by its leader, by the circle it stands in.

use std::collections::{BTreeMap, BTreeSet};

use crate::label::{self, SAME_MM, Said};
use crate::marks::{self, Sign};
use crate::scene::{Leader, Note, Scene, Segment};
use crate::tables::{self, Listed, Table};
use crate::walls::{Doubt, Wall, cross, dot, sub};
use crate::{Axis, Marked, Request, round};

/// Key of an opening: the wall and its gap.
pub type Place = (usize, usize);

/// Words stand so far from their opening across the wall, and so far past its edge along the wall.
const BESIDE_MM: f64 = 1000.0;
const PAST_MM: f64 = 500.0;
/// Words without a mark must stand closer.
const NEAR_MM: f64 = 600.0;
/// An arrow points at the opening itself or at the leaf of its door, which is no wider than this.
const TIP_MM: f64 = 300.0;
const TIP_PAST_MM: f64 = 100.0;
const LEAF_MM: f64 = 1600.0;
/// A leader is not longer, in heights of its text; the line from a circle, in its radii.
const LEADER: f64 = 40.0;
const FROM_RING: f64 = 12.0;
/// Such a share of the numbers in like circles stands at openings when they are marks of openings and not of rooms; less
/// of them when the schedule has the number.
const MOSTLY: f64 = 0.75;
const KNOWN: f64 = 0.5;

/// Rows of the schedules of windows and doors by the keys of their marks, each with the place of its table when that
/// stands in the model.
#[derive(Default)]
pub struct Schedule(BTreeMap<String, Vec<Row>>);

type Row = (Listed, Option<[f64; 2]>);

impl Schedule {
    pub fn new(tables: &[Table]) -> Self {
        let mut out = Self::default();
        for table in tables {
            let at = table.sheet.is_none().then(|| [0, 1].map(|k| (table.area_mm.min_mm[k] + table.area_mm.max_mm[k]) / 2.0));
            for row in tables::openings(std::slice::from_ref(table)) {
                out.0.entry(row.key.clone()).or_default().push((row, at));
            }
        }
        out
    }

    fn has(&self, key: &str) -> bool {
        self.0.contains_key(key)
    }

    /// The row of the nearest table, those on sheets last, and whether another table says otherwise.
    fn of(&self, key: &str, at: [f64; 2], drawn_mm: f64) -> Option<(&Listed, bool)> {
        let rows = self.0.get(key)?;
        let away = |r: &&Row| r.1.map_or(f64::MAX, |p| far(p, at));
        let row = &rows.iter().min_by(|a, b| away(a).total_cmp(&away(b)))?.0;
        let size = |r: &Listed| r.size.and_then(|s| s.at(drawn_mm));
        let own = size(row);
        Some((row, rows.iter().filter_map(|r| size(&r.0)).any(|s| own.is_some_and(|o| o != s))))
    }
}

pub struct Label<'a> {
    note: &'a Note,
    pub said: Said,
    /// Where its leaders point; empty when it stands at its opening itself.
    tips: Vec<[f64; 2]>,
    /// Ends of what may be leaders drawn by plain lines.
    drawn: Vec<[f64; 2]>,
    /// A number in a circle, by the radius: it may be the mark of a door, the number of a room or an axis.
    ring: Option<f64>,
    /// The line from the circle was taken for an axis.
    axis: bool,
}

impl Label<'_> {
    /// Its place in the mind of the reader: what it points at, or itself.
    fn points(&self) -> &[[f64; 2]] {
        if self.tips.is_empty() { std::slice::from_ref(&self.note.frame.middle) } else { &self.tips }
    }

    /// The signs of an opening for the search of breaks in walls.
    pub fn signs(&self) -> impl Iterator<Item = Sign> {
        let sure = self.said.sure && self.ring.is_none();
        let points = self.points().iter().chain(&self.drawn).filter(move |_| sure);
        points.map(|&at| Sign::of_mark(at, &self.note.item.layer, self.said.usage))
    }
}

/// `skipped` are notes that stand in tables and stamps.
pub fn collect<'a>(scene: &'a Scene, request: &Request, axes: &[Axis], listed: &Schedule, skipped: &dyn Fn(&Note) -> bool) -> Vec<Label<'a>> {
    let on = |layers: &[String], layer: &str| layers.iter().any(|l| l.to_lowercase() == layer.to_lowercase());
    let asked = |layer: &str| on(&request.opening_layers, layer);
    let mut out = Vec::new();
    for note in scene.notes.iter().filter(|n| (asked(&n.item.layer) || !scene.is_hidden(&n.item.layer)) && !skipped(n)) {
        let text = &note.item.text;
        let known = asked(&note.item.layer) || marks::is_about_openings(&note.item.layer) || listed.has(&label::key(text));
        let said = label::read(text, known);
        let numbered = said.is_none() && text.chars().count() <= 4 && text.starts_with(|c: char| c.is_ascii_digit()) && text.chars().all(char::is_alphanumeric);
        if said.is_some() || numbered {
            out.push(Label { note, said: said.unwrap_or_default(), tips: Vec::new(), drawn: Vec::new(), ring: None, axis: false });
        }
    }
    let rings = Rings::new(scene);
    out.retain_mut(|label| {
        let ring = rings.around(label.note);
        if label.said == Said::default() {
            let Some((at, radius)) = ring else { return false };
            let text = label.note.item.text.clone();
            label.axis = axes.iter().any(|a| a.name == text && ends_at(a, at, radius));
            label.said.mark = Some(label::Mark { key: label::key(&text), text });
            label.ring = Some(radius);
        }
        label.tips = pointed(label.note, ring, &scene.leaders, scene);
        true
    });
    // The faces of walls and the edges of openings run beside texts too.
    let drawn = |s: &&Segment| !s.hatch && !scene.is_hidden(&s.layer) && !asked(&s.layer) && !on(&request.wall_layers, &s.layer) && s.block.as_deref().and_then(marks::by_name).is_none();
    let lines: Vec<&Segment> = scene.segments.iter().filter(drawn).collect();
    for label in out.iter_mut().filter(|l| l.tips.is_empty() && (l.said.sure || l.ring.is_some())) {
        label.drawn = by_lines(label.note, rings.around(label.note), &lines);
    }
    out
}

fn ends_at(axis: &Axis, at: [f64; 2], radius: f64) -> bool {
    [axis.from_mm, axis.to_mm].iter().any(|&p| (far(p, at) - radius).abs() <= radius * 0.2)
}

/// Circles by their middles, to find the one around a text.
struct Rings {
    /// Sorted by the first coordinate.
    circles: Vec<([f64; 2], f64)>,
    widest: f64,
}

impl Rings {
    fn new(scene: &Scene) -> Self {
        let mut circles: Vec<_> = scene.circles.iter().filter(|c| !scene.is_hidden(&c.2)).map(|c| (c.0, c.1)).collect();
        circles.sort_by(|a, b| a.0[0].total_cmp(&b.0[0]));
        let widest = circles.iter().map(|c| c.1).fold(0.0, f64::max);
        Rings { circles, widest }
    }

    /// The smallest circle that the text stands in the middle of.
    fn around(&self, note: &Note) -> Option<([f64; 2], f64)> {
        let (at, height) = (note.frame.middle, note.height_mm);
        let far = self.widest.min(height * 4.0);
        let from = self.circles.partition_point(|c| c.0[0] < at[0] - far);
        let near = self.circles[from..].iter().take_while(|c| c.0[0] <= at[0] + far);
        let fits = |c: &&([f64; 2], f64)| (0.6..=4.0).contains(&(c.1 / height)) && (c.0[0] - at[0]).hypot(c.0[1] - at[1]) <= c.1 * 0.5 && note.frame.width_mm <= c.1 * 2.6;
        near.filter(fits).min_by(|a, b| a.1.total_cmp(&b.1)).copied()
    }
}

fn middle_of(a: [f64; 2], b: [f64; 2], p: [f64; 2]) -> [f64; 2] {
    let way = sub(b, a);
    let long = dot(way, way);
    let t = if long > 0.0 { (dot(sub(p, a), way) / long).clamp(0.0, 1.0) } else { 0.0 };
    [a[0] + way[0] * t, a[1] + way[1] * t]
}

fn far(a: [f64; 2], b: [f64; 2]) -> f64 {
    (a[0] - b[0]).hypot(a[1] - b[1])
}

/// The arrows of the leaders that end at the text, at its shelf or at the circle around it.
fn pointed(note: &Note, ring: Option<([f64; 2], f64)>, leaders: &[Leader], scene: &Scene) -> Vec<[f64; 2]> {
    let height = note.height_mm;
    let mut out: Vec<[f64; 2]> = Vec::new();
    for l in leaders.iter().filter(|l| !scene.is_hidden(&l.layer)) {
        let [.., before, end] = l.points[..] else { continue };
        let at_ring = ring.is_some_and(|(at, radius)| (far(at, end) - radius).abs() <= radius * 0.15);
        let shelf = middle_of(before, end, note.frame.middle);
        if !at_ring && note.frame.distance(end) > height && note.frame.distance(shelf) > height * 0.8 {
            continue;
        }
        // The shelf of a multileader is a piece by itself: the lines end where it begins.
        let joint = height.max(1.0) * 0.05;
        let begin = l.points[0];
        let parts: Vec<_> = leaders.iter().filter(|o| far(o.points[o.points.len() - 1], begin) <= joint && far(o.points[0], begin) > joint).collect();
        let tips = if parts.is_empty() { vec![begin] } else { parts.iter().map(|o| o.points[0]).collect() };
        out.extend(tips.into_iter().filter(|t| note.frame.distance(*t) > height));
    }
    // A part of a leader that has a shelf ends near the text too.
    out.sort_by(|a, b| a[0].total_cmp(&b[0]).then(a[1].total_cmp(&b[1])));
    out.dedup_by(|a, b| far(*a, *b) < 1.0);
    out
}

/// Leaders drawn by plain lines: a line from the circle, or a shelf under the words and a line from its end.
fn by_lines(note: &Note, ring: Option<([f64; 2], f64)>, lines: &[&Segment]) -> Vec<[f64; 2]> {
    let (frame, height) = (note.frame, note.height_mm);
    if height <= 0.0 {
        return Vec::new();
    }
    if let Some((at, radius)) = ring {
        let from_ring = |a: [f64; 2], b: [f64; 2]| (far(at, a) - radius).abs() <= radius * 0.1 && far(at, b) > radius * 1.2 && far(a, b) <= radius * FROM_RING;
        return lines.iter().filter_map(|s| if from_ring(s.a, s.b) { Some(s.b) } else { from_ring(s.b, s.a).then_some(s.a) }).collect();
    }
    let longest = height * LEADER;
    let reach = frame.width_mm + 2.0 * height;
    let is_shelf = |s: &&&Segment| {
        let (a, b) = (sub(s.a, frame.middle), sub(s.b, frame.middle));
        if a[0].abs().max(a[1].abs()) > reach + height || b[0].abs().max(b[1].abs()) > reach + height {
            return false;
        }
        let long = far(s.a, s.b);
        let off = [a, b].map(|p| cross(frame.along, p).abs());
        let beside = off.iter().all(|o| (frame.height_mm / 2.0 - height * 0.1..=frame.height_mm / 2.0 + height).contains(o)) && (off[0] - off[1]).abs() <= long * 0.02;
        let (low, high) = (dot(a, frame.along).min(dot(b, frame.along)), dot(a, frame.along).max(dot(b, frame.along)));
        let common = high.min(frame.width_mm / 2.0) - low.max(-frame.width_mm / 2.0);
        long > height && beside && common >= 0.5 * long.min(frame.width_mm)
    };
    let mut out = Vec::new();
    for shelf in lines.iter().filter(is_shelf) {
        for end in [shelf.a, shelf.b] {
            let joined = |p: [f64; 2]| far(p, end) <= height * 0.2;
            for s in lines {
                let (near, tip) = if joined(s.a) { (s.a, s.b) } else if joined(s.b) { (s.b, s.a) } else { continue };
                let long = far(near, tip);
                let turned = cross(frame.along, sub(tip, near)).abs() > long * 0.1;
                if turned && long > height * 0.5 && long <= longest {
                    out.push(tip);
                }
            }
        }
    }
    out
}

/// How far a point is from an opening: along the wall past its edge and across the wall.
fn from_opening(wall: &Wall, gap: (f64, f64), p: [f64; 2]) -> (f64, f64) {
    let along = wall.axis.t(p);
    let across = (wall.axis.off(p) - wall.middle()).abs() - wall.thickness() / 2.0;
    ((gap.0 - along).max(along - gap.1).max(0.0), across.max(0.0))
}

/// Openings with what is written at each, by the number of the label, the nearest first.
#[derive(Default)]
pub struct Given {
    pub labels: BTreeMap<Place, Vec<usize>>,
}

/// What a label takes: an opening has one mark, one size and one height.
fn kinds(said: &Said) -> [bool; 3] {
    [said.mark.is_some(), said.size.is_some(), said.height_mm.is_some() || said.bottom_mm.is_some()]
}

pub fn assign(walls: &[Wall], labels: &[Label], listed: &Schedule, doubts: &mut Vec<Doubt>) -> Given {
    let gaps: Vec<(Place, &Wall, (f64, f64))> = walls.iter().enumerate().flat_map(|(i, w)| w.gaps.iter().enumerate().filter(|(_, g)| !g.outer).map(move |(j, g)| ((i, j), w, g.t))).collect();
    let numbered = numbers(labels, &gaps, listed);
    let mut pairs: Vec<(f64, usize, usize, usize)> = Vec::new();
    for (l, label) in labels.iter().enumerate() {
        if label.ring.is_some() && !numbered.contains(&l) {
            continue;
        }
        // A line may run past the words by chance, so where they stand means more; a circle is made for its line.
        let here = if label.tips.is_empty() { beside(label, &gaps) } else { Vec::new() };
        let led = if here.is_empty() || label.ring.is_some() { tips_at(label, &gaps) } else { Vec::new() };
        if led.iter().all(Vec::is_empty) {
            pairs.extend(here.into_iter().map(|(d, g)| (d, l, 0, g)));
        }
        for (tip, near) in led.iter().enumerate() {
            pairs.extend(near.iter().map(|&(d, g)| (d, l, tip, g)));
        }
    }
    pairs.sort_by(|a, b| a.0.total_cmp(&b.0).then(a.1.cmp(&b.1)));
    let mut given: BTreeMap<Place, Vec<usize>> = BTreeMap::new();
    let mut done: BTreeSet<(usize, usize)> = BTreeSet::new();
    let mut crowded: BTreeMap<usize, Place> = BTreeMap::new();
    for (_, l, tip, g) in pairs {
        if done.contains(&(l, tip)) {
            continue;
        }
        let place = gaps[g].0;
        let here = given.entry(place).or_default();
        let taken = here.iter().any(|&o| kinds(&labels[o].said).iter().zip(kinds(&labels[l].said)).any(|(a, b)| *a && b));
        if taken {
            crowded.entry(l).or_insert(place);
            continue;
        }
        here.push(l);
        done.insert((l, tip));
    }
    given.retain(|_, labels| !labels.is_empty());
    let placed: BTreeSet<usize> = done.iter().map(|d| d.0).collect();
    let mut lost: Vec<&Label> = Vec::new();
    for (l, label) in labels.iter().enumerate().filter(|(l, label)| !placed.contains(l) && label.ring.is_none()) {
        match crowded.get(&l) {
            Some(place) => {
                let owner = given[place].iter().find_map(|&o| labels[o].said.mark.as_ref());
                if let (Some(owner), Some(own)) = (owner, &label.said.mark)
                    && owner.key != own.key
                {
                    let (wall, gap) = (&walls[place.0], walls[place.0].gaps[place.1].t);
                    let what = format!("the opening has two marks, '{}' and '{}': the user decides which of them is its own", owner.text, own.text);
                    doubts.push(Doubt::new(wall.point((gap.0 + gap.1) / 2.0), &label.note.item.layer, what));
                }
            }
            None if label.said.sure => lost.push(label),
            None => {}
        }
    }
    let name = |label: &Label| label.said.mark.as_ref().map_or("", |m| m.text.as_str()).to_owned();
    let several = lost.iter().map(|l| name(l)).collect::<BTreeSet<_>>().len() > LOST_NAMED;
    for label in lost {
        let named = Some(name(label)).filter(|n| !several && !n.is_empty()).map_or(String::new(), |n| format!(": '{n}'"));
        doubts.push(Doubt::new(label.points()[0], &label.note.item.layer, format!("{LOST}{named}")));
    }
    Given { labels: given }
}

pub const LOST: &str = "a window or a door is marked here, but no opening was found in the wall";
/// More of them are told together.
const LOST_NAMED: usize = 5;

/// Openings that each leader of the label points at, with the distances. The line of an axis may end at a wall beside an
/// opening: what looks like an axis is a leader only when it ends well inside of the opening.
fn tips_at(label: &Label, gaps: &[(Place, &Wall, (f64, f64))]) -> Vec<Vec<(f64, usize)>> {
    let near = |&tip: &[f64; 2]| {
        let hit = gaps.iter().enumerate().filter_map(|(g, (_, wall, gap))| {
            let leaf = Some(gap.1 - gap.0).filter(|wide| *wide <= LEAF_MM);
            let inside = (gap.0 + TIP_PAST_MM, gap.1 - TIP_PAST_MM);
            let (past, beside) = from_opening(wall, if label.axis { inside } else { *gap }, tip);
            let most = if label.axis { 0.0 } else { TIP_PAST_MM };
            (past <= most && beside <= leaf.map_or(TIP_MM, |l| TIP_MM.max(l))).then(|| (past.hypot(beside), g))
        });
        hit.collect::<Vec<_>>()
    };
    label.tips.iter().chain(&label.drawn).map(near).collect()
}

/// Openings that the label itself stands at.
fn beside(label: &Label, gaps: &[(Place, &Wall, (f64, f64))]) -> Vec<(f64, usize)> {
    let frame = label.note.frame;
    let size = label.said.size.filter(|_| label.said.mark.is_none() && label.said.height_mm.is_none());
    let height = label.note.height_mm;
    let reach = match label.ring {
        // A circle stands right beside its opening or has a line to it.
        Some(radius) => NEAR_MM.max(3.0 * height) + radius,
        None if label.said.mark.is_some() => BESIDE_MM.max(4.0 * height),
        None => NEAR_MM.max(3.0 * height),
    };
    let near = |(g, (_, wall, gap)): (usize, &(Place, &Wall, (f64, f64)))| {
        // Only the numbers of a size tell that they are about this opening.
        if size.is_some_and(|s| s.at(gap.1 - gap.0).is_none()) {
            return None;
        }
        let score = |p: [f64; 2]| {
            let (past, beside) = from_opening(wall, *gap, p);
            (past <= PAST_MM && beside <= reach).then(|| (1.5 * past).hypot(beside))
        };
        let nearest = (-2..=2).filter_map(|x| score(frame.at(f64::from(x) / 2.0, 0.0))).min_by(f64::total_cmp)?;
        let (past, aside) = from_opening(wall, *gap, frame.middle);
        Some((nearest + 0.1 * past.hypot(aside), g))
    };
    gaps.iter().enumerate().filter_map(near).collect()
}

/// Circles of one size on one layer: the label, whether it stands at an opening, whether the schedule knows it.
type Alike = BTreeMap<(String, i64), Vec<(usize, bool, bool)>>;

/// Numbers in circles that are marks of openings: the schedule knows them, their leaders point at openings, or like
/// circles stand mostly at openings.
fn numbers(labels: &[Label], gaps: &[(Place, &Wall, (f64, f64))], listed: &Schedule) -> BTreeSet<usize> {
    let mut out = BTreeSet::new();
    let mut alike: Alike = BTreeMap::new();
    for (l, label) in labels.iter().enumerate() {
        let Some(radius) = label.ring else { continue };
        let at_opening = !beside(label, gaps).is_empty();
        let pointing = tips_at(label, gaps).iter().any(|t| !t.is_empty());
        let known = label.said.mark.as_ref().is_some_and(|m| listed.has(&m.key));
        if pointing {
            out.insert(l);
        }
        // An axis crosses the walls beside openings.
        if label.axis {
            continue;
        }
        alike.entry((label.note.item.layer.clone(), (radius / 10.0).round() as i64)).or_default().push((l, at_opening || pointing, known));
    }
    for same in alike.values() {
        let here = same.iter().filter(|s| s.1).count();
        let share = here as f64 / same.len() as f64;
        let ours = |s: &&(usize, bool, bool)| s.1 && (here > 1 && share >= MOSTLY || s.2 && share >= KNOWN);
        out.extend(same.iter().filter(ours).map(|s| s.0));
    }
    out
}

/// What is known from everything written about an opening that is drawn so wide.
pub fn told(id: &str, labels: &[Label], here: &[usize], (at, drawn_mm): ([f64; 2], f64), listed: &Schedule, doubts: &mut Vec<Doubt>) -> Marked {
    let said = || here.iter().map(|&l| &labels[l].said);
    let mark = said().find_map(|s| s.mark.clone());
    let layer = here.first().map_or("", |&l| labels[l].note.item.layer.as_str());
    let row = mark.as_ref().and_then(|m| listed.of(&m.key, at, drawn_mm));
    let own = said().find_map(|s| s.size).and_then(|s| s.at(drawn_mm));
    let from_row = row.and_then(|r| r.0.size).and_then(|s| s.at(drawn_mm));
    let mut doubt = |what: String| doubts.push(Doubt::new(at, layer, what));
    let called = mark.as_ref().map_or(id.to_owned(), |m| format!("{id} '{}'", m.text));
    if row.is_some_and(|r| r.1) && own.is_none() {
        doubt(format!("opening {called}: the schedules of the file give this mark different sizes, the size of the one nearest to the plan is taken"));
    }
    if let (Some(a), Some(b)) = (own, from_row)
        && ((a.0 - b.0).abs() > SAME_MM || (a.1 - b.1).abs() > SAME_MM)
    {
        doubt(format!("opening {called}: {} is written beside it and {} in the schedule", times(a), times(b)));
    }
    let size = own.or(from_row);
    if let Some((width, _)) = size.filter(|s| (s.0 - drawn_mm).abs() > SAME_MM) {
        let place = if own.is_some() { "is labelled" } else { "is listed in the schedule" };
        doubt(format!("opening {called} {place} as {width:.0} mm wide, but {drawn_mm:.0} mm is drawn: the user decides which number is right"));
    }
    let written_height = said().find_map(|s| s.height_mm);
    if let Some((a, (_, b))) = written_height.zip(size).filter(|(a, (_, b))| (a - b).abs() > SAME_MM) {
        doubt(format!("opening {called}: its height is written both as {a:.0} and as {b:.0} mm"));
    }
    let height_mm = written_height.or(size.map(|s| s.1));
    let schedule = written_height.is_none() && own.is_none() && from_row.is_some();
    let mut written: Vec<String> = here.iter().map(|&l| labels[l].note.item.text.clone()).filter(|t| mark.as_ref().is_none_or(|m| m.text != *t)).collect();
    written.extend(row.map(|r| r.0.name.clone()).filter(|n| !n.is_empty()));
    Marked {
        opening: id.to_owned(),
        mark: mark.map(|m| m.text),
        width_mm: size.map(|s| round(s.0)),
        height_mm: height_mm.map(round),
        bottom_mm: said().find_map(|s| s.bottom_mm).map(round),
        schedule,
        written,
    }
}

fn times((width, height): (f64, f64)) -> String {
    format!("{width:.0}×{height:.0}")
}

/// The words that belong to openings.
pub fn used<'a>(labels: &'a [Label], given: &Given) -> Vec<&'a Note> {
    given.labels.values().flatten().map(|&l| labels[l].note).collect()
}

/// Numbers in circles that are not marks of openings: they may number the rooms.
pub fn other_numbers<'a>(labels: &'a [Label], given: &Given) -> Vec<&'a Note> {
    let used: BTreeSet<usize> = given.labels.values().flatten().copied().collect();
    labels.iter().enumerate().filter(|(l, label)| label.ring.is_some() && !label.axis && !used.contains(l)).map(|(_, label)| label.note).collect()
}

/// Whether what was taken for an axis is the line from a mark to its opening.
pub fn is_pointer(axis: &Axis, labels: &[Label], given: &Given) -> bool {
    given.labels.values().flatten().map(|&l| &labels[l]).any(|label| {
        let radius = label.ring.filter(|_| label.axis);
        radius.is_some_and(|r| label.note.item.text == axis.name && ends_at(axis, label.note.frame.middle, r))
    })
}

/// What the words say of the use of each opening.
pub fn uses(given: &Given, labels: &[Label]) -> impl Iterator<Item = (Place, archi_core::model::OpeningUse)> {
    let each = given.labels.iter().flat_map(|(&place, here)| here.iter().map(move |&l| (place, l)));
    each.filter_map(|(place, l)| Some((place, labels[l].said.usage?))).collect::<Vec<_>>().into_iter()
}
