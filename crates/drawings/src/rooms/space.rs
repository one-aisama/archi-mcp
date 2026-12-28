//! Places closed by walls. The plan is cut into strips at every corner and crossing of the walls; inside a strip the sides
//! of the walls do not cross, so what is free between them is a row of trapezoids. Those that touch make one place.

use std::collections::BTreeMap;

use crate::walls::subtract;

/// The body of a wall with its openings filled: `half` on each side of the line from `a` to `b`.
#[derive(Clone, Copy, Debug)]
pub struct Bar {
    pub a: [f64; 2],
    pub b: [f64; 2],
    pub half: f64,
}

/// A piece of a place between two heights of the plan.
#[derive(Clone, Copy, Debug)]
pub struct Slice {
    pub y: [f64; 2],
    /// Its left and right ends at the lower and at the upper edge.
    pub left: [f64; 2],
    pub right: [f64; 2],
}

impl Slice {
    fn at(ends: [f64; 2], y: [f64; 2], v: f64) -> f64 {
        ends[0] + (ends[1] - ends[0]) * (v - y[0]) / (y[1] - y[0])
    }

    pub fn has(&self, p: [f64; 2]) -> bool {
        self.y[0] <= p[1] && p[1] <= self.y[1] && Self::at(self.left, self.y, p[1]) <= p[0] && p[0] <= Self::at(self.right, self.y, p[1])
    }

    fn area(&self) -> f64 {
        (self.right[0] - self.left[0] + self.right[1] - self.left[1]) / 2.0 * (self.y[1] - self.y[0])
    }
}

pub struct Space {
    /// From the bottom.
    pub slices: Vec<Slice>,
}

/// Slices that end and begin at one height.
#[derive(Default)]
struct Level {
    ends: Vec<(f64, f64)>,
    begins: Vec<(f64, f64)>,
}

/// Ends of walls that stop so close to another wall are meant to reach it.
pub const REACH_MM: f64 = 150.0;
/// Narrower gaps between walls are not there.
const TOUCH_MM: f64 = 1.0;
/// Pieces of a border meet with this accuracy.
const JOINT_MM: f64 = 1.5;

/// A side of a wall that is not level.
#[derive(Clone, Copy)]
struct Side {
    p: [f64; 2],
    q: [f64; 2],
}

impl Side {
    fn at(&self, y: f64) -> f64 {
        self.p[0] + (self.q[0] - self.p[0]) * (y - self.p[1]) / (self.q[1] - self.p[1])
    }
}

pub fn way(bar: &Bar) -> Option<[f64; 2]> {
    let d = [bar.b[0] - bar.a[0], bar.b[1] - bar.a[1]];
    let long = d[0].hypot(d[1]);
    (long > 0.0 && bar.half > 0.0).then(|| d.map(|v| v / long))
}

fn corners(bar: &Bar, u: [f64; 2]) -> [[f64; 2]; 4] {
    let n = [-u[1] * bar.half, u[0] * bar.half];
    [[bar.a[0] - n[0], bar.a[1] - n[1]], [bar.b[0] - n[0], bar.b[1] - n[1]], [bar.b[0] + n[0], bar.b[1] + n[1]], [bar.a[0] + n[0], bar.a[1] + n[1]]]
}

/// How far along the ray the body of the wall begins, no further than `most`; zero when the ray starts in it.
pub fn hit(from: [f64; 2], u: [f64; 2], bar: &Bar, w: [f64; 2], most: f64) -> Option<f64> {
    let long = (bar.b[0] - bar.a[0]) * w[0] + (bar.b[1] - bar.a[1]) * w[1];
    let d = [from[0] - bar.a[0], from[1] - bar.a[1]];
    let (at, off) = (d[0] * w[0] + d[1] * w[1], d[1] * w[0] - d[0] * w[1]);
    let (along, across) = (u[0] * w[0] + u[1] * w[1], u[1] * w[0] - u[0] * w[1]);
    let mut stretch = (0.0_f64, most);
    for (at, speed, low, high) in [(at, along, 0.0, long), (off, across, -bar.half, bar.half)] {
        if speed.abs() < 1e-9 {
            if at < low - TOUCH_MM || at > high + TOUCH_MM {
                return None;
            }
            continue;
        }
        let (a, b) = ((low - at) / speed, (high - at) / speed);
        stretch = (stretch.0.max(a.min(b)), stretch.1.min(a.max(b)));
    }
    (stretch.0 <= stretch.1).then_some(stretch.0)
}

/// The walls with their ends brought to the walls they nearly reach.
fn reaching(bars: &[Bar]) -> Vec<Bar> {
    let ways: Vec<Option<[f64; 2]>> = bars.iter().map(way).collect();
    let end = |i: usize, u: [f64; 2], tip: [f64; 2]| {
        let side = bars[i].half * 0.9;
        let starts = [-side, 0.0, side].map(|s| [tip[0] - u[1] * s, tip[1] + u[0] * s]);
        let others = bars.iter().zip(&ways).enumerate().filter(|(j, _)| *j != i);
        let hits = others.filter_map(|(_, (bar, w))| Some((bar, (*w)?))).flat_map(|(bar, w)| starts.iter().filter_map(move |&s| hit(s, u, bar, w, REACH_MM)));
        hits.fold(None, |least: Option<f64>, t| Some(least.map_or(t, |l| l.min(t))))
    };
    let mut out = Vec::new();
    for (i, bar) in bars.iter().enumerate() {
        let Some(u) = ways[i] else { continue };
        let more = |tip: [f64; 2], u: [f64; 2]| end(i, u, tip).filter(|t| *t > 0.0).map_or(tip, |t| [tip[0] + u[0] * (t + 10.0), tip[1] + u[1] * (t + 10.0)]);
        out.push(Bar { a: more(bar.a, u.map(|v| -v)), b: more(bar.b, u), half: bar.half });
    }
    out
}

fn crossing(a: &[[f64; 2]; 2], b: &[[f64; 2]; 2]) -> Option<f64> {
    let (d, e) = ([a[1][0] - a[0][0], a[1][1] - a[0][1]], [b[1][0] - b[0][0], b[1][1] - b[0][1]]);
    let turn = d[0] * e[1] - d[1] * e[0];
    if turn.abs() < 1e-9 {
        return None;
    }
    let to = [b[0][0] - a[0][0], b[0][1] - a[0][1]];
    let (t, s) = ((to[0] * e[1] - to[1] * e[0]) / turn, (to[0] * d[1] - to[1] * d[0]) / turn);
    ((-1e-9..=1.0 + 1e-9).contains(&t) && (-1e-9..=1.0 + 1e-9).contains(&s)).then(|| a[0][1] + d[1] * t)
}

/// Trees of slices that touch; the first one is everything outside.
struct Groups(Vec<usize>);

impl Groups {
    fn root(&mut self, mut i: usize) -> usize {
        while self.0[i] != i {
            self.0[i] = self.0[self.0[i]];
            i = self.0[i];
        }
        i
    }

    fn join(&mut self, a: usize, b: usize) {
        let (a, b) = (self.root(a), self.root(b));
        // The outside keeps the least number.
        self.0[a.max(b)] = a.min(b);
    }
}

/// Closed lines around a figure and around its holes.
type Loops = Vec<Vec<[f64; 2]>>;

/// The places between the bars and the solid figures, given by the closed lines around them.
pub fn find(bars: &[Bar], solids: &[&[Vec<[f64; 2]>]]) -> Vec<Space> {
    let mut bodies: Vec<Loops> = reaching(bars).iter().filter_map(|b| Some(vec![corners(b, way(b)?).to_vec()])).collect();
    bodies.extend(solids.iter().map(|s| s.to_vec()));
    if bodies.len() < 3 {
        return Vec::new();
    }
    let sides = |c: &Loops| -> Vec<[[f64; 2]; 2]> { c.iter().flat_map(|l| (0..l.len()).map(move |i| [l[i], l[(i + 1) % l.len()]])).collect() };
    let low = |c: &Loops, k: usize| c.iter().flatten().map(|p| p[k]).fold(f64::MAX, f64::min);
    let high = |c: &Loops, k: usize| c.iter().flatten().map(|p| p[k]).fold(f64::MIN, f64::max);
    let mut ys: Vec<f64> = bodies.iter().flatten().flatten().map(|p| p[1]).collect();
    for (i, a) in bodies.iter().enumerate() {
        for b in &bodies[i + 1..] {
            if (0..2).any(|k| high(a, k) < low(b, k) || high(b, k) < low(a, k)) {
                continue;
            }
            for s in sides(a) {
                ys.extend(sides(b).iter().filter_map(|t| crossing(&s, t)));
            }
        }
    }
    ys.sort_by(f64::total_cmp);
    ys.dedup_by(|b, a| *b - *a < 0.5);

    let mut order: Vec<(f64, f64, usize)> = bodies.iter().enumerate().map(|(i, c)| (low(c, 1), high(c, 1), i)).collect();
    order.sort_by(|a, b| a.0.total_cmp(&b.0));
    let mut groups = Groups(vec![0]);
    let mut slices: Vec<Slice> = Vec::new();
    // The slices of the strip below, and what of its upper edge is outside.
    let mut before: Vec<usize> = Vec::new();
    let mut open = (f64::MAX, f64::MIN);
    let mut active: Vec<usize> = Vec::new();
    let mut next = 0;
    for strip in ys.windows(2) {
        let (y, middle) = ([strip[0], strip[1]], (strip[0] + strip[1]) / 2.0);
        while next < order.len() && order[next].0 < middle {
            active.push(order[next].2);
            next += 1;
        }
        active.retain(|&i| high(&bodies[i], 1) > middle);
        let mut spans: Vec<(Side, Side)> = Vec::new();
        for &i in &active {
            let mut cut: Vec<Side> = sides(&bodies[i]).iter().filter(|s| (s[0][1] < middle) != (s[1][1] < middle)).map(|s| Side { p: s[0], q: s[1] }).collect();
            cut.sort_by(|a, b| a.at(middle).total_cmp(&b.at(middle)));
            spans.extend(cut.as_chunks::<2>().0.iter().map(|c| (c[0], c[1])));
        }
        spans.sort_by(|a, b| a.0.at(middle).total_cmp(&b.0.at(middle)));
        let first = slices.len();
        let mut reached: Option<Side> = None;
        for &(left, right) in &spans {
            if let Some(end) = reached.filter(|end| left.at(middle) > end.at(middle) + TOUCH_MM) {
                slices.push(Slice { y, left: y.map(|v| end.at(v)), right: y.map(|v| left.at(v)) });
                groups.0.push(groups.0.len());
            }
            if reached.is_none_or(|end| right.at(middle) > end.at(middle)) {
                reached = Some(right);
            }
        }
        // What lies outside the first and the last wall of the strip, at its lower and upper edges.
        let edges = |v: f64| match (spans.first(), reached) {
            (Some(first), Some(last)) => (first.0.at(v), last.at(v)),
            _ => (f64::MAX, f64::MIN),
        };
        let below = edges(y[0]);
        let here: Vec<usize> = (first..slices.len()).collect();
        for &i in &here {
            let (left, right) = (slices[i].left[0], slices[i].right[0]);
            for &j in &before {
                if slices[j].right[1].min(right) - slices[j].left[1].max(left) > TOUCH_MM {
                    groups.join(i + 1, j + 1);
                }
            }
            if open.0 - left > TOUCH_MM || right - open.1 > TOUCH_MM {
                groups.join(i + 1, 0);
            }
        }
        for &j in &before {
            if below.0 - slices[j].left[1] > TOUCH_MM || slices[j].right[1] - below.1 > TOUCH_MM {
                groups.join(j + 1, 0);
            }
        }
        open = edges(y[1]);
        before = here;
    }
    for &j in &before {
        groups.join(j + 1, 0);
    }
    let mut out: BTreeMap<usize, Vec<Slice>> = BTreeMap::new();
    for (i, slice) in slices.iter().enumerate() {
        let root = groups.root(i + 1);
        if root != 0 {
            out.entry(root).or_default().push(*slice);
        }
    }
    out.into_values().map(|slices| Space { slices }).collect()
}

impl Space {
    pub fn area_m2(&self) -> f64 {
        self.slices.iter().map(Slice::area).sum::<f64>() / 1e6
    }

    pub fn has(&self, p: [f64; 2]) -> bool {
        self.slices.iter().any(|s| s.has(p))
    }

    pub fn extents(&self) -> crate::Extents {
        let least = |f: &dyn Fn(&Slice) -> f64| self.slices.iter().map(f).fold(f64::MAX, f64::min);
        let most = |f: &dyn Fn(&Slice) -> f64| self.slices.iter().map(f).fold(f64::MIN, f64::max);
        crate::Extents { min_mm: [least(&|s| s.left[0].min(s.left[1])), least(&|s| s.y[0])], max_mm: [most(&|s| s.right[0].max(s.right[1])), most(&|s| s.y[1])] }
    }

    /// Corners of the outer border, anticlockwise from the lowest one on the left.
    pub fn outline(&self) -> Vec<[f64; 2]> {
        let mut edges: Vec<([f64; 2], [f64; 2])> = Vec::new();
        let mut levels: BTreeMap<i64, Level> = BTreeMap::new();
        let key = |y: f64| (y * 1000.0).round() as i64;
        for s in &self.slices {
            edges.push(([s.right[0], s.y[0]], [s.right[1], s.y[1]]));
            edges.push(([s.left[1], s.y[1]], [s.left[0], s.y[0]]));
            levels.entry(key(s.y[1])).or_default().ends.push((s.left[1], s.right[1]));
            levels.entry(key(s.y[0])).or_default().begins.push((s.left[0], s.right[0]));
        }
        // The border runs only where one side is free: to the left over what ends, to the right under what begins.
        for (key, Level { ends, begins }) in &levels {
            let y = *key as f64 / 1000.0;
            edges.extend(ends.iter().flat_map(|&e| subtract(e, begins)).map(|(a, b)| ([b, y], [a, y])));
            edges.extend(begins.iter().flat_map(|&b| subtract(b, ends)).map(|(a, b)| ([a, y], [b, y])));
        }
        let far = |a: [f64; 2], b: [f64; 2]| (a[0] - b[0]).hypot(a[1] - b[1]);
        edges.retain(|(a, b)| far(*a, *b) > 0.01);
        let Some(first) = (0..edges.len()).min_by(|&i, &j| edges[i].0[1].total_cmp(&edges[j].0[1]).then(edges[i].0[0].total_cmp(&edges[j].0[0]))) else { return Vec::new() };
        let start = edges[first].0;
        let mut ring = Vec::new();
        let mut next = first;
        loop {
            let (from, to) = edges.swap_remove(next);
            ring.push(from);
            if far(to, start) <= JOINT_MM && ring.len() > 2 {
                break;
            }
            let near = (0..edges.len()).min_by(|&i, &j| far(edges[i].0, to).total_cmp(&far(edges[j].0, to)));
            let Some(near) = near.filter(|&i| far(edges[i].0, to) <= JOINT_MM) else { break };
            next = near;
        }
        // Points on a straight side are no corners.
        let count = ring.len();
        let corner = |i: usize| {
            let (a, p, b) = (ring[(i + count - 1) % count], ring[i], ring[(i + 1) % count]);
            let (u, v) = ([p[0] - a[0], p[1] - a[1]], [b[0] - p[0], b[1] - p[1]]);
            (u[0] * v[1] - u[1] * v[0]).abs() > 1e-4 * far(a, p) * far(p, b)
        };
        (0..count).filter(|&i| corner(i)).map(|i| ring[i]).collect()
    }

    /// The side and the middle of the largest upright square that fits in.
    pub fn square(&self) -> (f64, [f64; 2]) {
        let mut best = (0.0, [0.0; 2]);
        for (i, first) in self.slices.iter().enumerate() {
            let inner = |s: &Slice| (s.left[0].max(s.left[1]), s.right[0].min(s.right[1]));
            let (mut left, mut right) = inner(first);
            let mut top = first.y[1];
            loop {
                let (wide, high) = (right - left, top - first.y[0]);
                let side = wide.min(high);
                if side > best.0 {
                    best = (side, [(left + right) / 2.0, (first.y[0] + top) / 2.0]);
                }
                if wide <= high {
                    break;
                }
                // The strip above that shares the most with what is taken already.
                let common = |s: &&Slice| inner(s).1.min(right) - inner(s).0.max(left);
                let above = self.slices[i + 1..].iter().filter(|s| (s.y[0] - top).abs() < 0.01).max_by(|a, b| common(a).total_cmp(&common(b)));
                let Some(above) = above.filter(|s| common(s) > best.0) else { break };
                (left, right, top) = (left.max(inner(above).0), right.min(inner(above).1), above.y[1]);
            }
        }
        best
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn bar(a: [f64; 2], b: [f64; 2], thick: f64) -> Bar {
        Bar { a, b, half: thick / 2.0 }
    }

    /// Outside 6000 × 4000 along the axes, walls 200, a partition 100 at 2500 that stops short of the upper wall.
    fn house(short: f64) -> Vec<Bar> {
        vec![
            bar([0.0, 0.0], [6000.0, 0.0], 200.0),
            bar([6000.0, 0.0], [6000.0, 4000.0], 200.0),
            bar([6000.0, 4000.0], [0.0, 4000.0], 200.0),
            bar([0.0, 4000.0], [0.0, 0.0], 200.0),
            bar([2500.0, 0.0], [2500.0, 3900.0 - short], 100.0),
        ]
    }

    fn areas(bars: &[Bar]) -> Vec<f64> {
        let mut out: Vec<f64> = find(bars, &[]).iter().map(|s| (s.area_m2() * 1e4).round() / 1e4).collect();
        out.sort_by(f64::total_cmp);
        out
    }

    #[test]
    fn rooms_are_what_walls_close() {
        // 2350 × 3800 and 3350 × 3800.
        assert_eq!(areas(&house(0.0)), [8.93, 12.73]);
        assert_eq!(areas(&house(100.0)), [8.93, 12.73], "a partition that nearly reaches the wall");
        // A passage of a metre makes one room of two: less the partition 100 × 2900.
        let one = areas(&house(900.0));
        assert_eq!(one, [21.75]);
        assert!(areas(&house(0.0)[1..]).is_empty(), "nothing is closed without the lower wall");
        let spaces = find(&house(0.0), &[]);
        assert!(spaces[0].has([1000.0, 1000.0]) != spaces[1].has([1000.0, 1000.0]) && !spaces.iter().any(|s| s.has([-500.0, 1000.0])));
        let (side, at) = spaces.iter().find(|s| s.has([1000.0, 1000.0])).unwrap().square();
        assert_eq!((side, at[0]), (2350.0, 1275.0));
        assert_eq!(spaces[0].outline(), [[100.0, 100.0], [2450.0, 100.0], [2450.0, 3900.0], [100.0, 3900.0]]);
        // The partition of an open plan is gone round.
        let corners = [[100.0, 100.0], [2450.0, 100.0], [2450.0, 3000.0], [2550.0, 3000.0], [2550.0, 100.0], [5900.0, 100.0], [5900.0, 3900.0], [100.0, 3900.0]];
        assert_eq!(find(&house(900.0), &[])[0].outline(), corners);
    }

    #[test]
    fn a_turned_house_has_the_same_rooms() {
        let (cos, sin) = (0.8, 0.6);
        let turned = |p: [f64; 2]| [p[0] * cos - p[1] * sin + 5e6, p[0] * sin + p[1] * cos - 3e6];
        let bars: Vec<Bar> = house(0.0).iter().map(|b| Bar { a: turned(b.a), b: turned(b.b), half: b.half }).collect();
        let got = areas(&bars);
        assert!(got.len() == 2 && (got[0] - 8.93).abs() < 1e-3 && (got[1] - 12.73).abs() < 1e-3, "{got:?}");
        assert!(find(&bars, &[]).iter().all(|s| s.outline().len() == 4), "{:?}", find(&bars, &[]).iter().map(Space::outline).collect::<Vec<_>>());
    }

    #[test]
    fn a_body_of_any_form_closes_a_room_too() {
        // The partition stops a metre short, and an L of 300 × 1000 with a foot of 700 × 200 to the right fills the rest.
        let l = [[2350.0, 2900.0], [3050.0, 2900.0], [3050.0, 3100.0], [2650.0, 3100.0], [2650.0, 3950.0], [2350.0, 3950.0]];
        let got: Vec<f64> = find(&house(900.0), &[&[l.to_vec()]]).iter().map(|s| (s.area_m2() * 1e4).round() / 1e4).collect();
        // On the left 2350 × 3800 less 100 × 1000; on the right 3350 × 3800 less 500 × 200 and 100 × 800.
        assert_eq!(got.len(), 2);
        assert!(got.contains(&8.83) && got.contains(&12.55), "{got:?}");
        // A ring closes a place by itself.
        let ring = [vec![[0.0, 0.0], [3000.0, 0.0], [3000.0, 3000.0], [0.0, 3000.0]], vec![[200.0, 200.0], [2800.0, 200.0], [2800.0, 2800.0], [200.0, 2800.0]]];
        let got = find(&[bar([5000.0, 0.0], [6000.0, 0.0], 100.0), bar([5000.0, 500.0], [6000.0, 500.0], 100.0)], &[&ring]);
        assert_eq!(got.iter().map(Space::area_m2).collect::<Vec<_>>(), [6.76]);
    }

    #[test]
    fn a_room_goes_around_what_stands_inside_it() {
        let mut bars = house(0.0);
        // A shaft of 1000 × 800 outside, walls 100, stands free in the right room.
        for (a, b) in [([4000.0, 1000.0], [4900.0, 1000.0]), ([4900.0, 1000.0], [4900.0, 1700.0]), ([4900.0, 1700.0], [4000.0, 1700.0]), ([4000.0, 1700.0], [4000.0, 1000.0])] {
            bars.push(bar(a, b, 100.0));
        }
        let got = areas(&bars);
        // Inside the shaft 800 × 600; outside its corners are cut by quarters 50 × 50.
        assert_eq!(got, [0.48, 8.93, 11.94]);
    }
}
