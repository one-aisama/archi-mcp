//! Walls from face lines: pairs of parallel lines, then breaks, then ends.

mod bodies;
mod boxes;
mod faces;
mod joins;
mod leftovers;
mod pairing;

pub use faces::Axis;
pub use joins::{Gap, Wall};

use crate::Extents;
use crate::columns::Post;
use crate::scene::{Area, Segment};

/// Lines closer than this coincide.
pub const EPS: f64 = 0.5;
/// Pieces of one wall may be drawn so far aside of one another.
pub const SLOP_MM: f64 = 10.0;
/// Wider breaks are openings only when a window or a door is drawn there.
const WIDE_GAP_MM: f64 = 3000.0;
/// A frame stands in its opening with a rebate of a quarter of a brick at the most.
const REBATE_MM: f64 = 70.0;
/// A thicker body is not a frame of a window or a door.
const FRAME_MM: f64 = 100.0;
/// The signs of a window or a door cover so much of its frame.
const COVERED: f64 = 0.8;

pub struct Limits {
    pub min_mm: f64,
    pub max_mm: f64,
}

/// A place in the drawing that was not understood.
pub struct Doubt {
    pub at: [f64; 2],
    pub layer: String,
    pub what: String,
    /// The length of the line it is about; zero when it is about something else.
    pub long: f64,
}

impl Doubt {
    pub fn new(at: [f64; 2], layer: &str, what: impl Into<String>) -> Self {
        Doubt { at, layer: layer.to_owned(), what: what.into(), long: 0.0 }
    }
}

pub fn dot(a: [f64; 2], b: [f64; 2]) -> f64 {
    a[0] * b[0] + a[1] * b[1]
}

pub fn cross(a: [f64; 2], b: [f64; 2]) -> f64 {
    a[0] * b[1] - a[1] * b[0]
}

pub fn sub(a: [f64; 2], b: [f64; 2]) -> [f64; 2] {
    [a[0] - b[0], a[1] - b[1]]
}

/// Sorted union of intervals; those that touch are joined.
pub fn union(mut list: Vec<(f64, f64)>) -> Vec<(f64, f64)> {
    list.sort_by(|a, b| a.0.total_cmp(&b.0));
    let mut out: Vec<(f64, f64)> = Vec::new();
    for (a, b) in list {
        match out.last_mut() {
            Some(last) if a <= last.1 + EPS => last.1 = last.1.max(b),
            _ => out.push((a, b)),
        }
    }
    out
}

/// What is left of `from` after removing `taken`.
pub fn subtract(from: (f64, f64), taken: &[(f64, f64)]) -> Vec<(f64, f64)> {
    let mut left = from.0;
    let mut out = Vec::new();
    for &(a, b) in &union(taken.to_vec()) {
        if a > left + EPS && left < from.1 - EPS {
            out.push((left, a.min(from.1)));
        }
        left = left.max(b);
    }
    if left < from.1 - EPS {
        out.push((left, from.1));
    }
    out
}

/// Whether a door stands in this stretch beyond the end of the wall. All the walls are given with it.
pub type AtEnd<'a> = &'a dyn Fn(&Wall, (f64, f64), &[Wall]) -> bool;

/// Lines of windows along a direction: the offset of each and its stretch.
pub type Along<'a> = &'a dyn Fn(&Axis) -> Vec<(f64, (f64, f64))>;

/// The stations in a stretch where a line of any layer is drawn from face to face of a wall.
pub type Jambs<'a> = &'a dyn Fn(&Wall, (f64, f64)) -> Vec<f64>;

/// What makes an opening of a break in a wall.
#[derive(Clone, Copy, PartialEq)]
pub enum Proof {
    /// Any sign beside it.
    Near,
    /// A sign within the wall: only the sides of other walls close the break, as they close a hall.
    Inside,
    /// Signs that fill it: it is wide.
    Filled,
}

/// Whether the signs of a window or a door in a break of a wall are proof enough.
pub type Marked<'a> = &'a dyn Fn(&Wall, f64, f64, Proof) -> bool;

/// What the drawing says about openings.
pub struct Signs<'a> {
    pub in_break: Marked<'a>,
    /// Windows and doors drawn over a wall that runs on without a break.
    pub over: &'a dyn Fn(&Wall) -> Vec<(f64, f64)>,
    /// Whether a door stands between the end of a wall and the side of another one; its sign may belong to an opening of
    /// some other wall.
    pub at_end: AtEnd<'a>,
    /// Whether a door is drawn shut across the whole stretch along the line of a wall.
    pub shut: &'a dyn Fn(&Wall, (f64, f64)) -> bool,
    /// Windows stand between the faces of a wall.
    pub along: Along<'a>,
    pub jambs: Jambs<'a>,
    /// Whether something hatched otherwise than the walls stands at a point.
    pub other: &'a dyn Fn([f64; 2]) -> bool,
}

#[derive(Clone, Copy, PartialEq)]
enum Else {
    /// A frame, a sill or a rebate of a window or a door.
    Frame,
    /// An empty box between hatched bodies, with the lines of its faces.
    Opening,
    /// The same, with the sign of a window or a door in it.
    Marked,
    Stair,
}

/// A pair of lines on a wall layer that is something else.
pub struct Aside {
    dir: usize,
    offs: (f64, f64),
    t: (f64, f64),
    what: Else,
}

/// Two flights of one stair stand no further from one another.
const FLIGHTS_MM: f64 = 1500.0;

/// What a body takes between two stations and two offsets.
fn extents(axis: &Axis, t: (f64, f64), offs: (f64, f64)) -> Option<Extents> {
    Extents::of([(t.0, offs.0), (t.0, offs.1), (t.1, offs.0), (t.1, offs.1)].into_iter().map(|(t, off)| axis.point(t, off)))
}

fn asides(drawing: &faces::Drawing, walls: &[Wall], steps: &[pairing::Steps], signs: &Signs) -> Vec<Aside> {
    let length = |hatched: bool| walls.iter().filter(|w| w.hatched == hatched).map(|w| w.end - w.start).sum::<f64>();
    let hatching = length(true) > 2.0 * length(false);
    let mut out = Vec::new();
    for w in walls.iter().filter(|w| !w.hatched) {
        let host = |v: &Wall, p: (f64, f64)| {
            let across = v.dir == w.dir && v.offs != w.offs && v.offs.0 < w.offs.1 - EPS && v.offs.1 > w.offs.0 + EPS && (v.hatched || v.thickness() > w.thickness());
            across && v.gaps.iter().any(|g| p.0 >= g.t.0 - REBATE_MM && p.1 <= g.t.1 + REBATE_MM && (v.hatched || (signs.in_break)(v, g.t.0, g.t.1, Proof::Near)))
        };
        let thin = w.thickness() <= FRAME_MM;
        // Among hatched walls a bare box right at the end of one of them is the window itself.
        let goes_on = |v: &Wall| {
            let common = v.offs.1.min(w.offs.1) - v.offs.0.max(w.offs.0);
            let at_end = |p: &(f64, f64)| (p.1 - w.start).abs() <= REBATE_MM || (p.0 - w.end).abs() <= REBATE_MM;
            v.hatched && v.dir == w.dir && common >= 0.5 * v.thickness().min(w.thickness()) && v.pieces.iter().any(at_end)
        };
        let own = (thin || hatching && walls.iter().any(goes_on)) && {
            let drawn = (signs.over)(w).into_iter().chain(w.gaps.iter().map(|g| g.t).filter(|g| (signs.in_break)(w, g.0, g.1, Proof::Near)));
            drawn.map(|(a, b)| b - a).sum::<f64>() >= COVERED * (w.end - w.start)
                || thin && hatching && w.end - w.start <= WIDE_GAP_MM && (signs.in_break)(w, w.start, w.end, Proof::Near)
        };
        for &t in w.pieces.iter().filter(|t| t.1 > t.0) {
            let middle = w.point((t.0 + t.1) / 2.0);
            // Lines across a wall may be its hatch drawn by hand, but steps run on beyond it.
            let stair = steps.iter().any(|s| {
                let (along, off) = (drawing.dirs[s.dir].t(middle), drawing.dirs[s.dir].off(middle));
                along > s.t.0 && along < s.t.1 && off > s.offs[0] && off < s.offs[s.offs.len() - 1] && s.t.1 - s.t.0 > w.thickness() * 1.2
            });
            // The upper flight is cut: two of its steps by themselves look like a wall. They are as wide as those beside them.
            let lone = hatching && steps.iter().any(|s| {
                let step = (s.offs[s.offs.len() - 1] - s.offs[0]) / (s.offs.len() - 1) as f64;
                let alike = (0.85..=1.15).contains(&(w.thickness() / step)) && t.1 - t.0 <= 1.3 * (s.t.1 - s.t.0);
                let (own, other) = (extents(&drawing.dirs[w.dir], t, w.offs), extents(&drawing.dirs[s.dir], s.t, (s.offs[0], s.offs[s.offs.len() - 1])));
                let Some((own, other)) = own.zip(other) else { return false };
                alike && (0..2).all(|k| own.min_mm[k] - other.max_mm[k] <= FLIGHTS_MM && other.min_mm[k] - own.max_mm[k] <= FLIGHTS_MM)
            });
            let what = match () {
                _ if own || walls.iter().any(|v| host(v, t)) => Some(Else::Frame),
                _ => (stair || lone).then_some(Else::Stair),
            };
            out.extend(what.map(|what| Aside { dir: w.dir, offs: w.offs, t, what }));
        }
    }
    out
}

/// An opening with other walls standing in it along the same line, as one in concrete filled up with bricks is.
pub struct Filled {
    /// The wall and its gap.
    pub place: (usize, usize),
    pub by: Vec<usize>,
    /// Openings of those walls in it.
    pub inner: Vec<(usize, usize)>,
    /// The longest stretch that is left free.
    pub free_mm: f64,
}

pub fn filled(walls: &[Wall]) -> Vec<Filled> {
    let mut out = Vec::new();
    for (i, wall) in walls.iter().enumerate() {
        for (j, gap) in wall.gaps.iter().enumerate() {
            let within = |o: &Wall| -> Vec<(f64, f64)> {
                let in_line = o.dir == wall.dir && o.offs.0 < wall.offs.1 - EPS && o.offs.1 > wall.offs.0 + EPS;
                let parts = o.pieces.iter().filter(|_| in_line).map(|p| (p.0.max(gap.t.0), p.1.min(gap.t.1)));
                parts.filter(|p| p.1 - p.0 > SLOP_MM).collect()
            };
            let (by, parts): (Vec<usize>, Vec<_>) = (0..walls.len()).filter(|&k| k != i).map(|k| (k, within(&walls[k]))).filter(|(_, parts)| !parts.is_empty()).unzip();
            if !by.is_empty() {
                let holds = |t: (f64, f64)| t.0 >= gap.t.0 - SLOP_MM && t.1 <= gap.t.1 + SLOP_MM;
                let inner = by.iter().flat_map(|&k| walls[k].gaps.iter().enumerate().filter(|(_, g)| holds(g.t)).map(move |(n, _)| (k, n))).collect();
                let free = subtract(gap.t, &parts.concat()).iter().map(|p| p.1 - p.0).fold(0.0, f64::max);
                out.push(Filled { place: (i, j), by, inner, free_mm: free });
            }
        }
    }
    out
}

/// The edge of an opening is the line across the wall that is this close to the end of its sign.
const JAMB_REACH_MM: f64 = 100.0;

pub struct Found {
    pub walls: Vec<Wall>,
    pub doubts: Vec<Doubt>,
    /// Hatched bodies, or parts of them, that became neither walls nor columns.
    pub bodies: Vec<Area>,
}

pub fn find(segments: &[&Segment], areas: Vec<Area>, posts: &[Post], limits: &Limits, signs: &Signs) -> Found {
    let drawing = faces::Drawing::new(segments, areas, limits);
    let pairing::Found { mut bands, short, ambiguous, steps } = pairing::bands(&drawing, limits, posts, signs.along);
    let boxes = boxes::take(&drawing, &mut bands, &short, posts, signs);
    let in_break = |wall: &Wall, a: f64, b: f64, proof: Proof| boxes::fill(&boxes, wall, (a, b)) || (signs.in_break)(wall, a, b, proof);
    let at_end = |wall: &Wall, gap: (f64, f64), walls: &[Wall]| boxes::fill(&boxes, wall, gap) || (signs.at_end)(wall, gap, walls);
    let shut = |wall: &Wall, gap: (f64, f64)| boxes::fill(&boxes, wall, gap) || (signs.shut)(wall, gap);
    let signs = &Signs { in_break: &in_break, at_end: &at_end, shut: &shut, ..*signs };
    joins::piers(&drawing, &mut bands, short, signs.in_break);
    let mut doubts = Vec::new();
    let mut walls = joins::walls(&drawing, &bands, posts, (signs.in_break, &boxes), &mut doubts);
    let mut asides = asides(&drawing, &walls, &steps, signs);
    if !asides.is_empty() {
        for band in &mut bands {
            band.pieces.retain(|p| !asides.iter().any(|a| a.dir == band.dir && a.offs == band.offs && a.t == *p));
        }
        bands.retain(|b| !b.pieces.is_empty());
    }
    if joins::through(&drawing, &mut bands, posts) || !asides.is_empty() {
        doubts.clear();
        walls = joins::walls(&drawing, &bands, posts, (signs.in_break, &boxes), &mut doubts);
    }
    let some = |what: Else| asides.iter().chain(&boxes).filter(move |a| a.what == what);
    let place = |a: &Aside| drawing.dirs[a.dir].point((a.t.0 + a.t.1) / 2.0, (a.offs.0 + a.offs.1) / 2.0);
    if let Some(one) = some(Else::Opening).next() {
        let what = format!("the walls of the drawing are hatched, and there are empty places between their pieces in one line: {}; they are counted as openings, one place is marked", some(Else::Opening).count());
        doubts.push(Doubt::new(place(one), "", what));
    }
    if let Some(one) = some(Else::Frame).next() {
        let what = format!("frames, sills or reveals of windows and doors are drawn on the wall layer: {}; they are not counted as walls, one place is marked", some(Else::Frame).count());
        doubts.push(Doubt::new(place(one), "", what));
    }
    for s in &steps {
        let step = (s.offs[s.offs.len() - 1] - s.offs[0]) / (s.offs.len() - 1) as f64;
        let what = format!("parallel lines every {step:.0} mm, {} of them: they look like steps and are not counted as walls", s.offs.len());
        doubts.push(Doubt::new(drawing.dirs[s.dir].point((s.t.0 + s.t.1) / 2.0, (s.offs[0] + s.offs[s.offs.len() - 1]) / 2.0), "", what));
    }
    joins::doors_at_ends(&mut walls, posts, signs, &mut doubts);
    for wall in &mut walls {
        for (a, b) in (signs.over)(wall) {
            let edge = |t: f64| drawing.nearest_across(&wall.axis, t, wall.offs, JAMB_REACH_MM).unwrap_or(t);
            let (a, b) = (edge(a).max(wall.start), edge(b).min(wall.end));
            let middle = (a + b) / 2.0;
            let solid = wall.faces().windows(2).all(|w| drawing.hatched(wall.axis.point(middle, (w[0] + w[1]) / 2.0)).is_some());
            if b - a > EPS && !solid && wall.gaps.iter().all(|g| b <= g.t.0 + EPS || a >= g.t.1 - EPS) {
                wall.gaps.push(Gap::new((a, b)));
            }
        }
        wall.gaps.sort_by(|a, b| a.t.0.total_cmp(&b.t.0));
    }
    for f in filled(&walls).iter().filter(|f| !f.inner.is_empty()) {
        walls[f.place.0].gaps[f.place.1].outer = true;
    }
    let long = |w: &Wall| w.end - w.start > 1.0 && (!w.gaps.is_empty() || w.end - w.start >= 0.5 * w.thickness());
    let (mut walls, stubs): (Vec<Wall>, Vec<Wall>) = walls.into_iter().partition(long);
    asides.extend(boxes);
    let bodies = bodies::left(&drawing, &walls, posts, limits.max_mm, &mut doubts);
    let count = walls.len();
    walls.extend(stubs);
    leftovers::report(&drawing, &walls, &ambiguous, &leftovers::Known { steps: &steps, asides: &asides, bodies: &bodies }, &mut doubts);
    let what = "the piece is not longer than its thickness: it is unclear whether this is a wall or a post, it was left out";
    doubts.extend(walls.drain(count..).map(|w| Doubt::new(w.point((w.start + w.end) / 2.0), &w.layer, what)));
    Found { walls, doubts, bodies }
}
