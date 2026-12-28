//! Hatches that are drawn by their lines one by one, as all of them are on a printed sheet: strokes at equal steps that run
//! aslant from side to side of a body. They become hatched areas; the lines on which the strokes end give the outline.

use std::cmp::Reverse;
use std::collections::{BTreeMap, HashMap};
use std::f64::consts::PI;

use crate::Extents;
use crate::scene::{Area, Hatched, Segment};
use crate::walls::{cross, dot, sub};

type P = [f64; 2];

/// A stroke ends on a side of its body with this accuracy: printed files round their numbers.
const ON_MM: f64 = 4.0;
/// The side on which a stroke ends is turned from it by 20 degrees at least. This is the sine.
const ASLANT: f64 = 0.34;
const STEP_MM: (f64, f64) = (8.0, 1500.0);
/// A step is one when it comes so many times twice in a row.
const REGULAR: usize = 6;
/// So many strokes of a kind are enough to learn its step.
const SAMPLE: usize = 1500;
/// Lines are looked for in cells of this size, so far around the ends of strokes.
const CELL_MM: f64 = 400.0;
const AROUND_MM: f64 = 450.0;
/// Strokes of two hatches of one layer cover the same body when such a share of the one lies in the other.
const SAME_BODY: f64 = 0.8;

fn length(v: P) -> f64 {
    v[0].hypot(v[1])
}

/// The numbers of the segments that pass near the ends of strokes, by cells.
struct Net(HashMap<(i64, i64), Vec<usize>>);

fn cell(v: f64) -> i64 {
    (v / CELL_MM).floor() as i64
}

impl Net {
    fn cells(p: P) -> impl Iterator<Item = (i64, i64)> {
        let range = move |k: usize| cell(p[k] - AROUND_MM)..=cell(p[k] + AROUND_MM);
        range(0).flat_map(move |x| range(1).map(move |y| (x, y)))
    }

    fn new(segments: &[Segment], ends: impl Iterator<Item = P>, is_seen: &dyn Fn(&Segment) -> bool) -> Self {
        let mut cells: HashMap<(i64, i64), Vec<usize>> = HashMap::new();
        ends.flat_map(Self::cells).for_each(|c| {
            cells.entry(c).or_default();
        });
        for (i, s) in segments.iter().enumerate().filter(|(_, s)| is_seen(s)) {
            let (low, high) = ([0, 1].map(|k| s.a[k].min(s.b[k]) - ON_MM), [0, 1].map(|k| s.a[k].max(s.b[k]) + ON_MM));
            for x in cell(low[0])..=cell(high[0]) {
                // The part of the line that is in this column.
                let column = [x as f64 * CELL_MM - ON_MM, (x + 1) as f64 * CELL_MM + ON_MM];
                let there = |at: f64| if (s.b[0] - s.a[0]).abs() < 1.0 { None } else { Some(s.a[1] + (at - s.a[0]) / (s.b[0] - s.a[0]) * (s.b[1] - s.a[1])) };
                let (from, to) = match (there(column[0]), there(column[1])) {
                    (Some(a), Some(b)) => (a.min(b).max(low[1]), a.max(b).min(high[1])),
                    _ => (low[1], high[1]),
                };
                for y in cell(from - ON_MM)..=cell(to + ON_MM) {
                    if let Some(list) = cells.get_mut(&(x, y)) {
                        list.push(i);
                    }
                }
            }
        }
        Net(cells)
    }

    /// The segments around a point, each once.
    fn near(&self, p: P) -> Vec<usize> {
        let mut out: Vec<usize> = Self::cells(p).filter_map(|c| self.0.get(&c)).flatten().copied().collect();
        out.sort_unstable();
        out.dedup();
        out
    }

    /// The lines aslant to `u` that pass through a point.
    fn through(&self, segments: &[Segment], p: P, u: P) -> Vec<Side> {
        let mut out: Vec<(f64, Side)> = Vec::new();
        for &i in self.0.get(&(cell(p[0]), cell(p[1]))).into_iter().flatten() {
            let (s, d) = (&segments[i], sub(segments[i].b, segments[i].a));
            let long = length(d);
            if long < 2.0 * ON_MM {
                continue;
            }
            let (way, from) = (d.map(|v| v / long), sub(p, s.a));
            let (along, aside) = (dot(way, from), cross(way, from).abs());
            if aside > ON_MM || along < -ON_MM || along > long + ON_MM || cross(way, u).abs() < ASLANT {
                continue;
            }
            match out.iter_mut().find(|(_, o)| cross(o.u, way).abs() < 0.02) {
                Some(known) if known.0 > aside => *known = (aside, Side { u: way, of: Some(i) }),
                Some(_) => {}
                None => out.push((aside, Side { u: way, of: Some(i) })),
            }
        }
        out.into_iter().map(|o| o.1).collect()
    }

    /// Whether another line goes on from this point straight ahead.
    fn goes_on(&self, segments: &[Segment], p: P, ahead: P) -> bool {
        self.0.get(&(cell(p[0]), cell(p[1]))).into_iter().flatten().any(|&i| {
            let s = &segments[i];
            [(s.a, s.b), (s.b, s.a)].into_iter().any(|(from, to)| {
                let d = sub(to, from);
                length(sub(from, p)) <= ON_MM && dot(d, ahead) > ON_MM && cross(ahead, d).abs() <= ON_MM + 0.02 * length(d)
            })
        })
    }
}

/// A line on which a stroke ends: its way and its number. A border between two hatches may have no line.
struct Side {
    u: P,
    of: Option<usize>,
}

struct Stroke {
    /// It may be drawn in several pieces.
    of: Vec<usize>,
    /// The end from which it goes and the one where it comes.
    ends: [P; 2],
    sides: [Vec<Side>; 2],
    off: f64,
}

/// Strokes of one layer that run in one direction, in order of their offsets.
struct Way {
    u: P,
    strokes: Vec<Stroke>,
    steps: Vec<f64>,
}

fn alike(a: f64, b: f64) -> bool {
    (a - b).abs() <= 2.0 + 0.02 * a.max(b)
}

/// The directions in which many of these segments run, with the segments of each.
fn directions(segments: &[Segment], all: &[usize]) -> Vec<(P, Vec<usize>)> {
    const BINS: usize = 360;
    const APART: f64 = 0.026;
    const TURNED: f64 = 0.14;
    let drawn: Vec<(usize, f64, f64)> = all
        .iter()
        .map(|&i| {
            let d = sub(segments[i].b, segments[i].a);
            (i, d[1].atan2(d[0]).rem_euclid(PI), length(d))
        })
        .collect();
    let mut bins = [0_usize; BINS + 1];
    drawn.iter().for_each(|d| bins[((d.1 / PI * BINS as f64) as usize).min(BINS - 1)] += 1);
    // A direction may fall on the border of two bins.
    let mut many: Vec<(usize, usize)> = (0..BINS).map(|k| (bins[k] + bins[k + 1], k)).filter(|m| m.0 >= REGULAR).collect();
    many.sort_by_key(|&(count, k)| (Reverse(count), k));
    let mut found: Vec<f64> = Vec::new();
    for (_, k) in many {
        let [from, to] = [k as f64, (k + 2) as f64].map(|v| v * PI / BINS as f64);
        let mut here: Vec<(f64, f64)> = drawn.iter().filter(|d| d.1 >= from && d.1 < to).map(|d| (d.1, d.2)).collect();
        here.sort_by(|a, b| a.0.total_cmp(&b.0));
        // The middle one by length: long strokes know their direction better.
        let half = here.iter().map(|h| h.1).sum::<f64>() / 2.0;
        let mut passed = 0.0;
        let middle = here.iter().find(|h| {
            passed += h.1;
            passed >= half
        });
        if let Some(&(angle, _)) = middle
            && found.iter().all(|f| (f - angle).abs() > APART)
        {
            found.push(angle);
        }
    }
    let mut out: Vec<(P, Vec<usize>)> = found.iter().map(|a| ([a.cos(), a.sin()], Vec::new())).collect();
    for (i, angle, long) in drawn {
        let near = found.iter().map(|f| (f - angle).abs()).enumerate().min_by(|a, b| a.1.total_cmp(&b.1));
        // A stroke rounded at its ends turns by no more than they moved.
        if let Some((k, _)) = near.filter(|n| n.1 <= TURNED && long * n.1.sin() <= ON_MM + 0.003 * long) {
            out[k].1.push(i);
        }
    }
    out.retain(|(_, members)| members.len() >= REGULAR);
    out
}

impl Way {
    fn new(segments: &[Segment], net: &Net, u: P, members: &[usize]) -> Self {
        let n = [-u[1], u[0]];
        let one = |&i: &usize| {
            let s = &segments[i];
            let ends = if dot(u, s.a) <= dot(u, s.b) { [s.a, s.b] } else { [s.b, s.a] };
            Stroke { of: vec![i], ends, sides: ends.map(|p| net.through(segments, p, u)), off: (dot(n, s.a) + dot(n, s.b)) / 2.0 }
        };
        let mut strokes = whole(members.iter().map(one).collect());
        // Where two walls on different layers meet, one hatch goes on through both of them, and the border is not drawn. It
        // lies as most of the sides do or square to them.
        if let Some(u) = usual(&strokes) {
            for s in &mut strokes {
                for k in 0..2 {
                    let ahead = if k == 0 { way_back(s) } else { way_back(s).map(|v| -v) };
                    if s.sides[k].is_empty() && net.goes_on(segments, s.ends[k], ahead) {
                        s.sides[k] = [u, [-u[1], u[0]]].map(|u| Side { u, of: None }).into();
                    }
                }
            }
        }
        strokes.retain(|s| s.sides.iter().all(|side| !side.is_empty()));
        strokes.sort_by(|a, b| a.off.total_cmp(&b.off));
        let mut way = Way { u, strokes, steps: Vec::new() };
        way.steps = way.learn();
        way
    }

    /// Whether the next stroke ends on the same side, and how exactly.
    fn follows(&self, i: usize, j: usize, k: usize) -> Option<f64> {
        let (one, two) = (&self.strokes[i], &self.strokes[j]);
        let chord = sub(two.ends[k], one.ends[k]);
        let loose = 1.5 * ON_MM + 0.02 * length(chord);
        let aside = |s: &Stroke| s.sides[k].iter().map(|side| cross(side.u, chord).abs()).fold(f64::MAX, f64::min);
        let worst = aside(one).max(aside(two));
        (worst <= loose).then_some(worst)
    }

    /// The strokes whose offsets are in this range.
    fn window(&self, from: f64, to: f64) -> std::ops::Range<usize> {
        self.strokes.partition_point(|s| s.off < from)..self.strokes.partition_point(|s| s.off <= to)
    }

    /// The steps between strokes that end on the same side: each that comes twice in a row and not once.
    fn learn(&self) -> Vec<f64> {
        let next = |i: usize, k: usize| {
            let off = self.strokes[i].off;
            self.window(off + STEP_MM.0, off + STEP_MM.1).find(|&j| self.follows(i, j, k).is_some()).map(|j| (j, self.strokes[j].off - off))
        };
        let mut found: Vec<f64> = Vec::new();
        for i in (0..self.strokes.len()).step_by(self.strokes.len().div_ceil(SAMPLE).max(1)) {
            for k in 0..2 {
                if let Some((j, first)) = next(i, k)
                    && let Some((_, second)) = next(j, k)
                    && alike(first, second)
                {
                    found.push((first + second) / 2.0);
                }
            }
        }
        found.sort_by(f64::total_cmp);
        found.chunk_by(|a, b| alike(*a, *b)).filter(|c| c.len() >= REGULAR).map(|c| c[c.len() / 2]).collect()
    }
}

/// From the second end of a stroke to the first one, the length is one.
fn way_back(s: &Stroke) -> P {
    let d = sub(s.ends[0], s.ends[1]);
    d.map(|v| v / length(d).max(1e-9))
}

/// The direction in which most of the sides lie, and as many square to it.
fn usual(strokes: &[Stroke]) -> Option<P> {
    let mut turns: Vec<f64> = strokes.iter().flat_map(|s| s.sides.iter().flatten()).map(|side| side.u[1].atan2(side.u[0]).rem_euclid(PI / 2.0)).collect();
    turns.sort_by(f64::total_cmp);
    let most = turns.chunk_by(|a, b| b - a <= 0.002).max_by_key(|same| same.len())?;
    let angle = most[most.len() / 2];
    Some([angle.cos(), angle.sin()])
}

/// Strokes drawn in several pieces, put together: no line passes where the pieces meet.
fn whole(mut strokes: Vec<Stroke>) -> Vec<Stroke> {
    let place = |p: P| p.map(|v| (v / (2.0 * ON_MM)).floor() as i64);
    let mut open: HashMap<[i64; 2], Vec<usize>> = HashMap::new();
    for (i, s) in strokes.iter().enumerate().filter(|(_, s)| s.sides[0].is_empty()) {
        open.entry(place(s.ends[0])).or_default().push(i);
    }
    let mut taken = vec![false; strokes.len()];
    for i in (0..strokes.len()).filter(|_| !open.is_empty()) {
        while !taken[i] && strokes[i].sides[1].is_empty() {
            let (at, [x, y]) = (strokes[i].ends[1], place(strokes[i].ends[1]));
            let around = (-1..=1).flat_map(|a| (-1..=1).map(move |b| [x + a, y + b])).filter_map(|c| open.get(&c)).flatten().copied();
            let Some(j) = around.filter(|&j| j != i && !taken[j]).find(|&j| length(sub(strokes[j].ends[0], at)) <= ON_MM && (strokes[j].off - strokes[i].off).abs() <= ON_MM / 2.0) else { break };
            taken[j] = true;
            let (of, end, side) = (std::mem::take(&mut strokes[j].of), strokes[j].ends[1], std::mem::take(&mut strokes[j].sides[1]));
            strokes[i].of.extend(of);
            (strokes[i].ends[1], strokes[i].sides[1]) = (end, side);
        }
    }
    let mut taken = taken.into_iter();
    strokes.retain(|_| taken.next() == Some(false));
    strokes
}

/// The way of the outline from one end of a stroke to the next one, round the corners between them. A node is an end of a
/// stroke on one side of it: 4 × stroke + 2 × end + 1 above.
#[derive(Clone)]
struct Link {
    to: usize,
    corners: Vec<P>,
    /// The line that cuts the body off there.
    cut: Option<usize>,
}

fn node(stroke: usize, end: usize, above: usize) -> usize {
    4 * stroke + 2 * end + above
}

/// Two ends that may be joined and what of the outline is between them.
struct Maybe {
    long: f64,
    nodes: [usize; 2],
    corners: Vec<P>,
    cut: Option<usize>,
}

/// A body: its strokes, its outlines and the lines that cut it off at its ends.
type Drawn = (Vec<usize>, Vec<Vec<P>>, Vec<usize>);

/// The outline of the hatched bodies as it goes from stroke to stroke.
struct Outline<'a> {
    way: &'a Way,
    links: Vec<Option<Link>>,
    /// The step of the hatch in which each stroke is, when it is known.
    steps: Vec<Option<f64>>,
}

fn meet(p: P, u: P, q: P, v: P) -> Option<P> {
    let sin = cross(u, v);
    let t = cross(sub(q, p), v) / sin;
    (sin.abs() >= ASLANT / 2.0).then(|| [p[0] + u[0] * t, p[1] + u[1] * t])
}

impl<'a> Outline<'a> {
    fn new(way: &'a Way) -> Self {
        let count = way.strokes.len();
        let mut out = Outline { way, links: vec![None; 4 * count], steps: vec![None; count] };
        out.straight();
        out
    }

    /// Goes round the ends of the bodies. The strokes that are known by now cut nothing off.
    fn close(&mut self, segments: &[Segment], net: &Net, is_stroke: &[bool]) {
        self.round(&|_, _| Vec::new());
        // A thin body may end between two strokes: a line crosses both of its sides there.
        let along = self.way.u;
        self.round(&|p, reach| {
            let is_end = |[a, b]: &[P; 2]| {
                let (d, near) = (sub(*b, *a), |k: usize| a[k].min(b[k]) <= p[k] + reach && a[k].max(b[k]) >= p[k] - reach);
                length(d) >= 2.0 * ON_MM && cross(d, along).abs() >= ASLANT * length(d) && near(0) && near(1)
            };
            net.near(p).into_iter().filter(|&i| !is_stroke[i]).map(|i| (i, [segments[i].a, segments[i].b])).filter(|(_, line)| is_end(line)).collect()
        });
    }

    fn join(&mut self, nodes: [usize; 2], corners: Vec<P>, cut: Option<usize>) {
        let back = corners.iter().rev().copied().collect();
        self.links[nodes[0]] = Some(Link { to: nodes[1], corners, cut });
        self.links[nodes[1]] = Some(Link { to: nodes[0], corners: back, cut });
    }

    /// Strokes one after another along the same side. The jamb of an opening is a side of every layer of the wall: a stroke
    /// whose step is known goes on with no other.
    fn straight(&mut self) {
        let way = self.way;
        for i in 0..way.strokes.len() {
            for k in 0..2 {
                let is_own = |stroke: usize, step: f64| self.steps[stroke].is_none_or(|known| known == step);
                let next = way.steps.iter().filter(|step| is_own(i, **step)).find_map(|&step| {
                    let (at, loose) = (way.strokes[i].off + step, 2.0 + 0.02 * step);
                    let free = way.window(at - loose, at + loose).filter(|&j| self.links[node(j, k, 0)].is_none() && is_own(j, step));
                    free.filter_map(|j| Some((j, way.follows(i, j, k)?))).min_by(|a, b| a.1.total_cmp(&b.1)).map(|(j, _)| (j, step))
                });
                if let Some((j, step)) = next {
                    self.join([node(i, k, 1), node(j, k, 0)], Vec::new(), None);
                    (self.steps[i], self.steps[j]) = (Some(step), Some(step));
                }
            }
        }
    }

    /// Ends between which the outline turns: the shortest ways first. `ends` gives the lines that may cut a body off.
    fn round(&mut self, ends: &dyn Fn(P, f64) -> Vec<(usize, [P; 2])>) {
        let way = self.way;
        let n = [-way.u[1], way.u[0]];
        let mut all: Vec<Maybe> = Vec::new();
        for (i, one) in way.strokes.iter().enumerate() {
            for (k, above) in [(0, 0), (0, 1), (1, 0), (1, 1)] {
                let own = node(i, k, above);
                if self.links[own].is_some() {
                    continue;
                }
                let p = one.ends[k];
                let up = if above == 1 { 1.0 } else { -1.0 };
                let known = self.steps[i];
                for &step in way.steps.iter().filter(|s| known.is_none_or(|k| k == **s)) {
                    let (reach, loose) = (step / ASLANT + ON_MM, 2.0 + 0.02 * step);
                    let cuts = ends(p, reach);
                    let within = |c: P, q: P| {
                        let rise = dot(n, sub(c, p)) * up;
                        rise >= -ON_MM && rise <= step + ON_MM && length(sub(c, p)) <= reach && length(sub(c, q)) <= reach
                    };
                    let mut look = |j: usize, end: usize, side: usize| {
                        let (other, q) = (node(j, end, side), way.strokes[j].ends[end]);
                        // Strokes of two hatches may lie on one line: each goes on with its own.
                        if self.links[other].is_some() || self.steps[j].is_some_and(|known| known != step) || length(sub(q, p)) > 2.0 * reach {
                            return;
                        }
                        for (a, b) in one.sides[k].iter().flat_map(|a| way.strokes[j].sides[end].iter().map(move |b| (a, b))) {
                            if cuts.is_empty() {
                                if let Some(c) = meet(p, a.u, q, b.u).filter(|&c| within(c, q)) {
                                    all.push(Maybe { long: length(sub(c, p)) + length(sub(c, q)), nodes: [own, other], corners: vec![c], cut: None });
                                }
                                continue;
                            }
                            for (cut, [from, to]) in &cuts {
                                let long = length(sub(*to, *from));
                                let u = sub(*to, *from).map(|v| v / long);
                                let on = |c: &P| (-ON_MM..=long + ON_MM).contains(&dot(u, sub(*c, *from)));
                                if let Some(c) = meet(p, a.u, *from, u).filter(on).filter(|&c| within(c, q))
                                    && let Some(d) = meet(q, b.u, *from, u).filter(on).filter(|&d| within(d, q))
                                {
                                    all.push(Maybe { long: length(sub(c, p)) + length(sub(d, c)) + length(sub(d, q)), nodes: [own, other], corners: vec![c, d], cut: Some(*cut) });
                                }
                            }
                        }
                    };
                    // Its own other end, the end of a stroke on the same line, one of the next line.
                    look(i, 1 - k, above);
                    let t = dot(way.u, p);
                    for j in way.window(one.off - loose, one.off + loose).filter(|&j| j != i) {
                        let ahead = (dot(way.u, way.strokes[j].ends[1 - k]) - t) * if k == 0 { -1.0 } else { 1.0 };
                        if ahead >= -ON_MM {
                            look(j, 1 - k, above);
                        }
                    }
                    let next = one.off + up * step;
                    way.window(next - loose, next + loose).for_each(|j| look(j, k, 1 - above));
                }
            }
        }
        all.sort_by(|a, b| a.long.total_cmp(&b.long).then(a.nodes.cmp(&b.nodes)));
        for Maybe { nodes, corners, cut, .. } in all {
            if nodes.iter().all(|&n| self.links[n].is_none()) {
                self.join(nodes, corners, cut);
            }
        }
    }

    /// On which sides of the strokes the outline comes back to where it began: there the hatch is closed.
    fn closed(&self) -> Vec<bool> {
        let mut seen = vec![false; self.links.len()];
        let mut out = vec![false; self.links.len()];
        for first in 0..self.links.len() {
            if seen[first] {
                continue;
            }
            let (mut path, mut at) = (Vec::new(), first);
            let is_closed = loop {
                path.push(at);
                let Some(link) = &self.links[at] else { break false };
                path.push(link.to);
                at = link.to ^ 2;
                if at == first {
                    break true;
                }
            };
            for n in path {
                seen[n] = true;
                out[n] |= is_closed;
            }
        }
        out
    }

    /// The bodies: the strokes of each, its outlines and the lines that cut it off.
    fn bodies(&self) -> Vec<Drawn> {
        let closed = self.closed();
        let count = self.way.strokes.len();
        let mut root: Vec<usize> = (0..count).collect();
        fn top(root: &mut [usize], mut i: usize) -> usize {
            while root[i] != i {
                root[i] = root[root[i]];
                i = root[i];
            }
            i
        }
        for (from, link) in self.links.iter().enumerate().filter(|(n, _)| closed[*n]).filter_map(|(n, l)| Some((n, l.as_ref()?))) {
            let (a, b) = (top(&mut root, from / 4), top(&mut root, link.to / 4));
            root[a.max(b)] = a.min(b);
        }
        let mut out: BTreeMap<usize, Drawn> = BTreeMap::new();
        let mut done = vec![false; 2 * count];
        for first in 0..2 * count {
            let sides = |end: usize| [closed[2 * end], closed[2 * end + 1]];
            if done[first] || sides(first) == [false; 2] {
                continue;
            }
            // From an end one goes on below the stroke, above it, or along it when only one side of it is hatched.
            let (mut ring, mut at, mut came) = (Vec::new(), first, 3);
            loop {
                done[at] = true;
                ring.push(self.way.strokes[at / 2].ends[at % 2]);
                let [below, above] = sides(at);
                let out = [(below, 0), (above, 1), (below != above, 2)].into_iter().find(|(is_open, by)| *is_open && *by != came).map_or(2, |o| o.1);
                match self.links[2 * at + out.min(1)].as_ref().filter(|_| out < 2) {
                    Some(link) => {
                        ring.extend(&link.corners);
                        (at, came) = (link.to / 2, link.to % 2);
                    }
                    None => (at, came) = (at ^ 1, 2),
                }
                if at == first {
                    break;
                }
            }
            out.entry(top(&mut root, first / 2)).or_default().1.push(plain(ring));
        }
        for (n, cut) in self.links.iter().enumerate().filter(|(n, _)| closed[*n]).filter_map(|(n, l)| Some((n, l.as_ref()?.cut?))) {
            out.entry(top(&mut root, n / 4)).or_default().2.push(cut);
        }
        for i in (0..count).filter(|i| closed[4 * i] || closed[4 * i + 1]) {
            out.entry(top(&mut root, i)).or_default().0.push(i);
        }
        out.into_values().filter(|(_, rings, _)| rings.iter().any(|r| r.len() > 2)).collect()
    }
}

/// An outline without the points that lie on its straight sides.
fn plain(ring: Vec<P>) -> Vec<P> {
    let first = (0..ring.len()).min_by(|&a, &b| (ring[a][0] + 0.01 * ring[a][1]).total_cmp(&(ring[b][0] + 0.01 * ring[b][1]))).unwrap_or(0);
    let points: Vec<P> = ring[first..].iter().chain(&ring[..=first.min(ring.len().saturating_sub(1))]).copied().collect();
    let mut out: Vec<P> = Vec::new();
    let mut from = 0;
    while from + 1 < points.len() {
        out.push(points[from]);
        let straight = |to: &usize| {
            let chord = sub(points[*to], points[from]);
            let long = length(chord);
            points[from + 1..*to].iter().all(|p| {
                let v = sub(*p, points[from]);
                if long < 0.5 { length(v) < 0.5 } else { cross(chord, v).abs() / long <= ON_MM / 2.0 && (-0.5..=long + 0.5).contains(&(dot(chord, v) / long)) }
            })
        };
        from = (from + 2..points.len()).take_while(straight).last().unwrap_or(from + 1);
    }
    out.dedup_by(|a, b| length(sub(*a, *b)) < 0.5);
    out
}

/// A hatched body with what else is known of it.
struct Body {
    area: Area,
    around: Extents,
    angle: f64,
    step: f64,
    /// The middles of its strokes.
    middles: Vec<P>,
    mm2: f64,
    crossed: bool,
}

/// The areas and which of the segments are strokes.
pub struct Found {
    pub areas: Vec<Area>,
    pub is_stroke: Vec<bool>,
}

pub fn find(segments: &[Segment], is_hidden: &dyn Fn(&str) -> bool) -> Found {
    let is_seen = |s: &Segment| !s.hatch && !is_hidden(&s.layer);
    let is_aslant = |s: &Segment| {
        let d = sub(s.b, s.a);
        let long = length(d);
        long > 2.0 && d.iter().all(|v| v.abs() > 0.02 * long)
    };
    let mut layers: BTreeMap<&str, Vec<usize>> = BTreeMap::new();
    for (i, s) in segments.iter().enumerate().filter(|(_, s)| is_aslant(s) && is_seen(s)) {
        layers.entry(&s.layer).or_default().push(i);
    }
    let ways: Vec<(&str, P, Vec<usize>)> = layers.iter().flat_map(|(layer, all)| directions(segments, all).into_iter().map(move |(u, members)| (*layer, u, members))).collect();
    let mut found = Found { areas: Vec::new(), is_stroke: vec![false; segments.len()] };
    if ways.is_empty() {
        return found;
    }
    let net = Net::new(segments, ways.iter().flat_map(|w| &w.2).flat_map(|&i| [segments[i].a, segments[i].b]), &is_seen);
    let ways: Vec<(&str, Way)> = ways.into_iter().map(|(layer, u, members)| (layer, Way::new(segments, &net, u, &members))).filter(|(_, way)| !way.steps.is_empty()).collect();
    let mut outlines: Vec<(&str, Outline)> = ways.iter().map(|(layer, way)| (*layer, Outline::new(way))).collect();
    for (_, outline) in &outlines {
        let known = outline.way.strokes.iter().zip(&outline.steps).filter(|(_, step)| step.is_some());
        known.flat_map(|(s, _)| &s.of).for_each(|&i| found.is_stroke[i] = true);
    }
    let mut bodies: BTreeMap<&str, Vec<Body>> = BTreeMap::new();
    let known = found.is_stroke.clone();
    for (layer, outline) in &mut outlines {
        outline.close(segments, &net, &known);
        let way = outline.way;
        for (strokes, rings, cuts) in outline.bodies() {
            let own = |i: &usize| &way.strokes[*i];
            let step = strokes.iter().find_map(|&i| outline.steps[i]).unwrap_or(way.steps[0]);
            let mut bounds: BTreeMap<String, usize> = BTreeMap::new();
            for of in strokes.iter().map(own).flat_map(|s| s.sides.iter().flatten()).filter_map(|side| side.of).chain(cuts) {
                *bounds.entry(segments[of].layer.to_lowercase()).or_default() += 1;
            }
            strokes.iter().map(own).flat_map(|s| &s.of).for_each(|&i| found.is_stroke[i] = true);
            let area = Area { how: Hatched { layer: (*layer).to_owned(), pattern: String::new() }, loops: rings, bounds };
            let Some(around) = Extents::of(area.loops.iter().flatten().copied()) else { continue };
            let middles = strokes.iter().map(own).map(|s| [0, 1].map(|k| (s.ends[0][k] + s.ends[1][k]) / 2.0)).collect();
            bodies.entry(*layer).or_default().push(Body { mm2: area.mm2(), area, around, angle: way.u[1].atan2(way.u[0]).to_degrees(), step, middles, crossed: false });
        }
    }
    for mut all in bodies.into_values() {
        all.sort_by(|a, b| b.mm2.total_cmp(&a.mm2));
        let mut out: Vec<Body> = Vec::new();
        for body in all {
            let within = |o: &Body| {
                let beside = (0..2).any(|k| o.around.min_mm[k] > body.around.max_mm[k] || o.around.max_mm[k] < body.around.min_mm[k]);
                let inside = || body.middles.iter().filter(|p| o.area.has(**p)).count() as f64;
                !beside && (o.angle - body.angle).abs() > 5.0 && inside() >= SAME_BODY * body.middles.len() as f64
            };
            match out.iter_mut().find(|o| within(o)) {
                Some(same) => (same.crossed, same.angle) = (true, same.angle.min(body.angle)),
                None => out.push(body),
            }
        }
        found.areas.extend(out.into_iter().map(|b| {
            let pattern = format!("{} {:.0}° every {:.0} mm", if b.crossed { "grid" } else { "lines" }, b.angle, b.step);
            Area { how: Hatched { pattern, ..b.area.how }, ..b.area }
        }));
    }
    found
}

#[cfg(test)]
mod tests {
    use super::*;

    fn line(a: P, b: P) -> Segment {
        Segment { a, b, layer: "Walls".to_owned(), block: None, hatch: false }
    }

    fn sides(ring: &[P]) -> Vec<Segment> {
        (0..ring.len()).map(|i| line(ring[i], ring[(i + 1) % ring.len()])).collect()
    }

    /// The strokes of a hatch within outlines, a little rounded as printers do.
    fn hatch(rings: &[&[P]], degrees: f64, step: f64, from: f64) -> Vec<Segment> {
        let (sin, cos) = degrees.to_radians().sin_cos();
        let (u, n) = ([cos, sin], [-sin, cos]);
        let offs: Vec<f64> = rings.iter().flat_map(|r| r.iter()).map(|p| dot(n, *p)).collect();
        let (low, high) = (offs.iter().copied().fold(f64::MAX, f64::min), offs.iter().copied().fold(f64::MIN, f64::max));
        let mut out = Vec::new();
        let mut off = low + from;
        while off < high {
            let mut at: Vec<f64> = Vec::new();
            for (a, b) in rings.iter().flat_map(|r| (0..r.len()).map(|i| (r[i], r[(i + 1) % r.len()]))) {
                let (p, q) = (dot(n, a) - off, dot(n, b) - off);
                if (p > 0.0) != (q > 0.0) {
                    at.push(dot(u, a) + (dot(u, b) - dot(u, a)) * p / (p - q));
                }
            }
            at.sort_by(f64::total_cmp);
            let point = |t: f64| [u[0] * t + n[0] * off, u[1] * t + n[1] * off].map(|v| (v / 1.5).round() * 1.5);
            out.extend(at.as_chunks::<2>().0.iter().map(|p| line(point(p[0]), point(p[1]))));
            off += step;
        }
        out
    }

    fn found(segments: &[Segment]) -> Vec<(String, Vec<Vec<P>>)> {
        find(segments, &|_| false).areas.into_iter().map(|a| (a.how.pattern, a.loops)).collect()
    }

    /// Whether the outline has these corners and no others, from whichever it begins and wherever it goes.
    fn is_ring(ring: &[P], corners: &[P]) -> bool {
        let near = |a: &P, b: &P| length(sub(*a, *b)) <= ON_MM;
        ring.len() == corners.len() && ring.iter().all(|p| corners.iter().any(|c| near(p, c))) && corners.iter().all(|c| ring.iter().any(|p| near(p, c)))
    }

    #[test]
    fn strokes_between_lines_are_a_hatched_body() {
        // An outer wall of 380 with a wall of 250 that comes to it: one body.
        let wall = [[0.0, 0.0], [2000.0, 0.0], [2000.0, -3000.0], [2250.0, -3000.0], [2250.0, 0.0], [6000.0, 0.0], [6000.0, 380.0], [0.0, 380.0]];
        for from in [10.0, 47.0, 90.0, 120.0] {
            let all: Vec<Segment> = sides(&wall).into_iter().chain(hatch(&[&wall], 45.0, 130.0, from)).collect();
            let got = found(&all);
            let [(pattern, rings)] = got.as_slice() else { panic!("{from}: {got:?}") };
            assert!(pattern == "lines 45° every 130 mm" && rings.len() == 1 && is_ring(&rings[0], &wall), "{from}: {got:?}");
            let strokes = find(&all, &|_| false).is_stroke;
            assert!(strokes[..wall.len()].iter().all(|s| !s) && strokes[wall.len()..].iter().all(|s| *s), "{from}");
        }
    }

    #[test]
    fn short_bodies_are_known_by_the_step_of_long_ones() {
        let boxed = |x: f64, y: f64, w: f64, h: f64| [[x, y], [x + w, y], [x + w, y + h], [x, y + h]];
        // A partition of 100 with piers of 200 and 300 between its doors.
        let (long, piers) = (boxed(0.0, 0.0, 100.0, 4000.0), [boxed(0.0, 4900.0, 100.0, 200.0), boxed(0.0, 6000.0, 100.0, 300.0)]);
        let mut all: Vec<Segment> = sides(&long);
        all.extend(hatch(&[&long], 45.0, 130.0, 20.0));
        for pier in &piers {
            all.extend(sides(pier));
            all.extend(hatch(&[pier], 45.0, 130.0, 60.0));
        }
        let got = found(&all);
        assert_eq!(got.len(), 3, "{got:?}");
        for ring in [long, piers[0], piers[1]] {
            assert!(got.iter().any(|(_, rings)| rings.len() == 1 && is_ring(&rings[0], &ring)), "{ring:?} {got:?}");
        }
    }

    #[test]
    fn a_hatch_goes_on_over_a_border_that_is_not_drawn() {
        // An inner wall of 250 on a layer of its own goes through the outer one of 380 up to its upper face.
        let outer = [[[0.0, 0.0], [2000.0, 0.0], [2000.0, 380.0], [0.0, 380.0]], [[2250.0, 0.0], [6000.0, 0.0], [6000.0, 380.0], [2250.0, 380.0]]];
        let inner = [[2000.0, -3000.0], [2250.0, -3000.0], [2250.0, 380.0], [2000.0, 380.0]];
        let on = |layer: &str, all: Vec<Segment>| all.into_iter().map(|s| Segment { layer: layer.to_owned(), ..s }).collect::<Vec<_>>();
        let faces = [[[0.0, 380.0], [6000.0, 380.0]], [[0.0, 0.0], [2000.0, 0.0]], [[2250.0, 0.0], [6000.0, 0.0]], [[0.0, 0.0], [0.0, 380.0]], [[6000.0, 0.0], [6000.0, 380.0]]];
        for from in [10.0, 47.0, 90.0, 120.0] {
            // The strokes of both have one beginning.
            let low = |ring: &[P; 4]| ring.iter().map(|p| (p[1] - p[0]) * 0.5_f64.sqrt()).fold(f64::MAX, f64::min);
            let start = |ring: &[P; 4]| (from - 5000.0 - low(ring)).rem_euclid(130.0);
            let mut all: Vec<Segment> = faces.iter().map(|f| line(f[0], f[1])).collect();
            outer.iter().for_each(|ring| all.extend(hatch(&[ring], 45.0, 130.0, start(ring))));
            all.extend(on("Inside", vec![line([2000.0, 0.0], [2000.0, -3000.0]), line([2000.0, -3000.0], [2250.0, -3000.0]), line([2250.0, -3000.0], [2250.0, 0.0])]));
            all.extend(on("Inside", hatch(&[&inner], 45.0, 130.0, start(&inner))));
            let got = found(&all);
            assert_eq!(got.len(), 3, "{from}: {got:?}");
            for ring in [outer[0], outer[1], inner] {
                assert!(got.iter().any(|(_, rings)| rings.len() == 1 && is_ring(&rings[0], &ring)), "{from}: {ring:?} {got:?}");
            }
        }
    }

    #[test]
    fn crossing_strokes_are_one_hatch_and_a_ring_keeps_its_hole() {
        let (outer, inner) = ([[0.0, 0.0], [5000.0, 0.0], [5000.0, 4000.0], [0.0, 4000.0]], [[100.0, 100.0], [4900.0, 100.0], [4900.0, 3900.0], [100.0, 3900.0]]);
        let mut all: Vec<Segment> = sides(&outer).into_iter().chain(sides(&inner)).collect();
        all.extend(hatch(&[&outer, &inner], 45.0, 150.0, 30.0));
        all.extend(hatch(&[&outer, &inner], 135.0, 150.0, 80.0));
        let areas = find(&all, &|_| false).areas;
        let [area] = areas.as_slice() else { panic!("{:?}", found(&all)) };
        assert_eq!(area.how.pattern, "grid 45° every 150 mm");
        assert_eq!(area.bounds, BTreeMap::from([("walls".to_owned(), area.bounds["walls"])]));
        assert!(area.loops.iter().any(|r| is_ring(r, &outer)) && area.loops.iter().any(|r| is_ring(r, &inner)), "{:?}", area.loops);
        assert!(area.has([50.0, 2000.0]) && area.has([4950.0, 50.0]) && !area.has([2500.0, 2000.0]));
    }

    #[test]
    fn steps_and_single_slanted_lines_are_no_hatch() {
        // Two flights with steps across, a line of a break and leaders.
        let mut all = sides(&[[0.0, 0.0], [1200.0, 0.0], [1200.0, 3000.0], [0.0, 3000.0]]);
        all.extend((1..10).map(|i| line([0.0, 300.0 * f64::from(i)], [1200.0, 300.0 * f64::from(i)])));
        all.extend((0..8).map(|i| line([1200.0, 200.0 * f64::from(i * i)], [1700.0, 200.0 * f64::from(i * i) + 500.0])));
        let got = find(&all, &|_| false);
        assert!(got.areas.is_empty() && got.is_stroke.iter().all(|s| !s));
    }
}
