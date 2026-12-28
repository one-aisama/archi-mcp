//! Pieces of one wall across junctions and openings, and the ends of walls.

use std::collections::BTreeMap;

use super::faces::{Axis, Drawing};
use super::pairing::Band;
use super::{Aside, Doubt, EPS, Marked, Proof, SLOP_MM, Signs, WIDE_GAP_MM, boxes, cross, dot, sub, subtract, union};
use crate::columns::{NEAR_MM, Post};
use crate::scene::Hatched;

pub struct Gap {
    pub t: (f64, f64),
    /// Another wall stands in it with an opening of its own, so whatever is drawn or written there belongs to that one.
    pub outer: bool,
}

impl Gap {
    pub fn new(t: (f64, f64)) -> Self {
        Gap { t, outer: false }
    }
}

/// The edges of an opening may stand so far apart in different layers of a wall.
const REBATE_MM: f64 = 150.0;

pub struct Wall {
    pub dir: usize,
    pub axis: Axis,
    pub offs: (f64, f64),
    /// Borders between its layers.
    pub cuts: Vec<f64>,
    pub hatched: bool,
    pub start: f64,
    pub end: f64,
    pub gaps: Vec<Gap>,
    /// Stretches where both faces are drawn.
    pub pieces: Vec<(f64, f64)>,
    /// How far the body goes past the start and the end into the walls it meets.
    pub reach: (f64, f64),
    pub layer: String,
    /// How each layer of the wall is hatched.
    pub hatches: Vec<Option<Hatched>>,
    /// Faces of its pieces that are drawn a little aside, and borders inside some of them.
    pub near: Vec<f64>,
}

impl Wall {
    /// The line of a body, without anything on it.
    pub fn of(drawing: &Drawing, band: &Band) -> Self {
        Wall {
            dir: band.dir,
            axis: drawing.dirs[band.dir],
            offs: band.offs,
            cuts: band.cuts.clone(),
            hatched: band.hatched,
            start: 0.0,
            end: 0.0,
            gaps: Vec::new(),
            pieces: Vec::new(),
            reach: (0.0, 0.0),
            layer: String::new(),
            hatches: Vec::new(),
            near: band.near.clone(),
        }
    }

    pub fn middle(&self) -> f64 {
        (self.offs.0 + self.offs.1) / 2.0
    }

    /// All faces, the borders between the layers included.
    pub fn faces(&self) -> Vec<f64> {
        [self.offs.0].into_iter().chain(self.cuts.iter().copied()).chain([self.offs.1]).collect()
    }

    pub fn thickness(&self) -> f64 {
        self.offs.1 - self.offs.0
    }

    pub fn point(&self, t: f64) -> [f64; 2] {
        self.axis.point(t, self.middle())
    }
}

/// Pieces that make up one wall.
struct Run {
    pieces: Vec<(f64, f64)>,
    /// Openings, and whether a window or a door is drawn there.
    gaps: Vec<(Gap, bool)>,
    /// Ends already reported: at the start and at the end.
    told: [bool; 2],
}

/// The hatch of each piece of a wall is looked at in so many places.
const PROBES: u32 = 10;
/// Pieces of a wall are not shorter than such a share of the empty breaks between them.
const LEAST_SOLID: f64 = 0.2;

impl Run {
    fn new(piece: (f64, f64), told_start: bool) -> Self {
        Run { pieces: vec![piece], gaps: Vec::new(), told: [told_start, false] }
    }

    /// Short pieces far from one another on one line, as ends and corners of other walls are, make no wall with openings
    /// when nothing is drawn between them. The empty breaks are told too.
    fn parted(self) -> (Vec<Run>, Vec<(f64, f64)>) {
        let solid: f64 = self.pieces.iter().map(|p| p.1 - p.0).sum();
        let empty: Vec<(f64, f64)> = self.gaps.iter().filter(|(_, drawn)| !drawn).map(|(g, _)| g.t).collect();
        if solid >= LEAST_SOLID * empty.iter().map(|g| g.1 - g.0).sum::<f64>() {
            return (vec![self], Vec::new());
        }
        let mut out: Vec<Run> = Vec::new();
        for &piece in &self.pieces {
            match out.last_mut() {
                Some(run) if !empty.iter().any(|g| g.1 <= piece.0 + EPS && run.pieces.iter().all(|p| p.1 <= g.0 + EPS)) => run.pieces.push(piece),
                _ => out.push(Run::new(piece, out.is_empty() && self.told[0])),
            }
        }
        for gap in self.gaps.into_iter().filter(|(_, drawn)| *drawn) {
            if let Some(run) = out.iter_mut().find(|r| r.pieces[0].1 <= gap.0.t.0 + EPS && r.pieces[r.pieces.len() - 1].0 >= gap.0.t.1 - EPS) {
                run.gaps.push(gap);
            }
        }
        if let Some(last) = out.last_mut() {
            last.told[1] = self.told[1];
        }
        (out, empty)
    }
}

/// Where the axis of `other` crosses the axis of a wall.
#[derive(Clone, Copy)]
pub struct Meeting {
    /// Station on this wall.
    pub t: f64,
    /// Half of the stretch of this wall that the other one takes.
    pub half: f64,
    /// How far from `t` an end may be and still belong to the junction.
    reach: f64,
}

impl Meeting {
    fn of_column((from, to): (f64, f64)) -> Self {
        Meeting { t: (from + to) / 2.0, half: (to - from) / 2.0, reach: (to - from) / 2.0 + NEAR_MM }
    }

    /// How far from a place along the wall the body of the other one begins, when it is in front of it.
    fn after(&self, from: f64, way: f64) -> Option<f64> {
        Some((self.t - from) * way - self.half).filter(|free| *free > EPS)
    }
}

/// The nearest of those that are in front of a place, and how far it is.
fn next(meetings: impl Iterator<Item = Meeting>, from: f64, way: f64) -> Option<(Meeting, f64)> {
    meetings.filter_map(|m| Some((m, m.after(from, way)?))).min_by(|a, b| a.1.total_cmp(&b.1))
}

fn meeting(axis: &Axis, offs: (f64, f64), other_axis: &Axis, other: &Band, posts: &[Post]) -> Option<Meeting> {
    let (mut meeting, s, mut other_reach) = crossing((axis, offs), (other_axis, other.offs))?;
    // Two walls that end at the sides of one column meet inside it.
    let at = axis.point(meeting.t, (offs.0 + offs.1) / 2.0);
    if let Some(post) = posts.iter().find(|p| p.has(at, EPS)) {
        let far = |(from, to): (f64, f64), at: f64| (at - from).max(to - at);
        if let Some((mine, theirs)) = post.takes(axis, offs).zip(post.takes(other_axis, other.offs)) {
            (meeting.reach, other_reach) = (meeting.reach.max(far(mine, meeting.t) + NEAR_MM), other_reach.max(far(theirs, s) + NEAR_MM));
        }
    }
    let touches = other.pieces.iter().any(|p| s >= p.0 - other_reach && s <= p.1 + other_reach);
    touches.then_some(meeting)
}

/// Where two bodies cross, the station on the other one and how far from it that one may end.
pub fn crossing((axis, offs): (&Axis, (f64, f64)), (other_axis, other_offs): (&Axis, (f64, f64))) -> Option<(Meeting, f64, f64)> {
    let sin = cross(axis.u, other_axis.u);
    if sin.abs() < 0.17 {
        return None;
    }
    let (mine, theirs) = ((offs.0 + offs.1) / 2.0, (other_offs.0 + other_offs.1) / 2.0);
    let between = sub(other_axis.point(0.0, theirs), axis.point(0.0, mine));
    let t = cross(between, other_axis.u) / sin;
    let s = cross(between, axis.u) / sin;
    let cos = dot(axis.u, other_axis.u).abs();
    let (half_a, half_b) = ((offs.1 - offs.0) / 2.0, (other_offs.1 - other_offs.0) / 2.0);
    let reach = (half_b + half_a * cos) / sin.abs() + EPS * 2.0;
    let other_reach = (half_a + half_b * cos) / sin.abs() + EPS * 2.0;
    Some((Meeting { t, half: half_b / sin.abs(), reach }, s, other_reach))
}

const OPEN_END: &str = "the end of the wall is not closed by an end line and does not meet another wall";
/// Nobody goes through a narrower gap.
const LEAST_DOOR_MM: f64 = 500.0;

/// Whether another wall along the same line stands in this stretch. An opening of a thicker one may hold this wall.
fn is_taken(walls: &[Wall], i: usize, stretch: (f64, f64)) -> bool {
    let wall = &walls[i];
    walls.iter().enumerate().any(|(j, o)| {
        let beside = o.offs.0 < wall.offs.1 - EPS && o.offs.1 > wall.offs.0 + EPS;
        let stands = o.pieces.iter().any(|p| overlap(*p, stretch)) || o.thickness() <= wall.thickness() + SLOP_MM && o.gaps.iter().any(|g| overlap(g.t, stretch));
        j != i && o.dir == wall.dir && beside && stands
    })
}

/// A door between the end of a wall and the side of another one: no jamb is drawn on that side. `at_end` tells whether the
/// drawing says that there is one; without that the wall ends where it is drawn. In a corner of two walls the door may
/// stand on the other side of the one that is met: only a door drawn shut across the whole stretch proves that.
pub fn doors_at_ends(walls: &mut [Wall], posts: &[Post], signs: &Signs, doubts: &mut Vec<Doubt>) {
    let mut found: Vec<(usize, usize, (f64, f64), Meeting)> = Vec::new();
    for (i, wall) in walls.iter().enumerate() {
        let columns: Vec<(f64, f64)> = posts.iter().filter_map(|p| p.takes(&wall.axis, wall.offs)).collect();
        for (side, end, way) in [(0, wall.start, -1.0), (1, wall.end, 1.0)] {
            let others = walls.iter().enumerate().filter(|(j, o)| *j != i && o.dir != wall.dir);
            let meetings: Vec<Meeting> = others
                .filter_map(|(_, o)| {
                    let (meeting, s, reach) = crossing((&wall.axis, wall.offs), (&o.axis, o.offs))?;
                    let solid = s >= o.start - reach && s <= o.end + reach && !o.gaps.iter().any(|g| s > g.t.0 && s < g.t.1);
                    solid.then_some(meeting)
                })
                .chain(columns.iter().copied().map(Meeting::of_column))
                .collect();
            // What it meets may stand further than the end itself, and its own body may go through what it meets.
            let met = meetings.iter().filter(|m| (m.t - end).abs() <= m.reach).map(|m| (m.t - end) * way + m.half).reduce(f64::max);
            let drawn = wall.pieces.iter().map(|p| if side == 0 { end - p.0 } else { p.1 - end }).fold(0.0, f64::max);
            let from = end + way * met.map_or(0.0, |m| m.max(drawn));
            let Some((next, wide)) = next(meetings.into_iter(), from, way) else { continue };
            let gap = if side == 0 { (from - wide, from) } else { (from, from + wide) };
            let is_door = |gap| if met.is_some() { (signs.shut)(wall, gap) } else { (signs.at_end)(wall, gap, walls) };
            if (LEAST_DOOR_MM..=WIDE_GAP_MM).contains(&wide) && is_door(gap) {
                found.push((i, side, gap, next));
            }
        }
    }
    for (i, side, gap, next) in found {
        // Two walls on one line may both see the door between them.
        if is_taken(walls, i, gap) {
            continue;
        }
        let wall = &mut walls[i];
        let end = wall.point(if side == 0 { wall.start } else { wall.end });
        doubts.retain(|d| d.what != OPEN_END || sub(d.at, end).iter().any(|v| v.abs() > 1.0));
        wall.gaps.push(Gap::new(gap));
        if side == 0 {
            (wall.start, wall.reach.0) = (next.t, next.reach);
        } else {
            (wall.end, wall.reach.1) = (next.t, next.reach);
        }
    }
}

fn overlap(a: (f64, f64), b: (f64, f64)) -> bool {
    a.0 < b.1 - EPS && a.1 > b.0 + EPS
}

/// Other bodies on the line of this one, with their numbers.
fn in_line(bands: &[Band], i: usize) -> impl Iterator<Item = (usize, &Band)> {
    let band = &bands[i];
    bands.iter().enumerate().filter(move |(j, o)| {
        let common = o.offs.1.min(band.offs.1) - o.offs.0.max(band.offs.0);
        o.dir == band.dir && *j != i && common >= 0.5 * o.thickness().min(band.thickness())
    })
}

/// Whether another body on the line of this one has a piece within the stretch.
fn is_others(bands: &[Band], i: usize, stretch: (f64, f64)) -> bool {
    in_line(bands, i).any(|(_, o)| o.pieces.iter().any(|p| overlap(*p, stretch)))
}

/// Where two walls come to one body from different sides: the other one would cross this one inside it. The body is not
/// larger than the walls themselves.
fn corner(drawing: &Drawing, band: &Band, other: &Band) -> Option<Meeting> {
    let along = &drawing.dirs[other.dir];
    let (meeting, s, _) = crossing((&drawing.dirs[band.dir], band.offs), (along, other.offs))?;
    let ends = other.pieces.iter().map(|p| if s < p.0 { (s, p.0) } else { (p.1, s) });
    let (from, to) = ends.min_by(|a, b| (a.1 - a.0).total_cmp(&(b.1 - b.0)))?;
    (to > from && to - from <= band.thickness() + other.thickness() && drawing.solid(along, (from, to), other.offs)).then_some(meeting)
}

/// A pier between a window and the next wall may be a hatched body of its own, too short for a wall: what stands before it
/// goes on through it, and so do two walls that make a corner in it. Tells whether something did.
pub fn through(drawing: &Drawing, bands: &mut [Band], posts: &[Post]) -> bool {
    let mut longer: Vec<(usize, (f64, f64))> = Vec::new();
    for (i, band) in bands.iter().enumerate().filter(|_| !drawing.solids.is_empty()) {
        let axis = drawing.dirs[band.dir];
        let crossed = bands.iter().filter(|o| o.dir != band.dir).filter_map(|o| meeting(&axis, band.offs, &drawing.dirs[o.dir], o, posts).or_else(|| corner(drawing, band, o)));
        let met: Vec<Meeting> = crossed.chain(posts.iter().filter_map(|p| p.takes(&axis, band.offs)).map(Meeting::of_column)).collect();
        for &(from, to) in &band.pieces {
            for (end, way) in [(from, -1.0), (to, 1.0)] {
                if met.iter().any(|m| (m.t - end).abs() <= m.reach) {
                    continue;
                }
                let Some((_, free)) = next(met.iter().copied(), end, way) else { continue };
                let pier = if way < 0.0 { (end - free, end) } else { (end, end + free) };
                let is_own = band.pieces.iter().any(|p| overlap(*p, pier));
                if free <= WIDE_GAP_MM && !is_own && !is_others(bands, i, pier) && drawing.solid(&axis, pier, band.offs) {
                    longer.push((i, pier));
                }
            }
        }
    }
    for &(i, pier) in &longer {
        bands[i].pieces.push(pier);
        bands[i].pieces = union(std::mem::take(&mut bands[i].pieces));
    }
    !longer.is_empty()
}

/// A hatched body shorter than it is thick is a piece of a wall when another piece with the same faces goes on after it or
/// stands across a window or a door that fills the whole place between them.
pub fn piers(drawing: &Drawing, bands: &mut Vec<Band>, short: Vec<Band>, marked: Marked) {
    let close = |a: f64, b: f64| (a - b).abs() <= SLOP_MM;
    let single = |b: Band| b.pieces.into_iter().map(move |p| Band { dir: b.dir, offs: b.offs, cuts: b.cuts.clone(), pieces: vec![p], hatched: true, near: b.near.clone() });
    let mut short: Vec<Band> = short.into_iter().flat_map(single).collect();
    let goes_on = |all: [&[Band]; 2], one: &Band, hole: (f64, f64)| {
        let wide = hole.1 - hole.0;
        let is_free = || !all.into_iter().flatten().any(|o| o.dir == one.dir && o.offs.0 < one.offs.1 - EPS && o.offs.1 > one.offs.0 + EPS && o.pieces.iter().any(|r| overlap(*r, hole)));
        wide.abs() <= SLOP_MM || (LEAST_DOOR_MM..=WIDE_GAP_MM).contains(&wide) && is_free() && marked(&Wall::of(drawing, one), hole.0, hole.1, Proof::Filled)
    };
    let go_together = |all: [&[Band]; 2], one: &Band, two: &Band| {
        let alike = one.dir == two.dir && close(one.offs.0, two.offs.0) && close(one.offs.1, two.offs.1);
        let is_wall = |p: &(f64, f64), q: &(f64, f64)| goes_on(all, one, if p.0 < q.0 { (p.1, q.0) } else { (q.1, p.0) });
        alike && one.pieces.iter().any(|p| two.pieces.iter().any(|q| is_wall(p, q)))
    };
    // Where a pier is too narrow to show the hatch of every layer, it is a piece of the thicker wall that goes on at both sides.
    let is_within = |all: &[Band], wall: &Band, pier: &Band| {
        let is_face = |off: f64| [wall.offs.0, wall.offs.1].iter().chain(&wall.cuts).any(|f| close(*f, off));
        let mut row: Vec<(f64, f64)> = wall.pieces.iter().chain(&pier.pieces).copied().collect();
        row.sort_by(|a, b| a.0.total_cmp(&b.0));
        let own = |p: &(f64, f64)| pier.pieces.contains(p);
        let is_layer = wall.hatched && wall.dir == pier.dir && wall.thickness() > pier.thickness() + SLOP_MM && is_face(pier.offs.0) && is_face(pier.offs.1);
        is_layer && !own(&row[0]) && !own(&row[row.len() - 1]) && row.windows(2).filter(|w| own(&w[0]) || own(&w[1])).all(|w| goes_on([all, &[]], wall, (w[0].1, w[1].0)))
    };
    let mut i = 0;
    while i < short.len() {
        let with_wall = (0..bands.len()).find(|&j| go_together([bands, &short], &short[i], &bands[j]));
        let with_other = || (0..short.len()).find(|&j| j != i && go_together([bands, &short], &short[i], &short[j]));
        let j = match with_wall {
            Some(j) => j,
            None => {
                let Some(j) = with_other() else {
                    i += 1;
                    continue;
                };
                let mut wall = short.remove(j);
                i -= usize::from(j < i);
                let layers = wall.cuts.len() == short[i].cuts.len() && wall.cuts.iter().zip(&short[i].cuts).all(|(a, b)| close(*a, *b));
                if !layers {
                    wall.near.append(&mut wall.cuts);
                }
                bands.push(wall);
                bands.len() - 1
            }
        };
        let pier = short.remove(i);
        let wall = &mut bands[j];
        wall.pieces.extend(pier.pieces);
        wall.pieces = union(std::mem::take(&mut wall.pieces));
        let own: Vec<f64> = [wall.offs.0, wall.offs.1].into_iter().chain(wall.cuts.iter().copied()).collect();
        wall.near.extend([pier.offs.0, pier.offs.1].into_iter().chain(pier.cuts).filter(|f| own.iter().all(|o| (o - f).abs() > EPS)));
        i = 0;
    }
    let add = |wall: &mut Band, pier: Band| {
        wall.pieces.extend(pier.pieces);
        wall.pieces = union(std::mem::take(&mut wall.pieces));
    };
    let mut i = 0;
    while i < bands.len() {
        let is_short = bands[i].hatched && bands[i].pieces.iter().all(|p| p.1 - p.0 < bands[i].thickness() - EPS);
        match (0..bands.len()).find(|&j| is_short && is_within(bands, &bands[j], &bands[i])) {
            Some(j) => {
                let pier = bands.remove(i);
                add(&mut bands[j - usize::from(j > i)], pier);
            }
            None => i += 1,
        }
    }
    for pier in short {
        if let Some(j) = (0..bands.len()).find(|&j| is_within(bands, &bands[j], &pier)) {
            add(&mut bands[j], pier);
        }
    }
    // Two of them that only touch are still a body shorter than it is thick.
    bands.retain(|b| {
        let runs = b.pieces.chunk_by(|p, q| q.0 - p.1 <= SLOP_MM);
        runs.clone().count() > 1 || runs.into_iter().any(|r| r[r.len() - 1].1 - r[0].0 >= b.thickness() - EPS)
    });
}

/// A body on the line of a wall that is not thinner: the wall ends at it.
struct Stop {
    t: (f64, f64),
    hatched: bool,
    /// The opening between the two belongs to the thinner one.
    ours: bool,
}

/// The line of one band with everything that stands on it.
struct Line<'a> {
    drawing: &'a Drawing,
    bands: &'a [Band],
    /// The number of the band.
    i: usize,
    axis: Axis,
    layer: String,
    /// Walls that cross it or come up to it.
    meetings: Vec<Meeting>,
    columns: Vec<(f64, f64)>,
    marked: Marked<'a>,
    boxes: &'a [Aside],
}

impl<'a> Line<'a> {
    fn new(drawing: &'a Drawing, bands: &'a [Band], i: usize, posts: &[Post], (marked, boxes): (Marked<'a>, &'a [Aside])) -> Self {
        let band = &bands[i];
        let axis = drawing.dirs[band.dir];
        let meetings = bands.iter().filter(|o| o.dir != band.dir).filter_map(|o| meeting(&axis, band.offs, &drawing.dirs[o.dir], o, posts)).collect();
        let columns = posts.iter().filter_map(|p| p.takes(&axis, band.offs)).collect();
        let layer = drawing.strokes.iter().find(|s| s.dir == band.dir && (s.off - band.offs.0).abs() <= EPS).map(|s| s.layer.clone()).unwrap_or_default();
        Line { drawing, bands, i, axis, layer, meetings, columns, marked, boxes }
    }

    fn band(&self) -> &'a Band {
        &self.bands[self.i]
    }

    fn blank(&self, pieces: Vec<(f64, f64)>, gaps: Vec<Gap>) -> Wall {
        let (start, end) = (pieces.first().map_or(0.0, |p| p.0), pieces.last().map_or(0.0, |p| p.1));
        Wall { start, end, gaps, pieces, layer: self.layer.clone(), ..Wall::of(self.drawing, self.band()) }
    }

    fn stops(&self) -> Vec<Stop> {
        let mut out = Vec::new();
        for (j, o) in in_line(self.bands, self.i) {
            let more = o.thickness() - self.band().thickness();
            let ours = more > SLOP_MM || self.i < j;
            let bodies = o.pieces.iter().filter(|p| more >= -SLOP_MM && p.1 - p.0 > SLOP_MM);
            out.extend(bodies.map(|&t| Stop { t, hatched: o.hatched, ours }));
        }
        out
    }

    /// Stretches that crossing walls and columns take.
    fn taken(&self) -> Vec<(f64, f64)> {
        self.meetings.iter().map(|m| (m.t - m.half, m.t + m.half)).chain(self.columns.iter().copied()).collect()
    }

    fn at_column(&self, t: f64) -> bool {
        self.columns.iter().any(|c| (c.0 - t).abs() <= EPS || (c.1 - t).abs() <= EPS)
    }

    /// The opening in this stretch, and whether a window or a door is drawn in it. When there is none: whether lines close
    /// the stretch at both sides at least.
    fn opening(&self, part: (f64, f64)) -> Result<(Gap, bool), bool> {
        let (drawing, axis, offs) = (self.drawing, &self.axis, self.band().offs);
        let probe = self.blank(Vec::new(), Vec::new());
        let edge = |t: f64| if self.at_column(t) {
            (true, false)
        } else if self.band().cuts.is_empty() {
            drawing.across(axis, t, offs)
        } else {
            let closed = probe.faces().windows(2).all(|w| drawing.nearest_across(axis, t, (w[0], w[1]), REBATE_MM).is_some());
            (closed, closed)
        };
        let (start, end) = (edge(part.0), edge(part.1));
        // An empty box between hatched bodies is an opening by itself.
        let (closed, wide) = (start.0 && end.0 || boxes::fill(self.boxes, &probe, part), part.1 - part.0 > WIDE_GAP_MM);
        let own = start.1 || end.1 || self.at_column(part.0) || self.at_column(part.1);
        let proof = if wide { Proof::Filled } else if own { Proof::Near } else { Proof::Inside };
        let sign = (self.marked)(&probe, part.0, part.1, proof);
        if closed && (sign || (start.1 || end.1) && !wide) { Ok((Gap::new(part), sign)) } else { Err(closed) }
    }

    /// Pieces that follow one another as walls with openings.
    fn joined(&self, pieces: &[(f64, f64)], doubts: &mut Vec<Doubt>) -> Vec<Run> {
        let band = self.band();
        // What comes up to the side of a wall that fills an opening does not part the opening; what makes a corner with it does.
        let is_within = |t: &(f64, f64)| in_line(self.bands, self.i).any(|(_, o)| o.hatched && o.pieces.iter().any(|p| p.0 < t.0 - SLOP_MM && p.1 > t.1 + SLOP_MM));
        let taken: Vec<(f64, f64)> = self.taken().into_iter().filter(|t| !is_within(t)).collect();
        let point = |t: f64| self.axis.point(t, (band.offs.0 + band.offs.1) / 2.0);
        // `told` remembers the ends that are already reported.
        let mut runs: Vec<Run> = Vec::new();
        for &piece in pieces {
            let Some(run) = runs.last_mut() else {
                runs.push(Run::new(piece, false));
                continue;
            };
            let Some(&last) = run.pieces.last() else { continue };
            // The faces may stop a little before the column.
            let free = subtract((last.1, piece.0), &taken).into_iter().filter(|p| p.1 - p.0 > NEAR_MM || !self.at_column(p.0) && !self.at_column(p.1));
            let mut openings = Vec::new();
            let mut refused = None;
            for part in free {
                // Nothing is broken by a few millimetres, nor where the hatch goes on and no window is drawn in it, unless
                // that is the hatch of another wall.
                let is_own = || self.drawing.solid(&self.axis, part, band.offs) && !is_others(self.bands, self.i, part);
                if part.1 - part.0 <= SLOP_MM || is_own() && !(self.marked)(&self.blank(Vec::new(), Vec::new()), part.0, part.1, Proof::Filled) {
                    continue;
                }
                match self.opening(part) {
                    Ok(opening) => openings.push(opening),
                    Err(closed) => refused = Some((part, closed)),
                }
            }
            match refused {
                None => {
                    run.pieces.push(piece);
                    run.gaps.extend(openings);
                }
                Some((part, closed)) => {
                    // The wall goes on thinner there, as at a niche. Far apart and closed: simply two walls on one straight line.
                    let others: Vec<(f64, f64)> = in_line(self.bands, self.i).flat_map(|(_, o)| o.pieces.iter().copied()).collect();
                    let is_thinner = subtract(part, &others).iter().all(|p| p.1 - p.0 <= SLOP_MM);
                    if !is_thinner && (!closed || part.1 - part.0 <= WIDE_GAP_MM) {
                        let what = if closed {
                            "two walls in one line have no jambs between them: they are read as two walls and not as an opening"
                        } else {
                            "a gap in the wall without jambs: it is unclear whether this is an opening or two different walls"
                        };
                        doubts.push(Doubt::new(point((part.0 + part.1) / 2.0), &self.layer, what));
                        run.told[1] = true;
                        runs.push(Run::new(piece, true));
                    } else {
                        runs.push(Run::new(piece, false));
                    }
                }
            }
        }

        let mut whole: Vec<Run> = Vec::new();
        for run in runs {
            let (mut parts, empty) = run.parted();
            if !empty.is_empty() {
                parts.retain(|r| r.pieces.iter().any(|p| p.1 - p.0 >= 2.0 * band.thickness()));
                doubts.extend(empty.iter().map(|g| Doubt::new(point((g.0 + g.1) / 2.0), &self.layer, "short pieces of wall in one line with nothing drawn between them: this place is not counted as an opening")));
            }
            whole.extend(parts);
        }
        whole
    }

    /// Openings between the ends of a row of walls and the bodies on their line. When the wall goes on beyond such a body
    /// (`beyond`, by sides) its jambs are enough, otherwise a window or a door must be drawn there.
    fn up_to_stops(&self, runs: &mut [Run], stops: &[Stop], beyond: [bool; 2]) {
        let between = |hole: (f64, f64), goes_on: bool| {
            let is_free = hole.1 - hole.0 >= LEAST_DOOR_MM && !self.taken().iter().any(|t| overlap(*t, hole));
            self.opening(hole).ok().filter(|(_, sign)| is_free && (*sign || goes_on))
        };
        if let Some(run) = runs.first_mut() {
            let start = run.pieces[0].0;
            let near = stops.iter().filter(|s| s.t.1 <= start + EPS).max_by(|a, b| a.t.1.total_cmp(&b.t.1));
            if let Some((stop, opening)) = near.filter(|s| s.ours).and_then(|s| Some((s.t.1, between((s.t.1, start), beyond[0])?))) {
                run.pieces.insert(0, (stop, stop));
                run.gaps.push(opening);
            }
        }
        if let Some(run) = runs.last_mut() {
            let end = run.pieces[run.pieces.len() - 1].1;
            let near = stops.iter().filter(|s| s.t.0 >= end - EPS).min_by(|a, b| a.t.0.total_cmp(&b.t.0));
            if let Some((stop, opening)) = near.filter(|s| s.ours).and_then(|s| Some((s.t.0, between((end, s.t.0), beyond[1])?))) {
                run.pieces.push((stop, stop));
                run.gaps.push(opening);
            }
        }
    }

    /// The wall with its ends brought to what they meet.
    fn wall(&self, Run { pieces, gaps, told }: Run, doubts: &mut Vec<Doubt>) -> Wall {
        let (drawing, axis, offs) = (self.drawing, &self.axis, self.band().offs);
        let mut wall = self.blank(pieces, gaps.into_iter().map(|(gap, _)| gap).collect());
        for (side, told) in told.into_iter().enumerate() {
            let end = if side == 0 { wall.start } else { wall.end };
            let near: Vec<&Meeting> = self.meetings.iter().filter(|m| (m.t - end).abs() <= m.reach).collect();
            let Some(best) = near.iter().min_by(|a, b| (a.t - end).abs().total_cmp(&(b.t - end).abs())) else {
                // The wall goes on to the middle of the column it ends at.
                if let Some((from, to)) = self.columns.iter().find(|c| end >= c.0 - NEAR_MM && end <= c.1 + NEAR_MM) {
                    let (middle, half) = ((from + to) / 2.0, (to - from) / 2.0 + NEAR_MM);
                    if side == 0 {
                        (wall.start, wall.reach.0) = (middle, half);
                    } else {
                        (wall.end, wall.reach.1) = (middle, half);
                    }
                    continue;
                }
                // The same wall may go on thicker or thinner.
                let starts = |p: &(f64, f64)| (if side == 0 { p.1 } else { p.0 } - end).abs() <= EPS * 2.0;
                let goes_on = in_line(self.bands, self.i).any(|(_, o)| o.pieces.iter().any(starts));
                if !told && !goes_on && !drawing.across(axis, end, offs).0 {
                    doubts.push(Doubt::new(wall.point(end), &self.layer, OPEN_END));
                }
                continue;
            };
            if near.iter().any(|m| (m.t - best.t).abs() > EPS * 2.0) {
                doubts.push(Doubt::new(wall.point(end), &self.layer, "several axes meet at the end of the wall: the end is taken by the nearest one"));
            }
            // The body goes past the axis point by half of the met wall.
            if side == 0 {
                (wall.start, wall.reach.0) = (best.t, best.reach);
            } else {
                (wall.end, wall.reach.1) = (best.t, best.reach);
            }
        }
        wall.hatches = wall.faces().windows(2).map(|w| self.mostly(&wall.pieces, (w[0] + w[1]) / 2.0)).collect();
        wall
    }

    /// How most of a layer is hatched: a column in the wall is hatched in its own way.
    fn mostly(&self, pieces: &[(f64, f64)], off: f64) -> Option<Hatched> {
        let mut long: BTreeMap<Option<&Hatched>, f64> = BTreeMap::new();
        for (from, to) in pieces {
            for k in 0..PROBES {
                let t = from + (to - from) * (f64::from(k) + 0.5) / f64::from(PROBES);
                *long.entry(self.drawing.hatched(self.axis.point(t, off))).or_default() += to - from;
            }
        }
        long.into_iter().max_by(|a, b| a.1.total_cmp(&b.1)).and_then(|(how, _)| how.cloned())
    }
}

/// `marks` tells whether a window or a door is in a break of a wall, and which breaks are drawn as empty boxes.
pub fn walls(drawing: &Drawing, bands: &[Band], posts: &[Post], marks: (Marked, &[Aside]), doubts: &mut Vec<Doubt>) -> Vec<Wall> {
    let mut walls = Vec::new();
    for (i, band) in bands.iter().enumerate() {
        let line = Line::new(drawing, bands, i, posts, marks);
        let stops = line.stops();
        let pieces: Vec<(f64, f64)> = band.pieces.iter().copied().filter(|p| p.1 - p.0 > SLOP_MM).collect();
        // A hatch proves that a body is solid; without it the box may be the window itself.
        let is_parted = |a: &(f64, f64), b: &(f64, f64)| stops.iter().any(|s| s.hatched && overlap(s.t, (a.1, b.0)));
        let rows: Vec<&[(f64, f64)]> = pieces.chunk_by(|a, b| !is_parted(a, b)).collect();
        for (k, row) in rows.iter().enumerate() {
            let mut runs = line.joined(row, doubts);
            line.up_to_stops(&mut runs, &stops, [k > 0, k + 1 < rows.len()]);
            for run in runs {
                walls.push(line.wall(run, doubts));
            }
        }
    }
    walls
}
