//! Rooms that open into one another without a door. No wall parts them: the border runs on from the end of a wall to the
//! wall before it, and only where names on both sides ask for it.

use super::space::{Bar, REACH_MM, Space, find, hit, way};

/// What is written in a room: where, and its area when it is known.
pub struct Label {
    pub at: [f64; 2],
    pub area_m2: Option<f64>,
}

/// Rooms do not open into one another wider.
const WIDEST_MM: f64 = 6000.0;
/// The end of a body that became no wall is not wider.
const END_MM: f64 = 400.0;
/// The border itself takes next to nothing.
const HALF_MM: f64 = 2.5;
const INTO_MM: f64 = 10.0;
/// The parts are the rooms when their areas are so close to what is written.
const AREA: f64 = 0.15;

struct Cut {
    a: [f64; 2],
    b: [f64; 2],
}

impl Cut {
    fn long(&self) -> f64 {
        (self.b[0] - self.a[0]).hypot(self.b[1] - self.a[1])
    }

    fn middle(&self) -> [f64; 2] {
        [0, 1].map(|k| (self.a[k] + self.b[k]) / 2.0)
    }

    fn bar(&self) -> Bar {
        let u = [0, 1].map(|k| (self.b[k] - self.a[k]) / self.long());
        Bar { a: [0, 1].map(|k| self.a[k] - u[k] * INTO_MM), b: [0, 1].map(|k| self.b[k] + u[k] * INTO_MM), half: HALF_MM }
    }

    /// A point on each side.
    fn sides(&self) -> [[f64; 2]; 2] {
        let (m, long) = (self.middle(), self.long());
        let n = [-(self.b[1] - self.a[1]) / long, (self.b[0] - self.a[0]) / long].map(|v| v * (HALF_MM + 3.0));
        [[m[0] - n[0], m[1] - n[1]], [m[0] + n[0], m[1] + n[1]]]
    }

    fn crosses(&self, other: &Cut) -> bool {
        let turn = |a: [f64; 2], b: [f64; 2], p: [f64; 2]| (b[0] - a[0]) * (p[1] - a[1]) - (b[1] - a[1]) * (p[0] - a[0]);
        let parts = |a: &Cut, b: &Cut| turn(a.a, a.b, b.a) * turn(a.a, a.b, b.b) <= 0.0;
        parts(self, other) && parts(other, self)
    }
}

fn is_inside(loops: &[Vec<[f64; 2]>], p: [f64; 2]) -> bool {
    let sides = loops.iter().flat_map(|l| (0..l.len()).map(move |i| (l[i], l[(i + 1) % l.len()])));
    sides.filter(|(a, b)| (a[1] > p[1]) != (b[1] > p[1]) && p[0] < a[0] + (p[1] - a[1]) / (b[1] - a[1]) * (b[0] - a[0])).count() % 2 == 1
}

/// How far along the ray the figure begins.
fn reached(from: [f64; 2], u: [f64; 2], loops: &[Vec<[f64; 2]>]) -> Option<f64> {
    if is_inside(loops, from) {
        return Some(0.0);
    }
    let sides = loops.iter().flat_map(|l| (0..l.len()).map(move |i| (l[i], l[(i + 1) % l.len()])));
    let hits = sides.filter_map(|(a, b)| {
        let (e, to) = ([b[0] - a[0], b[1] - a[1]], [a[0] - from[0], a[1] - from[1]]);
        let turn = u[0] * e[1] - u[1] * e[0];
        let (t, s) = ((to[0] * e[1] - to[1] * e[0]) / turn, (to[0] * u[1] - to[1] * u[0]) / turn);
        (turn.abs() > 1e-9 && t >= 0.0 && (0.0..=1.0).contains(&s)).then_some(t)
    });
    hits.reduce(f64::min)
}

/// From every free end of a wall straight on to what stands before it.
fn candidates(bars: &[Bar], walls: usize, solids: &[&[Vec<[f64; 2]>]]) -> Vec<Cut> {
    let ways: Vec<Option<[f64; 2]>> = bars.iter().map(way).collect();
    let ahead = |from: [f64; 2], u: [f64; 2], own: Option<usize>| {
        let of_bars = bars.iter().zip(&ways).enumerate().filter(|(j, _)| own != Some(*j)).filter_map(|(_, (bar, w))| hit(from, u, bar, (*w)?, WIDEST_MM));
        let of_solids = solids.iter().filter_map(|s| reached(from, u, s)).filter(|t| *t <= WIDEST_MM);
        of_bars.chain(of_solids).reduce(f64::min)
    };
    let mut out: Vec<Cut> = Vec::new();
    let mut add = |rays: &[[f64; 2]], u: [f64; 2], own: Option<usize>| {
        let nearest = rays.iter().filter_map(|&from| Some((ahead(from, u, own)?, from))).min_by(|a, b| a.0.total_cmp(&b.0));
        if let Some((long, a)) = nearest.filter(|n| n.0 > REACH_MM) {
            out.push(Cut { a, b: [a[0] + u[0] * long, a[1] + u[1] * long] });
        }
    };
    for (i, bar) in bars[..walls].iter().enumerate() {
        let Some(u) = ways[i] else { continue };
        let side = bar.half * 0.9;
        for (tip, u) in [(bar.a, u.map(|v| -v)), (bar.b, u)] {
            // The middle first: of equal ones it is taken.
            add(&[0.0, -side, side].map(|s| [tip[0] - u[1] * s, tip[1] + u[0] * s]), u, Some(i));
        }
    }
    for solid in solids {
        for l in solid.iter() {
            for (a, b) in (0..l.len()).map(|i| (l[i], l[(i + 1) % l.len()])) {
                let long = (b[0] - a[0]).hypot(b[1] - a[1]);
                if !(2.0 * HALF_MM..=END_MM).contains(&long) {
                    continue;
                }
                let middle = [0, 1].map(|k| (a[k] + b[k]) / 2.0);
                let n = [(b[1] - a[1]) / long, -(b[0] - a[0]) / long];
                let out_of = [n, n.map(|v| -v)].into_iter().find(|n| !is_inside(solid, [middle[0] + n[0], middle[1] + n[1]]));
                if let Some(n) = out_of {
                    add(&[[middle[0] + n[0], middle[1] + n[1]]], n, None);
                }
            }
        }
    }
    out.sort_by(|a, b| a.long().total_cmp(&b.long()));
    let mut kept: Vec<Cut> = Vec::new();
    for cut in out {
        if !kept.iter().any(|k| k.crosses(&cut)) {
            kept.push(cut);
        }
    }
    kept
}

/// Parts of the plan that are taken together. The first one is everything outside.
struct Parts {
    of: Vec<usize>,
    labels: Vec<Vec<usize>>,
    area_m2: Vec<f64>,
}

impl Parts {
    fn root(&self, mut i: usize) -> usize {
        while self.of[i] != i {
            i = self.of[i];
        }
        i
    }

    fn join(&mut self, a: usize, b: usize) {
        let (a, b) = (self.root(a), self.root(b));
        let (to, from) = (a.min(b), a.max(b));
        if to != from {
            self.of[from] = to;
            let labels = std::mem::take(&mut self.labels[from]);
            self.labels[to].extend(labels);
            self.area_m2[to] += self.area_m2[from];
        }
    }
}

/// The places with those parted that hold several rooms, and the middles of the borders between them. The first `walls` of
/// the bars are walls, the others are columns.
pub fn part((bars, walls): (&[Bar], usize), solids: &[&[Vec<[f64; 2]>]], spaces: Vec<Space>, labels: &[Label]) -> (Vec<Space>, Vec<[f64; 2]>) {
    let place = |spaces: &[Space], p: [f64; 2]| spaces.iter().position(|s| s.has(p));
    let mut counts = vec![0; spaces.len()];
    let mut open = false;
    for label in labels {
        match place(&spaces, label.at) {
            Some(i) => counts[i] += 1,
            None => open |= label.area_m2.is_some(),
        }
    }
    if !open && counts.iter().all(|&n| n < 2) {
        return (spaces, Vec::new());
    }
    let cuts = candidates(bars, walls, solids);
    let with = |cuts: &mut dyn Iterator<Item = &Cut>| find(&bars.iter().copied().chain(cuts.map(Cut::bar)).collect::<Vec<_>>(), solids);
    let cells = with(&mut cuts.iter());
    let node = |p: [f64; 2]| place(&cells, p).map_or(0, |i| i + 1);
    let beside: Vec<[usize; 2]> = cuts.iter().map(|c| c.sides().map(node)).collect();
    let mut parts = Parts { of: (0..=cells.len()).collect(), labels: vec![Vec::new(); cells.len() + 1], area_m2: [0.0].into_iter().chain(cells.iter().map(Space::area_m2)).collect() };
    for (i, label) in labels.iter().enumerate() {
        let at = node(label.at);
        if at > 0 {
            parts.labels[at].push(i);
        }
    }
    // Wide borders are the first to go: rooms are parted where they are narrowest.
    for &[a, b] in beside.iter().rev() {
        let (a, b) = (parts.root(a), parts.root(b));
        let named = |i: usize| i == 0 || !parts.labels[i].is_empty();
        if !(named(a) && named(b)) {
            parts.join(a, b);
        }
    }
    // What does not agree with the written areas was parted at a wrong place.
    loop {
        let kept: Vec<[usize; 2]> = beside.iter().map(|s| s.map(|i| parts.root(i))).filter(|s| s[0] != s[1]).collect();
        let is_wrong = |i: usize| {
            let agrees = |written: f64| (written - parts.area_m2[i]).abs() <= AREA * written.max(parts.area_m2[i]);
            let to_outside = kept.iter().any(|s| s.contains(&i) && s.contains(&0));
            match parts.labels[i][..] {
                _ if i == 0 => false,
                [one] => labels[one].area_m2.map_or(to_outside, |written| !agrees(written)),
                _ => to_outside,
            }
        };
        let Some([a, b]) = kept.iter().copied().find(|s| s.iter().any(|&i| is_wrong(i))) else { break };
        parts.join(a, b);
    }
    let borders: Vec<&Cut> = cuts.iter().zip(&beside).filter(|(_, s)| parts.root(s[0]) != parts.root(s[1])).map(|(c, _)| c).collect();
    if borders.is_empty() {
        return (spaces, Vec::new());
    }
    (with(&mut borders.iter().copied()), borders.iter().map(|c| c.middle()).collect())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn bar(a: [f64; 2], b: [f64; 2], thick: f64) -> Bar {
        Bar { a, b, half: thick / 2.0 }
    }

    /// Ten metres by five with a wall across that ends 2 m before the lower wall: 5.9 and 3.9 m between the faces.
    fn house() -> Vec<Bar> {
        vec![
            bar([0.0, 0.0], [10_000.0, 0.0], 200.0),
            bar([10_000.0, 0.0], [10_000.0, 5000.0], 200.0),
            bar([10_000.0, 5000.0], [0.0, 5000.0], 200.0),
            bar([0.0, 5000.0], [0.0, 0.0], 200.0),
            bar([6000.0, 5000.0], [6000.0, 2000.0], 100.0),
        ]
    }

    fn parted(bars: &[Bar], solids: &[&[Vec<[f64; 2]>]], labels: &[Label]) -> (Vec<f64>, usize) {
        let (spaces, borders) = part((bars, bars.len()), solids, find(bars, solids), labels);
        let mut areas: Vec<f64> = spaces.iter().map(|s| (s.area_m2() * 100.0).round() / 100.0).collect();
        areas.sort_by(f64::total_cmp);
        (areas, borders.len())
    }

    fn label(x: f64, y: f64, area_m2: Option<f64>) -> Label {
        Label { at: [x, y], area_m2 }
    }

    #[test]
    fn two_names_in_one_place_are_parted_by_the_line_of_the_wall() {
        let two = [label(2000.0, 2500.0, Some(28.1)), label(8000.0, 2500.0, Some(18.5))];
        let (areas, borders) = parted(&house(), &[], &two);
        assert_eq!(borders, 1);
        assert!((areas[0] - 18.48).abs() < 0.1 && (areas[1] - 28.08).abs() < 0.1, "{areas:?}");
        // Without areas the names are enough.
        assert_eq!(parted(&house(), &[], &[label(2000.0, 2500.0, None), label(8000.0, 2500.0, None)]).1, 1);
    }

    #[test]
    fn a_place_with_one_name_stays_whole_and_so_does_one_whose_areas_do_not_agree() {
        assert_eq!(parted(&house(), &[], &[label(2000.0, 2500.0, Some(46.7))]).1, 0);
        // Both names stand on one side, or the areas tell of a border elsewhere.
        assert_eq!(parted(&house(), &[], &[label(1000.0, 2500.0, None), label(3000.0, 2500.0, None)]).1, 0);
        assert_eq!(parted(&house(), &[], &[label(2000.0, 2500.0, Some(12.0)), label(8000.0, 2500.0, Some(34.0))]).1, 0);
    }

    #[test]
    fn a_house_without_its_front_door_is_closed_when_the_area_agrees() {
        let mut open = house();
        open[0] = bar([0.0, 0.0], [7000.0, 0.0], 200.0);
        assert_eq!(find(&open, &[]).len(), 0);
        let (areas, borders) = parted(&open, &[], &[label(2000.0, 2500.0, Some(28.1)), label(8000.0, 2500.0, Some(18.5))]);
        assert_eq!((areas.len(), borders), (2, 2), "{areas:?}");
        assert_eq!(parted(&open, &[], &[label(2000.0, 2500.0, None), label(8000.0, 2500.0, None)]).1, 0, "nothing proves it");
    }

    #[test]
    fn a_border_runs_from_the_end_of_an_unread_body_too() {
        let mut bars = house();
        bars.truncate(4);
        let stub = vec![vec![[5950.0, 4900.0], [5950.0, 3000.0], [6050.0, 3000.0], [6050.0, 4900.0]]];
        let (areas, borders) = parted(&bars, &[&stub], &[label(2000.0, 2500.0, Some(28.1)), label(8000.0, 2500.0, Some(18.5))]);
        assert_eq!((areas.len(), borders), (2, 1), "{areas:?}");
    }
}
