//! Hatching: the outline of the area and the lines of its pattern.

use crate::Extents;
use crate::art;
use crate::file::Entity;

/// Strokes of all patterns of one picture.
pub const MAX_STROKES: usize = 400_000;

pub struct Hatch {
    pub layer: String,
    pub loops: Vec<Vec<[f64; 2]>>,
    pub families: Vec<Family>,
}

/// Parallel lines of a pattern.
pub struct Family {
    /// A point of the first line; every next line is shifted by `step`.
    pub from: [f64; 2],
    pub step: [f64; 2],
    /// The way along a line for one unit of the dashes.
    pub along: [f64; 2],
    /// Strokes and, below zero, gaps between them; empty for an unbroken line.
    pub dashes: Vec<f64>,
}

struct Cursor {
    pairs: Vec<(i32, f64)>,
    at: usize,
}

impl Cursor {
    /// The next pair, if it has this code.
    fn take(&mut self, code: i32) -> Option<f64> {
        let pair = self.pairs.get(self.at).filter(|p| p.0 == code)?;
        self.at += 1;
        Some(pair.1)
    }

    fn point(&mut self, code: i32) -> Option<[f64; 2]> {
        Some([self.take(code)?, self.take(code + 10)?])
    }

    fn find(&mut self, code: i32) -> Option<f64> {
        self.at += self.pairs[self.at..].iter().position(|p| p.0 == code)?;
        self.take(code)
    }

    /// A number of things that cannot be more than the pairs that are left.
    fn count(&mut self, code: i32) -> Option<usize> {
        let v = self.find(code)?;
        (v >= 0.0 && v <= (self.pairs.len() - self.at) as f64).then_some(v as usize)
    }
}

/// One loop of an outline, side by side. A straight side has two points, a curved one more.
type Outline = Vec<Vec<[f64; 2]>>;

pub fn joined(outline: Outline) -> Vec<[f64; 2]> {
    outline.into_iter().flatten().collect()
}

/// A hatched area in the coordinates of the object.
pub struct Body {
    pub loops: Vec<Outline>,
    /// Filled with a colour, without lines.
    pub solid: bool,
    pub families: Vec<Family>,
}

/// Why nothing can be said about a hatched area.
pub const NO_OUTLINE: &str = "hatch that has no outline in the file";
pub const BROKEN: &str = "hatch with damaged data";
/// The area is known, the lines are not.
pub const NO_LINES: &str = "hatch that has no pattern lines in the file";

pub fn read(e: &Entity) -> Result<Body, &'static str> {
    let mut c = Cursor { pairs: e.pairs.iter().filter_map(|(code, v)| Some((*code, v.number()?))).collect(), at: 0 };
    let solid = e.flags(70) == 1;
    let (loops, whole) = loops(&mut c);
    if loops.is_empty() {
        return Err(if whole { NO_OUTLINE } else { BROKEN });
    }
    let families = if solid { Vec::new() } else { families(&mut c).ok_or(BROKEN)? };
    Ok(Body { loops, solid, families })
}

/// The loops that can be read, and whether that is all of them.
fn loops(c: &mut Cursor) -> (Vec<Outline>, bool) {
    let mut out = Vec::new();
    let Some(count) = c.count(91) else { return (out, c.pairs.iter().all(|p| p.0 != 91)) };
    for _ in 0..count {
        let mut one = || {
            let kind = c.find(92)? as i64;
            let count = c.count(93)?;
            if kind & 2 != 0 { polyline(c, count) } else { edges(c, count) }
        };
        let Some(outline) = one() else { return (out, false) };
        if outline.iter().map(Vec::len).sum::<usize>() > 2 {
            out.push(outline);
        }
    }
    (out, true)
}

fn families(c: &mut Cursor) -> Option<Vec<Family>> {
    let Some(count) = c.count(78) else { return Some(Vec::new()) };
    let one = |_| {
        let angle = c.find(53)?.to_radians();
        let (from, step) = ([c.take(43)?, c.take(44)?], [c.take(45)?, c.take(46)?]);
        let dashes = (0..c.count(79)?).map(|_| c.take(49)).collect::<Option<_>>()?;
        Some(Family { from, step, along: [angle.cos(), angle.sin()], dashes })
    };
    (0..count).map(one).collect()
}

fn polyline(c: &mut Cursor, count: usize) -> Option<Outline> {
    let mut corners = Vec::with_capacity(count);
    for _ in 0..count {
        corners.push((c.point(10)?, c.take(42).unwrap_or(0.0)));
    }
    let side = |(i, &(a, bulge)): (usize, &([f64; 2], f64))| {
        let b = corners[(i + 1) % count].0;
        if bulge.abs() > 1e-9 { art::bulge(a, b, bulge) } else { vec![a, b] }
    };
    Some(corners.iter().enumerate().map(side).collect())
}

fn edges(c: &mut Cursor, count: usize) -> Option<Outline> {
    let mut out: Outline = Vec::new();
    for _ in 0..count {
        let mut edge = match c.find(72)? as i64 {
            1 => vec![c.point(10)?, c.point(11)?],
            2 => {
                let (centre, radius) = (c.point(10)?, c.take(40)?);
                let (from, to) = (c.take(50)?, c.take(51)?);
                turn(centre, [radius, 0.0], [0.0, radius], from, to, c.take(73)? != 0.0)
            }
            3 => {
                let (centre, major, ratio) = (c.point(10)?, c.point(11)?, c.take(40)?);
                let (from, to) = (c.take(50)?, c.take(51)?);
                turn(centre, major, [-major[1] * ratio, major[0] * ratio], from, to, c.take(73)? != 0.0)
            }
            4 => spline(c)?,
            _ => return None,
        };
        // A side may be written from its end.
        if let (Some(&last), Some(&first), Some(&end)) = (out.last().and_then(|side| side.last()), edge.first(), edge.last()) {
            let far = |p: [f64; 2]| (p[0] - last[0]).hypot(p[1] - last[1]);
            if far(end) < far(first) {
                edge.reverse();
            }
        }
        out.push(edge);
    }
    Some(out)
}

/// A part of a circle or an ellipse. Clockwise ones are written with their angles counted clockwise.
fn turn(centre: [f64; 2], major: [f64; 2], minor: [f64; 2], from: f64, to: f64, anticlockwise: bool) -> Vec<[f64; 2]> {
    let sweep = if (to - from).abs() >= 360.0 - 1e-9 { 360.0 } else { (to - from).rem_euclid(360.0) };
    let sign = if anticlockwise { 1.0 } else { -1.0 };
    let steps = art::steps(sweep);
    let angles = (0..=steps).map(|i| (sign * (from + sweep * i as f64 / steps as f64)).to_radians());
    angles.map(|a| [0, 1].map(|k| centre[k] + major[k] * a.cos() + minor[k] * a.sin())).collect()
}

fn spline(c: &mut Cursor) -> Option<Vec<[f64; 2]>> {
    let mut e = Entity::new("SPLINE").with(71, c.find(94)?);
    let (knots, controls) = (c.count(95)?, c.count(96)?);
    for _ in 0..knots {
        e = e.with(40, c.take(40)?);
    }
    for _ in 0..controls {
        e = e.at(10, &c.point(10)?);
        if let Some(weight) = c.take(42) {
            e = e.with(41, weight);
        }
    }
    art::spline(&e)
}

impl Hatch {
    /// The strokes inside the outline and the window. False when lines closer than `finest` would merge.
    pub fn strokes(&self, window: Extents, finest: f64, draw: &mut impl FnMut([f64; 2], [f64; 2])) -> bool {
        let size = |v: [f64; 2]| v[0].hypot(v[1]);
        let apart = |f: &Family| (f.step[0] * -f.along[1] + f.step[1] * f.along[0]) / size(f.along);
        if self.families.iter().any(|f| !apart(f).is_finite() || apart(f).abs() < finest) {
            return false;
        }
        let mut seen = window;
        for k in 0..2 {
            let values = || self.loops.iter().flatten().map(|p| p[k]);
            seen.min_mm[k] = seen.min_mm[k].max(values().fold(f64::INFINITY, f64::min));
            seen.max_mm[k] = seen.max_mm[k].min(values().fold(f64::NEG_INFINITY, f64::max));
            if seen.min_mm[k] >= seen.max_mm[k] {
                return true;
            }
        }
        let corners = [[seen.min_mm[0], seen.min_mm[1]], [seen.max_mm[0], seen.min_mm[1]], seen.max_mm, [seen.min_mm[0], seen.max_mm[1]]];
        for f in &self.families {
            let unit = f.along.map(|v| v / size(f.along));
            let gap = apart(f);
            // Distances across the lines from the first of them, and along it.
            let across = |p: [f64; 2]| (p[0] - f.from[0]) * -unit[1] + (p[1] - f.from[1]) * unit[0];
            let along = |p: [f64; 2]| (p[0] - f.from[0]) * unit[0] + (p[1] - f.from[1]) * unit[1];
            let numbers = corners.map(|p| across(p) / gap);
            let (low, high) = (numbers.iter().copied().fold(f64::INFINITY, f64::min).ceil(), numbers.iter().copied().fold(f64::NEG_INFINITY, f64::max).floor());
            let reach = corners.map(along);
            let (near, far) = (reach.iter().copied().fold(f64::INFINITY, f64::min), reach.iter().copied().fold(f64::NEG_INFINITY, f64::max));
            if high - low > 20_000.0 {
                return false;
            }
            let shift = f.step[0] * unit[0] + f.step[1] * unit[1];
            let dashes: Vec<f64> = f.dashes.iter().map(|d| d * size(f.along)).collect();
            let mut crossings = Vec::new();
            let mut number = low;
            while number <= high {
                let off = number * gap;
                crossings.clear();
                for outline in &self.loops {
                    for (i, &a) in outline.iter().enumerate() {
                        let b = outline[(i + 1) % outline.len()];
                        let (da, db) = (across(a) - off, across(b) - off);
                        if (da < 0.0) != (db < 0.0) {
                            crossings.push(along(a) + (along(b) - along(a)) * da / (da - db));
                        }
                    }
                }
                crossings.sort_by(f64::total_cmp);
                let at = |t: f64| [f.from[0] + unit[0] * t - unit[1] * off, f.from[1] + unit[1] * t + unit[0] * off];
                for [from, to] in crossings.as_chunks().0 {
                    broken(&dashes, number * shift, (from.max(near), to.min(far)), finest, &mut |a, b| draw(at(a), at(b)));
                }
                number += 1.0;
            }
        }
        true
    }
}

/// Strokes of a dashed line on a stretch of it; the pattern begins at `start` and repeats both ways.
fn broken(dashes: &[f64], start: f64, (from, to): (f64, f64), finest: f64, draw: &mut impl FnMut(f64, f64)) {
    let period: f64 = dashes.iter().map(|d| d.abs()).sum();
    if from >= to {
        return;
    }
    if period < 2.0 * finest {
        return draw(from, to);
    }
    let mut at = start + ((from - start) / period).floor() * period;
    while at < to {
        for d in dashes {
            if *d >= 0.0 {
                // A dash of no length is a dot.
                let (a, b) = (at.max(from), (at + d.max(finest)).min(to));
                if a < b {
                    draw(a, b);
                }
            }
            at += d.abs();
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn entity(text: &str) -> Entity {
        text.split('|').fold(Entity::new("HATCH"), |e, p| {
            let (code, value) = p.split_once(' ').unwrap();
            e.with(code.parse().unwrap(), value)
        })
    }

    /// A square of 1000 with a round hole of 100 in its middle.
    const OUTLINE: &str = "91 2|92 1|93 4|72 1|10 0|20 0|11 1000|21 0|72 1|10 1000|20 0|11 1000|21 1000|72 1|10 1000|20 1000|11 0|21 1000|72 1|10 0|20 1000|11 0|21 0|97 0|92 16|93 1|72 2|10 500|20 500|40 100|50 0|51 360|73 0|97 0";

    fn drawn(e: &Entity, finest: f64) -> Option<Vec<([f64; 2], [f64; 2])>> {
        let body = read(e).unwrap();
        let mut out = Vec::new();
        let window = Extents { min_mm: [-1e6; 2], max_mm: [1e6; 2] };
        let loops = body.loops.into_iter().map(joined).collect();
        Hatch { layer: String::new(), loops, families: body.families }.strokes(window, finest, &mut |a, b| out.push((a, b))).then_some(out)
    }

    #[test]
    fn lines_stop_at_the_outline_and_go_round_a_hole() {
        // Horizontal lines through 0, 250, 500 and so on.
        let e = entity(&format!("2 LINE|70 0|{OUTLINE}|75 0|76 1|78 1|53 0|43 0|44 0|45 0|46 250|79 0"));
        let got = drawn(&e, 1.0).unwrap();
        let on = |y: f64| got.iter().filter(|s| (s.0[1] - y).abs() < 1e-6).map(|s| [s.0[0].round(), s.1[0].round()]).collect::<Vec<_>>();
        assert_eq!(on(250.0), [[0.0, 1000.0]]);
        assert_eq!(on(500.0), [[0.0, 400.0], [600.0, 1000.0]]);
        assert!(drawn(&e, 300.0).is_none(), "lines closer than can be told apart");
    }

    #[test]
    fn dashes_keep_their_places() {
        // A vertical line at x = 100: strokes of 200, gaps of 100, counted from y = 50.
        let e = entity(&format!("2 DASH|70 0|{OUTLINE}|75 0|76 1|78 1|53 90|43 100|44 50|45 2000|46 0|79 2|49 200|49 -100"));
        let got: Vec<[f64; 2]> = drawn(&e, 1.0).unwrap().iter().map(|s| [s.0[1].round(), s.1[1].round()]).collect();
        assert_eq!(got, [[50.0, 250.0], [350.0, 550.0], [650.0, 850.0], [950.0, 1000.0]]);
    }

    #[test]
    fn a_solid_fill_has_only_an_outline() {
        let Body { loops, solid, families } = read(&entity(&format!("2 SOLID|70 1|{OUTLINE}|75 0|76 1"))).unwrap();
        assert_eq!((loops.len(), loops[0].len(), loops[0][1].as_slice(), solid, families.len()), (2, 4, &[[1000.0, 0.0], [1000.0, 1000.0]][..], true, 0));
        let bulged = entity("2 SOLID|70 1|91 1|92 3|72 1|73 1|93 2|10 0|20 0|42 1|10 100|20 0|42 1|97 0|75 0|76 1");
        let loops = read(&bulged).unwrap().loops;
        assert!(loops[0].iter().flatten().all(|p| ((p[0] - 50.0).hypot(p[1]) - 50.0).abs() < 1e-9), "a circle of two halves");
    }

    #[test]
    fn what_is_missing_is_named() {
        for (text, why) in [("2 X|70 0", NO_OUTLINE), ("70 1|91 1|92 1|93 0|97 0", NO_OUTLINE), ("70 1|91 1|92 1|93 1|72 9", BROKEN), ("70 1|91 5000000|92 1", BROKEN)] {
            assert_eq!(read(&entity(text)).err(), Some(why), "{text}");
        }
        // The area is known even when its lines are not.
        let bare = read(&entity("70 0|91 1|92 2|93 3|10 0|20 0|10 1|20 0|10 1|20 1|78 0")).unwrap();
        assert!(!bare.solid && bare.families.is_empty() && bare.loops.len() == 1);
    }
}
