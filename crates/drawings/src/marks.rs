//! How an opening is drawn: opening layers and block names. What is written about it is in `labels`.

use archi_core::model::OpeningUse;

use crate::cyrillic;
use crate::scene::{Scene, Swing};
use crate::walls::{Axis, Proof, Wall, union};

/// A mark or a sign must be this close to the opening.
const MARK_REACH_MM: f64 = 1000.0;
/// Signs may stick out of the wall and stand apart from one another by so much.
const LOOSE_MM: f64 = 60.0;
/// Shorter signs in a wall are not a window or a door.
const MIN_OPENING_MM: f64 = 300.0;
/// The lines of a jamb cover such a share of the wall, all of them on one line.
const JAMB_COVERS: f64 = 0.8;
const SAME_JAMB_MM: f64 = 10.0;
/// A wide break is an opening only when the signs fill so much of it.
const FILLED: f64 = 0.6;

pub struct Sign {
    pub at: [f64; 2],
    /// Ends of a line.
    pub line: Option<[[f64; 2]; 2]>,
    pub layer: String,
    pub usage: Option<OpeningUse>,
    /// On an opening layer: it must belong to some opening.
    pub must_attach: bool,
    /// Words, which are given to openings by themselves.
    pub mark: bool,
}

impl Sign {
    pub fn of_mark(at: [f64; 2], layer: &str, usage: Option<OpeningUse>) -> Self {
        Sign { at, line: None, layer: layer.to_owned(), usage, must_attach: false, mark: true }
    }
}

/// Whether a name of a layer or a block speaks of windows, and whether of doors.
fn named(name: &str) -> (bool, bool) {
    let name = name.to_lowercase();
    let has = |own: &str, russian: &[&str]| name.contains(own) || russian.iter().any(|w| name.contains(w));
    (has("window", cyrillic::WINDOW_NAMES), has("door", cyrillic::DOOR_NAMES))
}

pub fn by_name(name: &str) -> Option<OpeningUse> {
    match named(name) {
        (true, false) => Some(OpeningUse::Window),
        (false, true) => Some(OpeningUse::Door),
        _ => None,
    }
}

/// A layer such as `Door and window marks`.
pub fn is_about_openings(name: &str) -> bool {
    named(name) != (false, false)
}

/// Swings narrower or wider than doors are something else.
const DOOR_MM: std::ops::RangeInclusive<f64> = 450.0..=1600.0;

pub fn collect(scene: &Scene, opening_layers: &[String]) -> Vec<Sign> {
    let is_opening = |layer: &str| opening_layers.iter().any(|l| l.to_lowercase() == layer.to_lowercase());
    let mut out = Vec::new();
    let mut add = |at: [f64; 2], line: Option<[[f64; 2]; 2]>, layer: &str, block: Option<&str>| {
        let listed = is_opening(layer);
        if !listed && scene.is_hidden(layer) {
            return;
        }
        let from_block = block.and_then(by_name);
        let usage = from_block.or_else(|| if listed { by_name(layer) } else { None });
        if listed || from_block.is_some() {
            out.push(Sign { at, line, layer: layer.to_owned(), usage, must_attach: listed, mark: false });
        }
    };
    for s in &scene.segments {
        add([(s.a[0] + s.b[0]) / 2.0, (s.a[1] + s.b[1]) / 2.0], Some([s.a, s.b]), &s.layer, s.block.as_deref());
    }
    for o in &scene.others {
        add(o.at, None, &o.layer, o.block.as_deref());
    }
    for i in &scene.inserts {
        add(i.at, None, &i.layer, Some(&i.name));
    }
    for s in scene.swings.iter().filter(|s| DOOR_MM.contains(&s.radius)) {
        out.push(Sign { at: s.centre, line: None, layer: String::new(), usage: Some(OpeningUse::Door), must_attach: false, mark: false });
    }
    out
}

/// Distance from the sign to the break of the wall, if the sign can belong to it.
pub fn distance(sign: &Sign, wall: &Wall, from: f64, to: f64) -> Option<f64> {
    let along = wall.axis.t(sign.at);
    let across = wall.axis.off(sign.at) - wall.middle();
    let past = (from - along).max(along - to).max(0.0);
    let beside = (across.abs() - wall.thickness() / 2.0).max(0.0);
    // Door leaves and swings stick out as far as the door is wide.
    let reach = if sign.mark { MARK_REACH_MM } else { (to - from).max(MARK_REACH_MM) };
    (past <= 100.0 && beside <= reach).then(|| past.hypot(beside))
}

/// Whether a point lies in the body that the wall would have in this stretch.
fn inside(wall: &Wall, (from, to): (f64, f64), p: [f64; 2]) -> bool {
    let t = wall.axis.t(p);
    (wall.axis.off(p) - wall.middle()).abs() <= wall.thickness() / 2.0 + LOOSE_MM && t >= from - LOOSE_MM && t <= to + LOOSE_MM
}

/// Whether the signs say that a break of the wall is an opening.
pub fn fill(signs: &[Sign], wall: &Wall, from: f64, to: f64, proof: Proof) -> bool {
    let mut near = signs.iter().filter(|s| distance(s, wall, from, to).is_some());
    match proof {
        Proof::Near => near.next().is_some(),
        Proof::Inside => near.any(|s| s.line.as_ref().map_or(std::slice::from_ref(&s.at), |l| l.as_slice()).iter().any(|&p| inside(wall, (from, to), p))),
        Proof::Filled => {
            let drawn = near.filter_map(|s| stretch(s, wall)).map(|(a, b)| (a.max(from), b.min(to))).filter(|(a, b)| b > a);
            union(drawn.collect()).iter().map(|(a, b)| b - a).sum::<f64>() >= (to - from) * FILLED
        }
    }
}

/// The stations in a stretch where a line is drawn from face to face of the wall, on whatever layer: jambs of openings.
pub fn jambs(scene: &Scene, wall: &Wall, (from, to): (f64, f64)) -> Vec<f64> {
    let half = wall.thickness() / 2.0;
    let mut across: Vec<(f64, (f64, f64))> = Vec::new();
    for s in scene.segments.iter().filter(|s| !s.hatch && !scene.is_hidden(&s.layer)) {
        let [a, b] = [s.a, s.b].map(|p| (wall.axis.t(p), wall.axis.off(p) - wall.middle()));
        let (at, low, high) = ((a.0 + b.0) / 2.0, a.1.min(b.1), a.1.max(b.1));
        if at >= from && at <= to && (a.0 - b.0).abs() <= 0.1 * (high - low) && low >= -half - LOOSE_MM && high <= half + LOOSE_MM {
            across.push((at, (low.max(-half), high.min(half))));
        }
    }
    // It may be drawn in pieces, one for each layer of the wall.
    let whole = |at: f64| union(across.iter().filter(|s| (s.0 - at).abs() <= SAME_JAMB_MM).map(|s| s.1).collect()).iter().map(|p| p.1 - p.0).sum::<f64>() >= JAMB_COVERS * wall.thickness();
    across.iter().map(|s| s.0).filter(|&at| whole(at)).collect()
}

/// Stations of a line that is drawn within the wall.
fn stretch(sign: &Sign, wall: &Wall) -> Option<(f64, f64)> {
    let line = sign.line?;
    let inside = line.iter().all(|&p| (wall.axis.off(p) - wall.middle()).abs() <= wall.thickness() / 2.0 + LOOSE_MM);
    let (a, b) = (wall.axis.t(line[0]), wall.axis.t(line[1]));
    inside.then_some((a.min(b), a.max(b)))
}

/// Whether the signs say that a door stands between the end of a wall and the side of another one: its lines begin in the
/// body of the wall that is not there, or its mark stands closer to it than to any opening that is known.
pub fn at_end(signs: &[Sign], wall: &Wall, gap: (f64, f64), walls: &[Wall]) -> bool {
    let inside = |p: [f64; 2]| inside(wall, gap, p);
    signs.iter().filter(|s| s.usage != Some(OpeningUse::Window)).any(|s| match s.line {
        Some(ends) => ends.iter().any(|&p| inside(p)),
        None if s.mark => {
            let Some(here) = distance(s, wall, gap.0, gap.1) else { return false };
            let others = walls.iter().flat_map(|w| w.gaps.iter().filter_map(|g| distance(s, w, g.t.0, g.t.1)));
            !others.into_iter().any(|d| d <= here)
        }
        // The leaf hangs on one side of the break.
        None => s.usage == Some(OpeningUse::Door) && inside(s.at),
    })
}

/// A frame and the hinges of a door take no more than this at each side of its opening.
const JAMB_MM: f64 = 150.0;

/// Whether one or two doors shut the whole stretch along the line of a wall: a leaf goes from its hinge to where its swing
/// ends. The other end of the swing is where the leaf itself is drawn, open.
pub fn shut(scene: &Scene, wall: &Wall, gap: (f64, f64)) -> bool {
    let inside = |p: [f64; 2]| (wall.axis.off(p) - wall.middle()).abs() <= wall.thickness() / 2.0 + LOOSE_MM;
    let near = |a: [f64; 2], b: [f64; 2]| (a[0] - b[0]).hypot(a[1] - b[1]) <= LOOSE_MM;
    let is_open = |s: &Swing, end: [f64; 2]| scene.segments.iter().any(|l| near(l.a, s.centre) && near(l.b, end) || near(l.b, s.centre) && near(l.a, end));
    let leaf = |s: &Swing| {
        let end = s.ends.into_iter().find(|e| inside(*e) && !is_open(s, *e)).filter(|_| inside(s.centre))?;
        let (a, b) = (wall.axis.t(s.centre), wall.axis.t(end));
        Some((a.min(b), a.max(b))).filter(|(a, b)| *a >= gap.0 - LOOSE_MM && *b <= gap.1 + LOOSE_MM)
    };
    let mut leaves: Vec<(f64, f64)> = scene.swings.iter().filter(|s| DOOR_MM.contains(&s.radius)).filter_map(leaf).collect();
    leaves.sort_by(|a, b| a.0.total_cmp(&b.0));
    let reached = leaves.iter().fold(gap.0, |to, (a, b)| if *a <= to + JAMB_MM { to.max(*b) } else { to });
    !leaves.is_empty() && reached >= gap.1 - JAMB_MM
}

/// Shorter lines on the layers of openings are ends of frames.
const PANE_MM: f64 = 50.0;

/// Lines of windows along a direction: the offset of each and its stretch. Leaves of doors stand beside other walls.
pub fn along(signs: &[Sign], axis: &Axis) -> Vec<(f64, (f64, f64))> {
    let line = |s: &Sign| {
        let [a, b] = s.line?.map(|p| (axis.t(p), axis.off(p)));
        let long = (a.0 - b.0).abs();
        (long >= PANE_MM && (a.1 - b.1).abs() <= 0.02 * long).then(|| ((a.1 + b.1) / 2.0, (a.0.min(b.0), a.0.max(b.0))))
    };
    signs.iter().filter(|s| s.usage == Some(OpeningUse::Window)).filter_map(line).collect()
}

/// Windows stand so close beside the edge of a slab or a plinth that was taken for a wall, along such a share of it.
const PAST_MM: f64 = 700.0;
const PAST: f64 = 0.3;

/// Walls without openings past which windows are drawn, on one side of them and in no other wall.
pub fn past(signs: &[Sign], walls: &[Wall]) -> Vec<usize> {
    let windows: Vec<[[f64; 2]; 2]> = signs.iter().filter(|s| s.usage == Some(OpeningUse::Window)).filter_map(|s| s.line).collect();
    let in_wall = |p: [f64; 2]| walls.iter().any(|w| (w.axis.off(p) - w.middle()).abs() <= w.thickness() / 2.0 + LOOSE_MM && w.axis.t(p) >= w.start && w.axis.t(p) <= w.end);
    let free: Vec<[[f64; 2]; 2]> = windows.into_iter().filter(|[a, b]| !in_wall([0, 1].map(|k| (a[k] + b[k]) / 2.0))).collect();
    let is_past = |w: &Wall| {
        let on = |side: f64| {
            let beside = free.iter().filter_map(|line| {
                let [a, b] = line.map(|p| (w.axis.t(p), (w.axis.off(p) - w.middle()) * side - w.thickness() / 2.0));
                let near = (a.1 - b.1).abs() <= LOOSE_MM && a.1 > 0.0 && a.1 <= PAST_MM;
                let (from, to) = (a.0.min(b.0).max(w.start), a.0.max(b.0).min(w.end));
                (near && to > from).then_some((from, to))
            });
            union(beside.collect()).iter().map(|(a, b)| b - a).sum::<f64>()
        };
        w.gaps.is_empty() && on(1.0).max(on(-1.0)) >= PAST * (w.end - w.start)
    };
    (0..walls.len()).filter(|&i| is_past(&walls[i])).collect()
}

/// How far the sign stands from the middle of the wall.
fn aside(sign: &Sign, wall: &Wall) -> f64 {
    wall.axis.off(sign.at) - wall.middle()
}

/// Windows and doors drawn over a wall whose faces run on without a break.
pub fn over(signs: &[Sign], wall: &Wall) -> Vec<(f64, f64)> {
    let lines = signs.iter().filter_map(|s| Some((stretch(s, wall)?, aside(s, wall))));
    let lines: Vec<((f64, f64), f64)> = lines.filter(|((a, b), _)| *a >= wall.start && *b <= wall.end).collect();
    let mut drawn: Vec<(f64, f64)> = lines.iter().map(|l| l.0).collect();
    drawn.iter_mut().for_each(|d| d.1 += LOOSE_MM);
    let mut found = union(drawn);
    found.iter_mut().for_each(|d| d.1 -= LOOSE_MM);
    // The cross lines alone may be anything, and so may lines along one face: the leaf of an open door lies there.
    let half = wall.thickness() / 2.0;
    found.retain(|(a, b)| {
        let along = lines.iter().filter(|((from, to), _)| to - from >= MIN_OPENING_MM && *from >= a - 1.0 && *to <= b + 1.0).map(|l| l.1);
        let (low, high) = along.clone().fold((f64::MAX, f64::MIN), |(low, high), off| (low.min(off), high.max(off)));
        let through = low <= 1.0 - half && high >= half - 1.0;
        b - a >= MIN_OPENING_MM && (through || along.into_iter().any(|off| off.abs() < half - 1.0))
    });
    // Not where the wall is already broken.
    found.retain(|(a, b)| !wall.gaps.iter().any(|g| g.t.0 < b - 1.0 && g.t.1 > a + 1.0));
    found
}
