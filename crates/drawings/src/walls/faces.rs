//! Wall-layer lines grouped by direction, and recognition of the short lines that close a wall.

use std::collections::HashMap;
use std::f64::consts::PI;
use std::ops::Range;

use super::{EPS, Limits, SLOP_MM, dot, sub, union};
use crate::Extents;
use crate::scene::{Area, Hatched, Segment};

const SAME_ANGLE: f64 = 0.001;
/// A line that is drawn or measured askew is turned by no more than this. It is taken by its middle, and its ends stand no
/// further than `SLOP_MM` from there.
const ASKEW: f64 = 0.02;
/// A main direction has so many times more lines, by their length.
const MAIN: f64 = 5.0;
/// A hatch is probed at places so far apart.
const PROBE_MM: f64 = 25.0;

/// A direction: `u` along the lines, `n` to the left of it. A point is (t, off) = (p·u, p·n).
#[derive(Clone, Copy)]
pub struct Axis {
    pub u: [f64; 2],
    pub n: [f64; 2],
}

impl Axis {
    pub fn t(&self, p: [f64; 2]) -> f64 {
        dot(p, self.u)
    }

    pub fn off(&self, p: [f64; 2]) -> f64 {
        dot(p, self.n)
    }

    pub fn point(&self, t: f64, off: f64) -> [f64; 2] {
        [t * self.u[0] + off * self.n[0], t * self.u[1] + off * self.n[1]]
    }

    pub fn parallel(&self, other: &Axis) -> bool {
        super::cross(self.u, other.u).abs() < 0.02
    }

    pub fn square(&self, other: &Axis) -> bool {
        dot(self.u, other.u).abs() < 0.02
    }
}

pub struct Stroke {
    pub dir: usize,
    pub t: (f64, f64),
    pub off: f64,
    pub layer: String,
}

/// All pieces of one infinite straight line.
pub struct FaceLine {
    pub off: f64,
    pub pieces: Vec<(f64, f64)>,
    /// The pieces without the lines that only close a wall.
    pub faces: Vec<(f64, f64)>,
}

impl FaceLine {
    fn run(&self) -> f64 {
        self.pieces.iter().map(|p| p.1 - p.0).sum()
    }
}

/// An end of a drawn piece.
struct End {
    at: [f64; 2],
    dir: usize,
    /// Total length drawn on its line.
    run: f64,
    /// Which way along the direction the piece goes from this end.
    way: f64,
}

fn length(s: &Segment) -> f64 {
    let d = sub(s.b, s.a);
    d[0].hypot(d[1])
}

/// Lines of one direction together. What is drawn by hand may be a little askew: when no line of a direction steps aside of a
/// main one by more than a few millimetres, they are one direction.
fn straightened(angled: Vec<(f64, &Segment)>) -> Vec<Vec<(f64, &Segment)>> {
    let mut groups: Vec<Vec<(f64, &Segment)>> = Vec::new();
    for line in angled {
        match groups.last_mut() {
            Some(group) if line.0 - group[0].0 < SAME_ANGLE => group.push(line),
            _ => groups.push(vec![line]),
        }
    }
    // The angle of its longest line and the length of all of them.
    let about: Vec<(f64, f64)> = groups
        .iter()
        .map(|g| {
            let longest = g.iter().max_by(|a, b| length(a.1).total_cmp(&length(b.1)));
            (longest.map_or(0.0, |l| l.0), g.iter().map(|l| length(l.1)).sum())
        })
        .collect();
    let mut out: Vec<Vec<(f64, &Segment)>> = vec![Vec::new(); groups.len()];
    for (g, group) in groups.into_iter().enumerate() {
        let belongs = |h: &usize| {
            about[*h].1 >= MAIN * about[g].1
                && group.iter().all(|line| {
                    let turned = (line.0 - about[*h].0).rem_euclid(PI);
                    let turned = turned.min(PI - turned);
                    turned <= ASKEW && turned * length(line.1) <= 2.0 * SLOP_MM
                })
        };
        let main = (0..about.len()).filter(belongs).max_by(|&a, &b| about[a].1.total_cmp(&about[b].1));
        out[main.unwrap_or(g)].extend(group);
    }
    out.retain(|g| !g.is_empty());
    out
}

pub struct Drawing {
    pub dirs: Vec<Axis>,
    /// Lines as drawn, by direction and then by offset.
    pub strokes: Vec<Stroke>,
    /// Which strokes go in each direction and how far from the origin along it they get.
    ranges: Vec<(Range<usize>, f64)>,
    /// Per direction, sorted by offset.
    pub lines: Vec<Vec<FaceLine>>,
    /// Hatched bodies with their boxes.
    pub solids: Vec<(Extents, Area)>,
}

impl Drawing {
    pub fn new(segments: &[&Segment], areas: Vec<Area>, limits: &Limits) -> Self {
        let mut angled: Vec<(f64, &Segment)> = segments
            .iter()
            .filter_map(|s| {
                let d = sub(s.b, s.a);
                if d[0].hypot(d[1]) <= EPS {
                    return None;
                }
                let mut angle = d[1].atan2(d[0]).rem_euclid(PI);
                // Keep horizontal lines in one group and point every direction rightwards or up.
                if angle > PI / 2.0 + SAME_ANGLE {
                    angle -= PI;
                }
                Some((angle, *s))
            })
            .collect();
        angled.sort_by(|a, b| a.0.total_cmp(&b.0));

        let solids = areas.into_iter().filter_map(|a| Some((Extents::of(a.loops.iter().flatten().copied())?, a))).collect();
        let mut drawing = Drawing { dirs: Vec::new(), strokes: Vec::new(), ranges: Vec::new(), lines: Vec::new(), solids };
        for group in straightened(angled) {
            drawing.group(&group);
        }
        drawing.close_lines(limits);
        drawing
    }

    fn group(&mut self, group: &[(f64, &Segment)]) {
        let longest = group.iter().max_by(|a, b| length(a.1).total_cmp(&length(b.1)));
        let Some(angle) = longest.map(|l| l.0) else { return };
        let axis = Axis { u: [angle.cos(), angle.sin()], n: [-angle.sin(), angle.cos()] };
        let dir = self.dirs.len();
        self.dirs.push(axis);
        let first = self.strokes.len();
        for (_, s) in group {
            let (a, b) = (axis.t(s.a), axis.t(s.b));
            let off = (axis.off(s.a) + axis.off(s.b)) / 2.0;
            self.strokes.push(Stroke { dir, t: (a.min(b), a.max(b)), off, layer: s.layer.clone() });
        }
        let own = &mut self.strokes[first..];
        own.sort_by(|a, b| a.off.total_cmp(&b.off));
        let far = own.iter().map(|s| s.t.0.abs().max(s.t.1.abs())).fold(0.0, f64::max);
        self.ranges.push((first..first + own.len(), far));
        let mut lines: Vec<FaceLine> = Vec::new();
        for s in &self.strokes[first..] {
            match lines.last_mut() {
                Some(line) if s.off - line.off <= EPS => line.pieces.push(s.t),
                _ => lines.push(FaceLine { off: s.off, pieces: vec![s.t], faces: Vec::new() }),
            }
        }
        for line in &mut lines {
            line.pieces = union(std::mem::take(&mut line.pieces));
        }
        self.lines.push(lines);
    }

    /// A line across the end of two faces that both run further than it does closes a wall and is not a face. Between the
    /// corner of a house and a window near it stands a piece whose outer face touches a jamb: that one is short.
    fn close_lines(&mut self, limits: &Limits) {
        let cell = |p: [f64; 2]| ((p[0] / 2.0).floor() as i64, (p[1] / 2.0).floor() as i64);
        let mut ends: HashMap<(i64, i64), Vec<End>> = HashMap::new();
        for (dir, lines) in self.lines.iter().enumerate() {
            let axis = self.dirs[dir];
            for line in lines {
                for &(a, b) in &line.pieces {
                    for (t, way) in [(a, 1.0), (b, -1.0)] {
                        let p = axis.point(t, line.off);
                        ends.entry(cell(p)).or_default().push(End { at: p, dir, run: line.run(), way });
                    }
                }
            }
        }
        let touching = |p: [f64; 2]| {
            let c = cell(p);
            (-1..=1).flat_map(move |x| (-1..=1).map(move |y| (c.0 + x, c.1 + y))).filter_map(|k| ends.get(&k)).flatten().filter(move |e| {
                let d = sub(e.at, p);
                d[0].hypot(d[1]) <= EPS
            })
        };
        let mut faces = Vec::new();
        for (dir, lines) in self.lines.iter().enumerate() {
            let axis = self.dirs[dir];
            for (index, line) in lines.iter().enumerate() {
                for &(a, b) in &line.pieces {
                    let length = b - a;
                    let short = length >= limits.min_mm - EPS && length <= limits.max_mm + EPS;
                    let closes = short
                        && touching(axis.point(a, line.off)).any(|p| {
                            let from_a = &self.dirs[p.dir];
                            // Which side of this line the face goes to.
                            let side = |e: &End| (e.way * dot(self.dirs[e.dir].u, axis.n)).signum();
                            axis.square(from_a)
                                && touching(axis.point(b, line.off)).any(|q| {
                                    self.dirs[q.dir].parallel(from_a) && side(p) == side(q) && line.run() < p.run.max(q.run) - EPS && length <= p.run.min(q.run) + EPS
                                })
                        });
                    if !closes {
                        faces.push((dir, index, (a, b)));
                    }
                }
            }
        }
        for (dir, index, piece) in faces {
            self.lines[dir][index].faces.push(piece);
        }
    }

    /// Offsets covered by lines square to `axis` at the station `t`: (all of them, only those no wider than the band).
    pub fn across(&self, axis: &Axis, t: f64, band: (f64, f64)) -> (bool, bool) {
        let slack = SLOP_MM.min((band.1 - band.0) / 5.0);
        let mut any = Vec::new();
        let mut own = Vec::new();
        for (other, (range, far)) in self.dirs.iter().zip(&self.ranges).filter(|(other, _)| axis.square(other)) {
            // A square direction may be slightly off, then the offset alone does not tell the station.
            let (scale, slack) = (dot(other.n, axis.u), dot(other.u, axis.u).abs() * far + EPS * 2.0);
            let (low, high) = ((t - slack) / scale, (t + slack) / scale);
            let (low, high) = (low.min(high), low.max(high));
            let strokes = &self.strokes[range.clone()];
            let from = strokes.partition_point(|s| s.off < low);
            for s in strokes[from..].iter().take_while(|s| s.off <= high) {
                let ends = [s.t.0, s.t.1].map(|v| other.point(v, s.off));
                if ends.iter().any(|&p| (axis.t(p) - t).abs() > EPS * 2.0) {
                    continue;
                }
                let (a, b) = (axis.off(ends[0]), axis.off(ends[1]));
                let range = (a.min(b), a.max(b));
                any.push(range);
                if range.0 >= band.0 - SLOP_MM && range.1 <= band.1 + SLOP_MM {
                    own.push(range);
                }
            }
        }
        let covers = |list: Vec<(f64, f64)>| union(list).iter().any(|r| r.0 <= band.0 + slack && r.1 >= band.1 - slack);
        (covers(any), covers(own))
    }

    /// The hatch at a point.
    pub fn hatched(&self, p: [f64; 2]) -> Option<&Hatched> {
        self.solids.iter().find(|(around, area)| around.has(p) && area.has(p)).map(|(_, area)| &area.how)
    }

    /// Which stretches of a line lie in hatched bodies.
    pub fn along(&self, axis: &Axis, off: f64, (from, to): (f64, f64)) -> Vec<(f64, f64)> {
        let mut out = Vec::new();
        let Some(line) = Extents::of([axis.point(from, off), axis.point(to, off)]) else { return out };
        for (_, area) in self.solids.iter().filter(|(e, _)| (0..2).all(|k| e.min_mm[k] <= line.max_mm[k] && e.max_mm[k] >= line.min_mm[k])) {
            let sides = area.loops.iter().flat_map(|l| (0..l.len()).map(|i| (l[i], l[(i + 1) % l.len()])));
            let crossed = |(a, b): ([f64; 2], [f64; 2])| {
                let (a, b) = ([axis.t(a), axis.off(a) - off], [axis.t(b), axis.off(b) - off]);
                ((a[1] > 0.0) != (b[1] > 0.0)).then(|| a[0] + (b[0] - a[0]) * a[1] / (a[1] - b[1]))
            };
            let mut at: Vec<f64> = sides.filter_map(crossed).collect();
            at.sort_by(f64::total_cmp);
            out.extend(at.as_chunks::<2>().0.iter().map(|c| (c[0].max(from), c[1].min(to))).filter(|p| p.1 > p.0));
        }
        union(out)
    }

    /// Whether a stretch of a band is hatched all along.
    pub fn solid(&self, axis: &Axis, (from, to): (f64, f64), band: (f64, f64)) -> bool {
        let count = ((to - from).abs() / PROBE_MM).ceil().max(1.0) as usize;
        let at = |i: usize| from + (to - from) * (i as f64 + 0.5) / count as f64;
        !self.solids.is_empty() && (0..count).all(|i| [0.2, 0.5, 0.8].iter().all(|k| self.hatched(axis.point(at(i), band.0 + (band.1 - band.0) * k)).is_some()))
    }

    /// The nearest station to `t`, not further than `reach`, where a line crosses the whole band.
    pub fn nearest_across(&self, axis: &Axis, t: f64, band: (f64, f64), reach: f64) -> Option<f64> {
        let mut best: Option<f64> = None;
        for (other, (range, _)) in self.dirs.iter().zip(&self.ranges).filter(|(other, _)| axis.square(other)) {
            for s in &self.strokes[range.clone()] {
                let ends = [s.t.0, s.t.1].map(|v| other.point(v, s.off));
                let at = (axis.t(ends[0]) + axis.t(ends[1])) / 2.0;
                if (at - t).abs() <= best.map_or(reach, |b: f64| (b - t).abs()) && self.across(axis, at, band).0 {
                    best = Some(at);
                }
            }
        }
        best
    }
}
