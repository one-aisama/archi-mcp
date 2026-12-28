//! Every wall-layer line must be part of a wall; whatever is not goes to the doubts.

use std::collections::BTreeMap;

use super::faces::{Axis, Drawing, Stroke};
use super::pairing::{Ambiguous, Steps};
use super::{Aside, Doubt, EPS, Wall, subtract};
use crate::scene::Area;

/// Shorter lines are details: frames, columns, equipment. Many of them on one layer are told in one line.
const DETAIL_MM: f64 = 500.0;
const FEW: usize = 5;
/// How far from a seam its bodies are looked for.
const SEAM_MM: f64 = 5.0;

/// Lines that are known to be no walls.
pub struct Known<'a> {
    pub steps: &'a [Steps],
    pub asides: &'a [Aside],
    /// Hatched bodies that are told themselves.
    pub bodies: &'a [Area],
}

pub fn report(drawing: &Drawing, walls: &[Wall], ambiguous: &[Ambiguous], known: &Known, doubts: &mut Vec<Doubt>) {
    let same = |a: f64, b: f64| (a - b).abs() <= EPS;
    let mut details: BTreeMap<&str, Vec<Doubt>> = BTreeMap::new();
    for stroke in &drawing.strokes {
        let axis = drawing.dirs[stroke.dir];
        let mut used: Vec<(f64, f64)> = Vec::new();
        let mut is_face = false;
        for w in walls {
            // A border between two bodies hatched alike lies within the wall.
            let border = || {
                let middle = (stroke.t.0 + stroke.t.1) / 2.0;
                let how = |off: f64| drawing.hatched(axis.point(middle, off));
                stroke.off > w.offs.0 && stroke.off < w.offs.1 && how(stroke.off - 1.0).is_some() && how(stroke.off - 1.0) == how(stroke.off + 1.0)
            };
            if w.dir == stroke.dir && (w.faces().iter().chain(&w.near).any(|o| (o - stroke.off).abs() <= EPS) || border()) {
                is_face = true;
                used.extend(&w.pieces);
                // At a corner one face starts before the other: the joint itself has no pair.
                for (end, reach) in [(w.start, w.reach.0), (w.end, w.reach.1)] {
                    if reach > 0.0 {
                        used.push((end - reach, end + reach));
                    }
                }
            }
        }
        for w in walls {
            if closes(drawing, w, stroke) {
                used.push(stroke.t);
            }
        }
        used.extend(known.steps.iter().filter(|s| s.dir == stroke.dir && s.offs.iter().any(|&o| same(o, stroke.off))).map(|s| s.t));
        used.extend(known.asides.iter().filter(|a| a.dir == stroke.dir && (same(a.offs.0, stroke.off) || same(a.offs.1, stroke.off))).map(|a| a.t));
        used.extend(known.asides.iter().filter(|a| ends_within(drawing, stroke, &drawing.dirs[a.dir], a.offs, a.t)).map(|_| stroke.t));
        let mut left = subtract(stroke.t, &used);
        // A face line may run on into the wall it meets.
        if is_face {
            for w in walls.iter().filter(|w| w.dir != stroke.dir) {
                let taken = inside(drawing, stroke, w);
                left = left.into_iter().flat_map(|part| subtract(part, taken.as_slice())).collect();
            }
        }
        let of_body = |t: f64| [-1.0, 1.0].iter().any(|side| known.bodies.iter().any(|b| b.has(axis.point(t, stroke.off + side * SEAM_MM))));
        for part in left.into_iter().filter(|p| p.1 - p.0 > 1.0 && !of_body((p.0 + p.1) / 2.0)) {
            let two = ambiguous.iter().any(|a| a.dir == stroke.dir && (a.off - stroke.off).abs() <= EPS && a.t.0 < part.1 - EPS && a.t.1 > part.0 + EPS);
            let what = if two { "the line has two possible pairs: it is unclear between which lines the wall is" } else { "a line on the wall layer has no pair" };
            let long = part.1 - part.0;
            let doubt = Doubt { long, ..Doubt::new(axis.point((part.0 + part.1) / 2.0, stroke.off), &stroke.layer, what) };
            if long <= DETAIL_MM { details.entry(&stroke.layer).or_default().push(doubt) } else { doubts.push(doubt) }
        }
    }
    for mut found in details.into_values() {
        // A side of a hatched body is there twice: as a line and as an edge of the hatch.
        let place = |d: &Doubt| d.at.map(|v| v.round() as i64);
        found.sort_by(|a, b| place(a).cmp(&place(b)).then(a.long.total_cmp(&b.long)).then_with(|| a.what.cmp(&b.what)));
        found.dedup_by(|a, b| place(a) == place(b) && (a.long - b.long).abs() < 1.0 && a.what == b.what);
        if found.len() > FEW {
            let what = format!("short lines without a pair, up to {DETAIL_MM:.0} mm: {}. They may be columns, trims, equipment; one of them is marked", found.len());
            found.truncate(1);
            (found[0].what, found[0].long) = (what, 0.0);
        }
        doubts.append(&mut found);
    }
}

/// An end cap or a jamb: square to the wall, within its thickness, at an edge of one of its pieces. So is a seam, where
/// one hatched body of the wall goes on in another one.
fn closes(drawing: &Drawing, wall: &Wall, stroke: &Stroke) -> bool {
    let offs = wall.near.iter().fold(wall.offs, |(low, high), v| (low.min(*v), high.max(*v)));
    if !wall.axis.square(&drawing.dirs[stroke.dir]) || !ends_within(drawing, stroke, &wall.axis, offs, (f64::MIN, f64::MAX)) {
        return false;
    }
    let at = wall.axis.t(drawing.dirs[stroke.dir].point(stroke.t.0, stroke.off));
    let edges = wall.pieces.iter().flat_map(|p| [p.0, p.1]).chain(wall.gaps.iter().flat_map(|g| [g.t.0, g.t.1]));
    let off = wall.axis.off(drawing.dirs[stroke.dir].point((stroke.t.0 + stroke.t.1) / 2.0, stroke.off));
    let seam = [at - SEAM_MM, at + SEAM_MM].iter().all(|&t| wall.pieces.iter().any(|p| t > p.0 && t < p.1) && drawing.hatched(wall.axis.point(t, off)).is_some());
    seam || edges.into_iter().any(|t| (at - t).abs() <= EPS * 2.0)
}

fn ends_within(drawing: &Drawing, stroke: &Stroke, axis: &Axis, offs: (f64, f64), t: (f64, f64)) -> bool {
    let within = |v: f64, range: (f64, f64)| v >= range.0 - EPS && v <= range.1 + EPS;
    [stroke.t.0, stroke.t.1].map(|at| drawing.dirs[stroke.dir].point(at, stroke.off)).iter().all(|&p| within(axis.off(p), offs) && within(axis.t(p), t))
}

/// The stretch of the stroke that lies inside the body of the wall.
fn inside(drawing: &Drawing, stroke: &Stroke, wall: &Wall) -> Vec<(f64, f64)> {
    let axis = drawing.dirs[stroke.dir];
    let origin = axis.point(0.0, stroke.off);
    let mut range = (stroke.t.0, stroke.t.1);
    let limits = [
        (wall.axis.u, wall.start - wall.reach.0, wall.end + wall.reach.1),
        (wall.axis.n, wall.offs.0, wall.offs.1),
    ];
    for (direction, low, high) in limits {
        let at = super::dot(origin, direction);
        let step = super::dot(axis.u, direction);
        let (low, high) = (low - EPS, high + EPS);
        if step.abs() < 1e-9 {
            if at < low || at > high {
                return Vec::new();
            }
            continue;
        }
        let (a, b) = ((low - at) / step, (high - at) / step);
        range = (range.0.max(a.min(b)), range.1.min(a.max(b)));
    }
    if range.1 > range.0 { vec![range] } else { Vec::new() }
}
