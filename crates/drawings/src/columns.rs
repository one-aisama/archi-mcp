//! Columns: small closed bodies on the layers of walls and on those named after columns. A wall runs through a column or ends
//! in it, and the sides of the column are no faces of the wall.

use std::collections::HashMap;
use std::ops::RangeInclusive;

use archi_core::model::OpeningUse;
use serde::Serialize;

use crate::cyrillic;
use crate::legend::Legend;
use crate::marks::Sign;
use crate::rooms::Bar;
use crate::scene::{Area, Hatched, Scene, Segment};
use crate::walls::{Axis, dot, sub, union};
use crate::{Extents, from_the_left, round};

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Column {
    pub id: String,
    pub at_mm: [f64; 2],
    /// Along its first side and across it; of a round one both are the diameter.
    pub size_mm: [f64; 2],
    /// How the first side is turned from the X axis, from 0 to 90 degrees.
    #[serde(skip_serializing_if = "is_level")]
    pub turned_deg: f64,
    #[serde(skip_serializing_if = "std::ops::Not::not")]
    pub round: bool,
    pub layer: String,
}

fn is_level(degrees: &f64) -> bool {
    *degrees == 0.0
}

impl Column {
    /// Its corners; a round one has many.
    pub fn outline(&self) -> Vec<[f64; 2]> {
        let (sin, cos) = self.turned_deg.to_radians().sin_cos();
        let half = self.size_mm.map(|v| v / 2.0);
        let corners: Vec<[f64; 2]> = if self.round {
            (0..24).map(|i| (f64::from(i) * std::f64::consts::TAU / 24.0).sin_cos()).map(|(y, x)| [x * half[0], y * half[1]]).collect()
        } else {
            [[-1.0, -1.0], [1.0, -1.0], [1.0, 1.0], [-1.0, 1.0]].map(|k| [0, 1].map(|i| half[i] * k[i])).to_vec()
        };
        corners.into_iter().map(|[x, y]| [self.at_mm[0] + x * cos - y * sin, self.at_mm[1] + x * sin + y * cos]).collect()
    }
}

/// The body of a column.
#[derive(Clone, Debug)]
pub struct Post {
    middle: [f64; 2],
    /// Along its first side.
    u: [f64; 2],
    half: [f64; 2],
    round: bool,
    layer: String,
    /// It is known by a hatch or by its layer and not only by its shape.
    pub sure: bool,
}

/// Sides of a column on a layer of walls. A body so many times longer than it is wide is a wall there.
const SIDE_MM: RangeInclusive<f64> = 200.0..=1200.0;
const LONG: f64 = 2.0;
/// On a layer that says itself that it is about columns.
const NAMED_MM: RangeInclusive<f64> = 150.0..=3000.0;
/// Smaller circles on a layer of walls are pipes and posts of railings.
const ROUND_MM: RangeInclusive<f64> = 250.0..=1500.0;
/// Sides meet at a corner, and lines lie on one straight line, with this accuracy.
const JOINT_MM: f64 = 2.0;
const STRAIGHT_MM: f64 = 5.0;
/// A wall stops so close to its column.
pub const NEAR_MM: f64 = 20.0;
/// A line beyond the column is a face of a wall when it is not shorter.
const FACE_MM: f64 = 300.0;
/// Shorter lines say nothing of a column.
const STUB_MM: f64 = 100.0;
/// The walls of a plan are hatched when so many hatched bodies as long as walls stand so close. Other plans of the same file
/// may be drawn in another way.
const HATCHING: usize = 3;
const AROUND_MM: f64 = 15_000.0;
/// Between two piers of a wall stands a window or a door, no wider than this.
const OPENING_MM: f64 = 3000.0;
const FILLED: f64 = 0.6;

pub fn by_name(layer: &str) -> bool {
    let layer = layer.to_lowercase();
    ["column", "pillar", "s-cols"].iter().chain(cyrillic::COLUMN_NAMES).any(|w| layer.contains(w))
}

impl Post {
    fn side(&self, k: usize) -> [f64; 2] {
        if k == 0 { self.u } else { [-self.u[1], self.u[0]] }
    }

    /// Half of its size along a direction.
    fn reach(&self, way: [f64; 2]) -> f64 {
        if self.round { self.half[0] } else { (0..2).map(|k| self.half[k] * dot(self.side(k), way).abs()).sum() }
    }

    pub fn is_round(&self) -> bool {
        self.round
    }

    pub fn middle(&self) -> [f64; 2] {
        self.middle
    }

    pub fn layer(&self) -> &str {
        &self.layer
    }

    pub fn has(&self, p: [f64; 2], loose: f64) -> bool {
        let d = sub(p, self.middle);
        if self.round { d[0].hypot(d[1]) <= self.half[0] + loose } else { (0..2).all(|k| dot(d, self.side(k)).abs() <= self.half[k] + loose) }
    }

    /// The stretch of a wall that it takes: at least a half of the thinner of the two stands in the other one.
    pub fn takes(&self, axis: &Axis, offs: (f64, f64)) -> Option<(f64, f64)> {
        let (t, off) = (axis.t(self.middle), axis.off(self.middle));
        let (along, across) = (self.reach(axis.u), self.reach(axis.n));
        let common = (off + across).min(offs.1) - (off - across).max(offs.0);
        (common >= 0.5 * (offs.1 - offs.0).min(2.0 * across)).then_some((t - along, t + along))
    }

    /// The middles of its sides.
    fn ends(&self) -> Vec<[f64; 2]> {
        (0..2).flat_map(|k| [-1.0, 1.0].map(|way| [0, 1].map(|i| self.middle[i] + self.side(k)[i] * self.half[k] * way))).collect()
    }

    /// Whether a line is one of its sides or a part of it.
    pub fn is_side(&self, a: [f64; 2], b: [f64; 2]) -> bool {
        if self.round {
            return false;
        }
        let [a, b] = [a, b].map(|p| sub(p, self.middle));
        (0..2).any(|k| {
            let (across, along) = (self.side(k), self.side(1 - k));
            let on = |p: [f64; 2]| (dot(p, across).abs() - self.half[k]).abs() <= JOINT_MM && dot(p, along).abs() <= self.half[1 - k] + JOINT_MM;
            on(a) && on(b) && dot(a, across) * dot(b, across) > 0.0
        })
    }

    /// For the search of rooms; a round one is a square of the same area.
    pub fn bar(&self) -> Bar {
        let k = if self.round { std::f64::consts::PI.sqrt() / 2.0 } else { 1.0 };
        let end = |way: f64| [0, 1].map(|i| self.middle[i] + self.u[i] * self.half[0] * k * way);
        Bar { a: end(-1.0), b: end(1.0), half: self.half[1] * k }
    }

    fn extents(&self) -> Extents {
        let reach = [self.reach([1.0, 0.0]), self.reach([0.0, 1.0])];
        Extents { min_mm: [0, 1].map(|k| self.middle[k] - reach[k]), max_mm: [0, 1].map(|k| self.middle[k] + reach[k]) }
    }

    fn told(&self, id: String) -> Column {
        let turned = round(self.u[1].atan2(self.u[0]).to_degrees());
        let turned_deg = if self.round || turned.abs() < 0.05 { 0.0 } else { turned };
        Column { id, at_mm: self.middle.map(round), size_mm: self.half.map(|v| round(2.0 * v)), turned_deg, round: self.round, layer: self.layer.clone() }
    }
}

pub fn told(posts: &[Post]) -> Vec<Column> {
    let middles: Vec<[f64; 2]> = posts.iter().map(|p| p.middle).collect();
    from_the_left(&middles).into_iter().enumerate().map(|(i, k)| posts[k].told(format!("C{}", i + 1))).collect()
}

/// Whether a side goes to the right and not down: of the four sides of a rectangle one does, on its way around.
fn is_first(way: [f64; 2]) -> bool {
    way[0] > 0.01 * way[1].abs() && way[1] >= -0.01 * way[0]
}

/// A line from one of its ends to the other one.
type Way = ([f64; 2], [f64; 2]);

/// The rectangles that these lines close by their ends.
fn closed(segments: &[&Segment], sides: &RangeInclusive<f64>) -> Vec<Post> {
    let short: Vec<&Segment> = segments.iter().copied().filter(|s| sides.contains(&length(s))).collect();
    let cell = |p: [f64; 2]| p.map(|v| (v / 4.0).floor() as i64);
    let mut ends: HashMap<[i64; 2], Vec<Way>> = HashMap::new();
    for s in &short {
        ends.entry(cell(s.a)).or_default().push((s.a, s.b));
        ends.entry(cell(s.b)).or_default().push((s.b, s.a));
    }
    let far = |a: [f64; 2], b: [f64; 2]| (a[0] - b[0]).hypot(a[1] - b[1]);
    // The other ends of the lines that begin here.
    let from = |p: [f64; 2]| {
        let c = cell(p);
        let around = (-1..=1).flat_map(move |x| (-1..=1).map(move |y| [c[0] + x, c[1] + y]));
        around.filter_map(|k| ends.get(&k)).flatten().filter(move |e| far(e.0, p) <= JOINT_MM).map(|e| e.1)
    };
    let mut out = Vec::new();
    for s in &short {
        // The lower side goes from the left to the right, so every rectangle is met once.
        let (a, b) = if is_first(sub(s.b, s.a)) { (s.a, s.b) } else { (s.b, s.a) };
        let d = sub(b, a);
        if !is_first(d) {
            continue;
        }
        let long = length(s);
        let u = d.map(|v| v / long);
        let up = [-u[1], u[0]];
        let square = |c: &[f64; 2]| {
            let v = sub(*c, b);
            dot(v, u).abs() <= 0.02 * dot(v, up)
        };
        let closing = from(b).filter(square).find(|&c| {
            let corner = [0, 1].map(|k| a[k] + c[k] - b[k]);
            from(c).filter(|&e| far(e, corner) <= 2.0 * JOINT_MM).any(|e| from(e).any(|p| far(p, a) <= JOINT_MM))
        });
        if let Some(c) = closing {
            out.push(Post { middle: [0, 1].map(|k| (a[k] + c[k]) / 2.0), u, half: [long / 2.0, dot(sub(c, b), up) / 2.0], round: false, layer: s.layer.clone(), sure: false });
        }
    }
    out
}

/// A hatched body that is a rectangle.
fn hatched(area: &Area) -> Option<Post> {
    let [points] = area.loops.as_slice() else { return None };
    let near = |a: [f64; 2], b: [f64; 2]| sub(a, b).iter().all(|v| v.abs() <= JOINT_MM);
    let mut points = points.clone();
    points.dedup_by(|a, b| near(*a, *b));
    while points.len() > 1 && near(points[0], points[points.len() - 1]) {
        points.pop();
    }
    let count = points.len();
    // A point in the middle of a side is no corner.
    let turns = |i: &usize| {
        let [before, after] = [points[(i + count - 1) % count], points[(i + 1) % count]].map(|q| sub(q, points[*i]));
        dot(before, after).abs() < 0.98 * before[0].hypot(before[1]) * after[0].hypot(after[1])
    };
    let corners: Vec<[f64; 2]> = (0..count).filter(turns).map(|i| points[i]).collect();
    let [a, b, c, d] = corners[..] else { return None };
    let sides = [sub(b, a), sub(c, b)];
    let [m, n] = sides.map(|v| v[0].hypot(v[1]));
    let shut = [0, 1].iter().all(|&k| (a[k] + c[k] - b[k] - d[k]).abs() <= 2.0 * JOINT_MM);
    if !shut || dot(sides[0], sides[1]).abs() > 0.02 * m * n {
        return None;
    }
    // The first side is the one that goes to the right and not down.
    let mut u = sides[0].map(|v| v / m);
    let mut half = [m / 2.0, n / 2.0];
    if ![u, u.map(|v| -v)].into_iter().any(is_first) {
        (u, half) = ([-u[1], u[0]], [half[1], half[0]]);
    }
    if u[0] < 0.0 {
        u = u.map(|v| -v);
    }
    Some(Post { middle: [0, 1].map(|k| (a[k] + c[k]) / 2.0), u, half, round: false, layer: area.how.layer.clone(), sure: true })
}

/// `lines` and `areas` are those of the walls, and `of_walls` tells their layers; `signs` tell the piers between windows
/// from columns.
pub fn find(scene: &Scene, (lines, areas): (&[&Segment], &[&Area]), of_walls: &dyn Fn(&str) -> bool, signs: &[Sign], legend: &Legend) -> Vec<Post> {
    let named = |layer: &str| by_name(layer) && !of_walls(layer) && !scene.is_hidden(layer);
    let circle = |c: &([f64; 2], f64, String), sure: bool| Post { middle: c.0, u: [1.0, 0.0], half: [c.1; 2], round: true, layer: c.2.clone(), sure };
    let own: Vec<&Segment> = scene.segments.iter().filter(|s| named(&s.layer)).collect();
    let mut out = closed(&own, &NAMED_MM);
    out.extend(scene.areas.iter().filter(|a| named(&a.how.layer)).filter_map(hatched));
    out.extend(scene.circles.iter().filter(|c| named(&c.2)).map(|c| circle(c, true)));
    out.retain(|p| p.half.iter().all(|h| NAMED_MM.contains(&(2.0 * h))));
    out.iter_mut().for_each(|p| p.sure = true);

    let small = |p: &Post| p.half.iter().all(|h| SIDE_MM.contains(&(2.0 * h))) && p.half[0].max(p.half[1]) <= LONG * p.half[0].min(p.half[1]);
    let mut maybe: Vec<Post> = areas.iter().filter_map(|a| hatched(a)).collect();
    maybe.extend(closed(lines, &SIDE_MM));
    maybe.extend(scene.circles.iter().filter(|c| of_walls(&c.2) && ROUND_MM.contains(&(2.0 * c.1))).map(|c| circle(c, false)));
    maybe.retain(small);
    let maybe = once(maybe);

    let boxes: Vec<(Extents, &Area)> = areas.iter().filter_map(|a| Some((Extents::of(a.loops.iter().flatten().copied())?, *a))).collect();
    // The long bodies are walls.
    let long: Vec<(&Extents, &Hatched)> = boxes.iter().filter(|(b, _)| (0..2).any(|k| b.max_mm[k] - b.min_mm[k] > *SIDE_MM.end())).map(|(b, a)| (b, &a.how)).collect();
    let is_near = |b: &Extents, p: &Post| (0..2).all(|k| b.min_mm[k] - AROUND_MM <= p.middle[k] && p.middle[k] <= b.max_mm[k] + AROUND_MM);
    let others: Vec<&Segment> = lines.iter().copied().filter(|s| length(s) >= STUB_MM && !maybe.iter().any(|p| p.is_side(s.a, s.b))).collect();
    let is_column = |p: &Post| match own_hatch(p, &boxes) {
        // Only small bodies are hatched like this.
        Some(how) if !long.iter().any(|(_, h)| *h == how) => true,
        Some(how) => !is_part(p, how, &boxes) && !is_pier(p, &maybe, &others, signs),
        // Among hatched walls an empty box is a shaft or a piece of equipment, and so is one that is crossed out.
        None => long.iter().filter(|(b, _)| is_near(b, p)).count() < HATCHING && !is_crossed(p, &others) && !is_pier(p, &maybe, &others, signs),
    };
    let found: Vec<Post> = maybe.iter().filter(|p| is_column(p)).map(|p| Post { sure: own_hatch(p, &boxes).is_some(), ..p.clone() }).collect();
    out.extend(found);
    out.retain(|p| !legend.holds(p.ends().into_iter()));
    once(out)
}

fn length(s: &Segment) -> f64 {
    let d = sub(s.b, s.a);
    d[0].hypot(d[1])
}

/// Those that are drawn twice or stand inside another one stay once.
fn once(mut posts: Vec<Post>) -> Vec<Post> {
    posts.sort_by(|a, b| (b.half[0] * b.half[1]).total_cmp(&(a.half[0] * a.half[1])));
    let mut out: Vec<Post> = Vec::new();
    for p in posts {
        match out.iter_mut().find(|q| p.ends().iter().all(|&e| q.has(e, NEAR_MM))) {
            Some(same) => same.sure |= p.sure,
            None => out.push(p),
        }
    }
    out
}

/// How the column itself is hatched.
fn own_hatch<'a>(post: &Post, areas: &[(Extents, &'a Area)]) -> Option<&'a Hatched> {
    let own = post.extents();
    let same = |b: &Extents| (0..2).all(|k| (b.min_mm[k] - own.min_mm[k]).abs() <= NEAR_MM && (b.max_mm[k] - own.max_mm[k]).abs() <= NEAR_MM);
    areas.iter().find(|(b, _)| same(b)).map(|(_, a)| &a.how)
}

/// The body right beside it is hatched in the same way: both are one thing.
fn is_part(post: &Post, how: &Hatched, areas: &[(Extents, &Area)]) -> bool {
    let beside = (0..2).flat_map(|k| [-1.0, 1.0].map(|way| [0, 1].map(|i| post.middle[i] + post.side(k)[i] * (post.half[k] + NEAR_MM) * way)));
    let mut beside = beside.filter(|&p| !post.has(p, 0.0));
    beside.any(|p| areas.iter().any(|(b, a)| a.how == *how && b.has(p) && a.has(p)))
}

/// Lines within it cross a shaft out.
fn is_crossed(post: &Post, lines: &[&Segment]) -> bool {
    lines.iter().any(|s| length(s) > post.half[0].min(post.half[1]) && post.has(s.a, JOINT_MM) && post.has(s.b, JOINT_MM))
}

/// A piece of a wall between two openings: both its faces run on beyond it, or another such piece stands past a window.
fn is_pier(post: &Post, all: &[Post], lines: &[&Segment], signs: &[Sign]) -> bool {
    if post.round {
        return false;
    }
    (0..2).any(|k| {
        let (along, across) = (post.side(k), post.side(1 - k));
        let (half, wide) = (post.half[k], post.half[1 - k]);
        let place = |p: [f64; 2]| {
            let d = sub(p, post.middle);
            (dot(d, along), dot(d, across))
        };
        let runs_on = |face: f64| {
            lines.iter().any(|s| {
                let (a, b) = (place(s.a), place(s.b));
                let on = (a.1 - face).abs() <= STRAIGHT_MM && (b.1 - face).abs() <= STRAIGHT_MM;
                let (low, high) = (a.0.min(b.0), a.0.max(b.0));
                // What of the line is on the right of the column and on the left of it.
                let beyond = [(low.max(half), high), (-high.min(-half), -low)];
                on && beyond.iter().any(|(from, to)| *from - half <= OPENING_MM && to - from >= FACE_MM)
            })
        };
        let past_a_window = |other: &Post| {
            let at = place(other.middle);
            let gap = (half, at.0.abs() - other.reach(along));
            let level = at.1.abs() <= STRAIGHT_MM && (other.reach(across) - wide).abs() <= STRAIGHT_MM;
            level && !other.round && gap.1 - gap.0 > 0.0 && gap.1 - gap.0 <= OPENING_MM && {
                let way = at.0.signum();
                let drawn = signs.iter().filter(|s| s.usage != Some(OpeningUse::Door)).filter_map(|s| s.line).filter_map(|line| {
                    let [a, b] = line.map(place);
                    let inside = a.1.abs() <= wide + NEAR_MM && b.1.abs() <= wide + NEAR_MM;
                    let (a, b) = (a.0 * way, b.0 * way);
                    let (low, high) = (a.min(b).max(gap.0), a.max(b).min(gap.1));
                    (inside && high > low).then_some((low, high))
                });
                union(drawn.collect()).iter().map(|(a, b)| b - a).sum::<f64>() >= FILLED * (gap.1 - gap.0)
            }
        };
        runs_on(wide) && runs_on(-wide) || all.iter().any(past_a_window)
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn line(a: [f64; 2], b: [f64; 2]) -> Segment {
        Segment { a, b, layer: "Walls".to_owned(), block: None, hatch: false }
    }

    /// The sides of a rectangle, each from any end.
    fn frame(corners: [[f64; 2]; 4]) -> Vec<Segment> {
        (0..4).map(|i| if i % 2 == 0 { line(corners[i], corners[(i + 1) % 4]) } else { line(corners[(i + 1) % 4], corners[i]) }).collect()
    }

    fn found(segments: Vec<Segment>) -> Vec<([f64; 2], [f64; 2], f64)> {
        let mut scene = Scene::default();
        (scene.segments, scene.unit) = (segments, 1.0);
        let lines: Vec<&Segment> = scene.segments.iter().collect();
        let posts = find(&scene, (&lines, &[]), &|layer| layer == "Walls", &[], &Legend::default());
        told(&posts).into_iter().map(|c| (c.at_mm, c.size_mm, c.turned_deg)).collect()
    }

    fn level(x: f64, y: f64, wide: f64, high: f64) -> Vec<Segment> {
        frame([[x, y], [x + wide, y], [x + wide, y + high], [x, y + high]])
    }

    #[test]
    fn columns_are_numbered_from_the_left_and_from_the_bottom() {
        let at = [[6000.0, 0.0], [0.004, 0.0], [0.0, 3000.0], [6000.0, -5000.0], [49.0, 6000.0], [120.0, -9000.0]];
        assert_eq!(from_the_left(&at), [1, 2, 4, 5, 3, 0], "thousandths of a millimetre decide nothing");
        assert_eq!(from_the_left(&[]), [0; 0]);
    }

    #[test]
    fn a_small_closed_box_is_a_column() {
        assert_eq!(found(level(1000.0, 2000.0, 400.0, 600.0)), [([1200.0, 2300.0], [400.0, 600.0], 0.0)]);
        let (cos, sin) = (30_f64.to_radians().cos(), 30_f64.to_radians().sin());
        let turned = |x: f64, y: f64| [x * cos - y * sin, x * sin + y * cos];
        assert_eq!(found(frame([turned(0.0, 0.0), turned(400.0, 0.0), turned(400.0, 400.0), turned(0.0, 400.0)])), [([73.21, 273.21], [400.0, 400.0], 30.0)]);
        assert_eq!(found(level(0.0, 0.0, 400.0, 900.0)), [], "a long one is a wall");
        assert_eq!(found(level(0.0, 0.0, 100.0, 100.0)), [], "a small one is a pipe or a duct");
        assert_eq!(found(level(0.0, 0.0, 400.0, 400.0)[..3].iter().map(|s| line(s.a, s.b)).collect()), [], "an open one is not a body");
        let shaft: Vec<Segment> = level(0.0, 0.0, 400.0, 400.0).into_iter().chain([line([0.0, 0.0], [400.0, 400.0])]).collect();
        assert_eq!(found(shaft), [], "a crossed one is a shaft");
    }

    #[test]
    fn a_pier_between_openings_is_not_a_column() {
        let pier = || level(2000.0, 0.0, 400.0, 300.0);
        let both: Vec<Segment> = pier().into_iter().chain([line([0.0, 0.0], [1000.0, 0.0]), line([0.0, 300.0], [1000.0, 300.0])]).collect();
        assert_eq!(found(both), []);
        let one: Vec<Segment> = pier().into_iter().chain([line([0.0, 0.0], [1000.0, 0.0])]).collect();
        assert_eq!(found(one).len(), 1, "a wall flush with one side only");
        let caps: Vec<Segment> = pier().into_iter().chain([line([2000.0, -50.0], [2000.0, 350.0]), line([2400.0, -50.0], [2400.0, 350.0])]).collect();
        assert_eq!(found(caps).len(), 1, "ends of thicker walls at both sides");
        let row: Vec<Segment> = level(0.0, 0.0, 400.0, 400.0).into_iter().chain(level(2400.0, 0.0, 400.0, 400.0)).collect();
        assert_eq!(found(row).len(), 2, "a row of columns with nothing between them");
    }

    #[test]
    fn walls_run_through_and_lines_of_the_sides_are_known() {
        let post = Post { middle: [0.0, 0.0], u: [1.0, 0.0], half: [200.0, 300.0], round: false, layer: String::new(), sure: true };
        let axis = Axis { u: [0.0, 1.0], n: [-1.0, 0.0] };
        assert_eq!(post.takes(&axis, (-100.0, 100.0)), Some((-300.0, 300.0)));
        assert_eq!(post.takes(&axis, (190.0, 390.0)), None, "it only stands beside");
        assert!(post.is_side([-200.0, -300.0], [-200.0, 100.0]) && post.is_side([-200.0, 300.0], [200.0, 300.0]));
        assert!(!post.is_side([-200.0, -300.0], [200.0, 300.0]) && !post.is_side([-200.0, 0.0], [200.0, 0.0]) && !post.is_side([-200.0, 300.0], [-200.0, 900.0]));
    }
}
