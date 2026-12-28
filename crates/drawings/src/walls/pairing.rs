//! Which parallel lines are the two faces of a wall.

use std::collections::{BTreeMap, BTreeSet};

use super::faces::{Drawing, FaceLine};
use super::{Along, EPS, Limits, SLOP_MM, WIDE_GAP_MM, union};
use crate::columns::Post;
use crate::scene::Hatched;

/// So many lines at one and the same distance are steps or a grating.
const STEPS: usize = 5;
const EVEN_MM: f64 = 2.0;
/// A thinner strip between two lines is nothing but a line drawn askew.
const LEAST_LAYER_MM: f64 = 9.5;
/// The line of plaster runs along such a share of the face that it covers.
const COVERS: f64 = 0.5;
/// So many times longer is a wall than what stands at its side.
const MUCH_LONGER: f64 = 2.0;
/// Windows drawn between two lines along such a share of them say that these are the faces of the wall, when there are
/// next to none between the others.
const GLAZED: f64 = 0.3;
const BARE: f64 = 0.05;

/// A stretch of wall between two face lines.
pub struct Band {
    pub dir: usize,
    pub offs: (f64, f64),
    /// Borders between the layers of the wall.
    pub cuts: Vec<f64>,
    /// Where both faces run.
    pub pieces: Vec<(f64, f64)>,
    /// The drawing shows by a hatch that it is solid.
    pub hatched: bool,
    /// Faces of its pieces that are drawn a little aside, and borders inside some of them.
    pub near: Vec<f64>,
}

impl Band {
    pub fn thickness(&self) -> f64 {
        self.offs.1 - self.offs.0
    }
}

/// A stretch of a line that has two neighbours with equal right.
pub struct Ambiguous {
    pub dir: usize,
    pub off: f64,
    pub t: (f64, f64),
}

/// Equally spaced lines, which are no walls.
pub struct Steps {
    pub dir: usize,
    pub offs: Vec<f64>,
    pub t: (f64, f64),
}

/// Lines that stand close enough to be faces of one another, in order of offset.
struct Chain {
    lines: Vec<usize>,
    /// Whether it is hatched between a line and the next one.
    solid: Vec<bool>,
}

struct Station {
    t: (f64, f64),
    chains: Vec<Chain>,
    steps: Vec<Vec<usize>>,
}

fn stations(drawing: &Drawing, dir: usize, limits: &Limits) -> Vec<Station> {
    let (axis, lines) = (drawing.dirs[dir], &drawing.lines[dir]);
    let mut cuts: Vec<f64> = lines.iter().flat_map(|l| l.faces.iter().flat_map(|p| [p.0, p.1])).collect();
    cuts.sort_by(f64::total_cmp);
    cuts.dedup_by(|a, b| (*a - *b).abs() <= EPS);
    let off = |i: usize| lines[i].off;
    cuts.windows(2)
        .map(|w| {
            let middle = (w[0] + w[1]) / 2.0;
            let mut here: Vec<usize> = (0..lines.len()).filter(|&i| lines[i].faces.iter().any(|p| p.0 < middle && p.1 > middle)).collect();
            // A strip too thin for a wall and hatched like the body beside it is a part of that body, as a niche filled up is.
            let how = |a: usize, b: usize| drawing.hatched(axis.point(middle, (off(a) + off(b)) / 2.0));
            let mut k = 1;
            while k + 1 < here.len() {
                let (a, b, c) = (here[k - 1], here[k], here[k + 1]);
                let thin = (off(b) - off(a)).min(off(c) - off(b)) < limits.min_mm - EPS && off(c) - off(a) <= limits.max_mm + EPS;
                if thin && how(a, b).is_some() && how(a, b) == how(b, c) {
                    here.remove(k);
                } else {
                    k += 1;
                }
            }
            let gaps: Vec<f64> = here.windows(2).map(|w| off(w[1]) - off(w[0])).collect();
            let fits: Vec<bool> = gaps.iter().map(|gap| *gap >= limits.min_mm - EPS && *gap <= limits.max_mm + EPS).collect();
            let hatched: Vec<bool> = here.windows(2).map(|w| how(w[0], w[1]).is_some()).collect();
            // Plaster, glue and air are too thin for walls: such a strip along a hatched body is a layer of it.
            let is_layer = |k: usize| {
                let beside = [k.checked_sub(1), Some(k + 1)].into_iter().flatten().any(|j| hatched.get(j) == Some(&true) && fits[j]);
                let runs = [k, k + 1].map(|j| lines[here[j]].faces.iter().map(|p| p.1 - p.0).sum::<f64>());
                beside && gaps[k] < limits.min_mm - EPS && gaps[k] >= LEAST_LAYER_MM && (hatched[k] || runs[0].min(runs[1]) >= COVERS * runs[0].max(runs[1]))
            };
            let layer: Vec<bool> = (0..gaps.len()).map(is_layer).collect();
            let mut station = Station { t: (w[0], w[1]), chains: Vec::new(), steps: Vec::new() };
            let mut from = 0;
            for k in 0..here.len() {
                if k + 1 < here.len() && (fits[k] || layer[k]) {
                    continue;
                }
                if k > from {
                    let solid = (from..k).map(|j| hatched[j] || layer[j]).collect();
                    station.add(Chain { solid, lines: here[from..=k].to_vec() }, lines);
                }
                from = k + 1;
            }
            station
        })
        .collect()
}

impl Station {
    /// Of equally spaced lines only the first and the last may be faces of what stands beside them.
    fn add(&mut self, Chain { lines, solid }: Chain, all: &[FaceLine]) {
        let gap = |k: usize| all[lines[k + 1]].off - all[lines[k]].off;
        let last = lines.len() - 1;
        let mut parts = Vec::new();
        let (mut from, mut k) = (0, 0);
        while k < last {
            let mut end = k;
            while end < last && !solid[end] && (gap(end) - gap(k)).abs() <= EVEN_MM {
                end += 1;
            }
            if end - k + 1 >= STEPS {
                parts.push((from, k));
                self.steps.push(lines[k..=end].to_vec());
                (from, k) = (end, end);
            } else {
                k += 1;
            }
        }
        parts.push((from, last));
        let long = parts.into_iter().filter(|(a, b)| b > a);
        self.chains.extend(long.map(|(a, b)| Chain { lines: lines[a..=b].to_vec(), solid: solid[a..b].to_vec() }));
    }
}

type Pairs = BTreeSet<(usize, usize)>;
/// Accepted pairs of each station and the chains left unsettled there.
type Paired = (Vec<Pairs>, Vec<Vec<Vec<usize>>>);

/// A hatch settles what is solid, and then the windows do: they stand between the faces of a wall and not beside it, where
/// the edge of a slab may run. Without them an even chain splits into pairs in one way only, and an odd one is settled
/// only by pairs already accepted right next to it.
fn pair(stations: &[Station], lines: &[FaceLine], windows: &[(f64, (f64, f64))]) -> Paired {
    let mut accepted: Vec<Pairs> = vec![BTreeSet::new(); stations.len()];
    let mut open: Vec<Vec<Vec<usize>>> = vec![Vec::new(); stations.len()];
    // How much of the station is glazed between a line and the next one.
    let glazed = |t: (f64, f64), a: usize, b: usize| {
        let within = windows.iter().filter(|(off, _)| *off > lines[a].off + 1.0 && *off < lines[b].off - 1.0);
        let parts = within.map(|(_, w)| (w.0.max(t.0), w.1.min(t.1))).filter(|(from, to)| to > from).collect();
        union(parts).iter().map(|(from, to)| to - from).sum::<f64>() / (t.1 - t.0)
    };
    let by_windows = |t: (f64, f64), chain: &[usize]| {
        if chain.len() < 3 || windows.is_empty() {
            return None;
        }
        let shares: Vec<f64> = chain.windows(2).map(|w| glazed(t, w[0], w[1])).collect();
        let best = (0..shares.len()).max_by(|&a, &b| shares[a].total_cmp(&shares[b]))?;
        (shares[best] >= GLAZED && shares.iter().enumerate().all(|(k, v)| k == best || *v <= BARE)).then_some(best)
    };
    let settle = |chain: &[usize], accepted: &mut Pairs, open: &mut Vec<Vec<usize>>| match chain.len() {
        0 | 1 => {}
        n if n % 2 == 0 => accepted.extend(chain.chunks(2).map(|c| (c[0], c[1]))),
        _ => open.push(chain.to_vec()),
    };
    for (s, station) in stations.iter().enumerate() {
        for Chain { lines, solid } in &station.chains {
            accepted[s].extend((0..solid.len()).filter(|&k| solid[k]).map(|k| (lines[k], lines[k + 1])));
            let taken = |k: usize| solid.get(k) == Some(&true) || k > 0 && solid[k - 1];
            let mut from = 0;
            for k in 0..=lines.len() {
                if k < lines.len() && !taken(k) {
                    continue;
                }
                let part = &lines[from..k];
                if let Some(face) = by_windows(station.t, part) {
                    accepted[s].insert((part[face], part[face + 1]));
                    settle(&part[..face], &mut accepted[s], &mut open[s]);
                    settle(&part[face + 2..], &mut accepted[s], &mut open[s]);
                } else {
                    settle(part, &mut accepted[s], &mut open[s]);
                }
                from = k + 1;
            }
        }
    }
    let mut changed = true;
    while changed {
        changed = false;
        for s in 0..stations.len() {
            let beside: Pairs = [s.checked_sub(1), Some(s + 1)].into_iter().flatten().filter_map(|k| accepted.get(k)).flatten().copied().collect();
            let mut rest = Vec::new();
            for chain in std::mem::take(&mut open[s]) {
                let known = (0..chain.len() - 1).find(|&k| beside.contains(&(chain[k], chain[k + 1])));
                let Some(k) = known else {
                    rest.push(chain);
                    continue;
                };
                accepted[s].insert((chain[k], chain[k + 1]));
                changed = true;
                for part in [&chain[..k], &chain[k + 2..]] {
                    settle(part, &mut accepted[s], &mut rest);
                }
            }
            open[s] = rest;
        }
    }
    (accepted, open)
}

/// How the bodies of each station are hatched.
type Hatches<'a> = Vec<BTreeMap<(usize, usize), &'a Hatched>>;

fn hatches<'a>(drawing: &'a Drawing, dir: usize, stations: &[Station], accepted: &[Pairs]) -> Hatches<'a> {
    let (axis, lines) = (drawing.dirs[dir], &drawing.lines[dir]);
    let at = |t: (f64, f64), (a, b): (usize, usize)| drawing.hatched(axis.point((t.0 + t.1) / 2.0, (lines[a].off + lines[b].off) / 2.0));
    stations.iter().zip(accepted).map(|(s, pairs)| pairs.iter().filter_map(|&p| Some((p, at(s.t, p)?))).collect()).collect()
}

/// Partitions are hatched in some way of their own, layers of a wall are hardly ever met alone: a kind of hatch that stands
/// alone along such a share of its length belongs to walls.
const ALONE: f64 = 0.3;
/// Two such bodies side by side are layers of one wall when they go together along so much of the longer one.
const TOGETHER: f64 = 0.7;

fn kinds_of_walls<'a>(ways: &[(&[Station], &Hatches<'a>)]) -> BTreeSet<&'a Hatched> {
    let mut lengths: BTreeMap<&Hatched, (f64, f64)> = BTreeMap::new();
    for (stations, hatches) in ways {
        for (station, here) in stations.iter().zip(*hatches) {
            for (&(a, b), &how) in here {
                let beside = here.iter().any(|(&(c, d), &other)| (d == a || c == b) && other != how);
                let (alone, all) = lengths.entry(how).or_default();
                let long = station.t.1 - station.t.0;
                *all += long;
                *alone += if beside { 0.0 } else { long };
            }
        }
    }
    lengths.into_iter().filter(|(_, (alone, all))| *alone >= ALONE * all).map(|(how, _)| how).collect()
}

/// The lines of two bodies that share one: the line of the first, the common one and that of the second.
type Shared = (usize, usize, usize);

/// How long each thing goes on without a break, at every station where it is. A few millimetres are no break.
fn unbroken<K: Ord + Copy>(stations: &[Station], here: &[Vec<K>]) -> Vec<BTreeMap<K, f64>> {
    let mut lengths: Vec<f64> = Vec::new();
    // The run that each thing is in and where it ends so far.
    let mut last: BTreeMap<K, (usize, f64)> = BTreeMap::new();
    let mut runs: Vec<Vec<(K, usize)>> = Vec::new();
    for (Station { t: (from, to), .. }, here) in stations.iter().zip(here) {
        let mut now = Vec::new();
        for &k in here {
            let run = last.get(&k).filter(|(_, end)| from - end <= SLOP_MM).map_or(lengths.len(), |(run, _)| *run);
            if run == lengths.len() {
                lengths.push(0.0);
            }
            lengths[run] += to - from;
            last.insert(k, (run, *to));
            now.push((k, run));
        }
        runs.push(now);
    }
    runs.into_iter().map(|here| here.into_iter().map(|(k, run)| (k, lengths[run])).collect()).collect()
}

/// Bodies that share a line and still are different walls, as a lining or a pilaster along a part of a wall is, at each
/// station. Of two bodies hatched alike one is a pilaster when the other goes on without it there; when somewhere both
/// are drawn as one, they are halves of a wall. A body goes on where a column stands in its place: `by_column` tells that of
/// a station and two lines.
fn apart(stations: &[Station], hatches: &Hatches, of_walls: &BTreeSet<&Hatched>, by_column: &dyn Fn(usize, (usize, usize)) -> bool) -> Vec<BTreeSet<Shared>> {
    let mut runs: BTreeMap<(usize, usize), f64> = BTreeMap::new();
    let mut common: BTreeMap<Shared, f64> = BTreeMap::new();
    let mut shared: Vec<Vec<Shared>> = Vec::new();
    for (station, here) in stations.iter().zip(hatches) {
        let long = station.t.1 - station.t.0;
        let mut both = Vec::new();
        for (&(a, b), &how) in here {
            *runs.entry((a, b)).or_default() += long;
            for (&(_, c), &other) in here.range((b, 0)..(b + 1, 0)) {
                if of_walls.contains(how) && of_walls.contains(other) {
                    *common.entry((a, b, c)).or_default() += long;
                    both.push((a, b, c));
                }
            }
        }
        shared.push(both);
    }
    let known: BTreeSet<Shared> = shared.iter().flatten().copied().collect();
    let mut pairs: Vec<BTreeSet<(usize, usize)>> = hatches.iter().map(|h| h.keys().copied().collect()).collect();
    let mut both = shared.clone();
    for (s, here) in hatches.iter().enumerate() {
        for &(a, b, c) in known.iter().filter(|k| !shared[s].contains(k)) {
            let drawn = [(a, b), (b, c)].map(|p| here.contains_key(&p));
            if drawn != [false, false] && (drawn[0] || by_column(s, (a, b))) && (drawn[1] || by_column(s, (b, c))) {
                pairs[s].extend([(a, b), (b, c)]);
                both[s].push((a, b, c));
            }
        }
    }
    let pairs: Vec<Vec<(usize, usize)>> = pairs.into_iter().map(|p| p.into_iter().collect()).collect();
    let (one, two) = (unbroken(stations, &pairs), unbroken(stations, &both));
    let is_apart = |s: usize, (a, b, c): Shared| {
        if hatches[s][&(a, b)] == hatches[s][&(b, c)] {
            !runs.contains_key(&(a, c)) && two[s][&(a, b, c)] < TOGETHER * one[s][&(a, b)].max(one[s][&(b, c)])
        } else {
            common[&(a, b, c)] < TOGETHER * runs[&(a, b)].max(runs[&(b, c)])
        }
    };
    shared.iter().enumerate().map(|(s, both)| both.iter().copied().filter(|&key| is_apart(s, key)).collect()).collect()
}

/// Whether a line between two bodies parts layers of a wall. A fill is no hatch: it does not say what the body is made of.
fn is_seam(a: Option<&Hatched>, b: Option<&Hatched>) -> bool {
    a != b || a.is_some_and(|how| how.pattern == "SOLID")
}

/// Walls of each station as lists of their faces: layers of one wall share a line.
fn layered(drawing: &Drawing, dir: usize, stations: &[Station], accepted: &[Pairs], apart: &[BTreeSet<Shared>]) -> Vec<Vec<Vec<usize>>> {
    let (axis, lines) = (drawing.dirs[dir], &drawing.lines[dir]);
    let mut out: Vec<Vec<Vec<usize>>> = Vec::new();
    for (pairs, apart) in accepted.iter().zip(apart) {
        let mut walls: Vec<Vec<usize>> = Vec::new();
        for &(a, b) in pairs {
            match walls.iter_mut().find(|w| w.last() == Some(&a) && !apart.contains(&(w[w.len() - 2], a, b))) {
                Some(wall) => wall.push(b),
                None => walls.push(vec![a, b]),
            }
        }
        out.push(walls);
    }
    let how = |s: usize, wall: &[usize]| -> Vec<Option<&Hatched>> {
        let middle = (stations[s].t.0 + stations[s].t.1) / 2.0;
        wall.windows(2).map(|w| drawing.hatched(axis.point(middle, (lines[w[0]].off + lines[w[1]].off) / 2.0))).collect()
    };
    // At a corner or beside an opening one layer goes a little further than the others: it is still the same wall. When it
    // goes on for longer than the wall is thick, the others end there. What is hatched alike is one body and no layers: it
    // is thinner where a part of it ends.
    let thick = |w: &[usize]| lines[w[w.len() - 1]].off - lines[w[0]].off;
    let part = |x: &[usize], y: &[usize]| y.len() > x.len() && y.windows(x.len()).any(|w| w == x);
    for back in [false, true] {
        let order: Vec<usize> = if back { (0..out.len()).rev().collect() } else { (0..out.len()).collect() };
        for k in 1..order.len() {
            let (before, next) = (order[k - 1], order[k]);
            let whole: Vec<Vec<usize>> = out[before].iter().filter(|y| out[next].iter().any(|x| part(x, y))).cloned().collect();
            for whole in whole {
                let layers = how(before, &whole);
                let goes_on = |x: &Vec<usize>| {
                    let Some(first) = whole.windows(x.len()).position(|w| w == x).filter(|_| part(x, &whole)) else { return false };
                    let real = |border: usize| layers[border - 1].is_none() || is_seam(layers[border - 1], layers[border]);
                    let last = first + x.len() - 1;
                    (first == 0 || real(first)) && (last == whole.len() - 1 || real(last))
                };
                let mut rest = Vec::new();
                let mut long = 0.0;
                for &s in order[k..].iter().take_while(|&&s| out[s].iter().any(goes_on)) {
                    rest.push(s);
                    long += stations[s].t.1 - stations[s].t.0;
                    if long > thick(&whole) + EPS {
                        rest.clear();
                        break;
                    }
                }
                for s in rest {
                    let thinner = out[s].iter().map(goes_on).collect::<Vec<_>>();
                    out[s].iter_mut().zip(thinner).filter(|(_, thinner)| *thinner).for_each(|(wall, _)| wall.clone_from(&whole));
                }
            }
        }
    }
    // A border between two bodies hatched alike is no border between layers. Which ones are, by the lines of the wall. Bodies
    // that are filled are layers unless somewhere the whole is drawn without the line between them.
    let undivided: BTreeSet<Vec<usize>> = out.iter().flatten().cloned().collect();
    let mut borders: BTreeMap<Vec<usize>, BTreeMap<usize, bool>> = BTreeMap::new();
    for (s, walls) in out.iter().enumerate() {
        for wall in walls.iter().filter(|w| w.len() > 2) {
            let how = how(s, wall);
            for (k, pair) in how.windows(2).enumerate().filter(|(_, p)| p[0].is_some() && p[1].is_some()) {
                let without = || wall.iter().copied().filter(|line| *line != wall[k + 1]).collect::<Vec<usize>>();
                *borders.entry(wall.clone()).or_default().entry(wall[k + 1]).or_default() |= pair[0] != pair[1] || is_seam(pair[0], pair[1]) && !undivided.contains(&without());
            }
        }
    }
    for wall in out.iter_mut().flatten() {
        if let Some(known) = borders.get(wall) {
            wall.retain(|line| known.get(line) != Some(&false));
        }
    }
    out
}

/// A stretch where two lines are the faces of one body.
struct Body {
    dir: usize,
    pair: (usize, usize),
    offs: (f64, f64),
    run: (f64, f64),
    /// Its length together with its continuations past openings.
    whole: f64,
}

fn bodies(drawing: &Drawing, dir: usize, stations: &[Station], accepted: &[Pairs]) -> Vec<Body> {
    let mut runs: BTreeMap<(usize, usize), Vec<(f64, f64)>> = BTreeMap::new();
    for (station, pairs) in stations.iter().zip(accepted) {
        for &pair in pairs {
            runs.entry(pair).or_default().push(station.t);
        }
    }
    let mut out = Vec::new();
    for (pair, runs) in runs {
        let offs = (drawing.lines[dir][pair.0].off, drawing.lines[dir][pair.1].off);
        for one in union(runs).chunk_by(|a, b| b.0 - a.1 <= WIDE_GAP_MM) {
            let whole = one.iter().map(|p| p.1 - p.0).sum();
            out.extend(one.iter().map(|&run| Body { dir, pair, offs, run, whole }));
        }
    }
    out
}

/// Whether the body is only the end of a longer one that goes another way: it lies whole within it.
fn is_end(drawing: &Drawing, body: &Body, bodies: &[Body]) -> bool {
    let axis = drawing.dirs[body.dir];
    let corners = [(body.run.0, body.offs.0), (body.run.0, body.offs.1), (body.run.1, body.offs.0), (body.run.1, body.offs.1)];
    let corners = corners.map(|(t, off)| axis.point(t, off));
    bodies.iter().filter(|b| b.dir != body.dir && b.whole > body.whole + EPS).any(|b| {
        let axis = drawing.dirs[b.dir];
        let within = |v: f64, range: (f64, f64)| v >= range.0 - EPS && v <= range.1 + EPS;
        corners.iter().all(|&p| within(axis.t(p), b.run) && within(axis.off(p), b.offs))
    })
}

/// Whether the body only stands at the side of a much longer one, as a pilaster or a column does. A layer of a wall goes on
/// beyond the opening as far as the layer beside it.
fn is_beside(body: &Body, bodies: &[Body]) -> bool {
    let long = body.run.1 - body.run.0;
    let beside = |b: &&Body| b.dir == body.dir && (b.pair.1 == body.pair.0 || b.pair.0 == body.pair.1);
    let longer = |b: &Body| b.run.1 - b.run.0 >= long * MUCH_LONGER && b.whole >= body.whole * MUCH_LONGER;
    bodies.iter().filter(beside).any(|b| b.run.0 <= body.run.0 + EPS && b.run.1 >= body.run.1 - EPS && longer(b))
}

/// What parallel lines turned out to be.
pub struct Found {
    pub bands: Vec<Band>,
    /// Hatched bodies never longer than they are thick: piers, or parts of something else.
    pub short: Vec<Band>,
    pub ambiguous: Vec<Ambiguous>,
    pub steps: Vec<Steps>,
}

pub fn bands(drawing: &Drawing, limits: &Limits, posts: &[Post], windows: Along) -> Found {
    let mut bands: Vec<Band> = Vec::new();
    let mut ambiguous = Vec::new();
    let mut steps: Vec<Steps> = Vec::new();
    let mut ways = Vec::new();
    let mut all = Vec::new();
    for (dir, lines) in drawing.lines.iter().enumerate() {
        let stations = stations(drawing, dir, limits);
        let (accepted, open) = pair(&stations, lines, &windows(&drawing.dirs[dir]));
        for (station, chains) in stations.iter().zip(&open) {
            for &i in chains.iter().flatten() {
                ambiguous.push(Ambiguous { dir, off: lines[i].off, t: station.t });
            }
        }
        for station in &stations {
            for run in &station.steps {
                let offs: Vec<f64> = run.iter().map(|&i| lines[i].off).collect();
                let known = steps.iter_mut().find(|s| s.dir == dir && station.t.0 <= s.t.1 + EPS && offs.iter().any(|o| s.offs.contains(o)));
                match known {
                    Some(known) => {
                        known.t.1 = station.t.1;
                        known.offs.extend(offs);
                        known.offs.sort_by(f64::total_cmp);
                        known.offs.dedup();
                    }
                    None => steps.push(Steps { dir, offs, t: station.t }),
                }
            }
        }
        all.extend(bodies(drawing, dir, &stations, &accepted));
        ways.push((stations, accepted));
    }
    // A layer never longer than it is thick is a pair of jambs.
    let long = |b: &Body| b.run.1 - b.run.0 >= b.offs.1 - b.offs.0 - EPS;
    let lasting: BTreeSet<(usize, usize, usize)> = all.iter().filter(|b| long(b)).map(|b| (b.dir, b.pair.0, b.pair.1)).collect();
    let short = |b: &Body| b.run.1 - b.run.0 <= limits.max_mm + EPS;
    let is_lasting = |b: &Body| lasting.contains(&(b.dir, b.pair.0, b.pair.1));
    let is_solid = |b: &Body| drawing.hatched(drawing.dirs[b.dir].point((b.run.0 + b.run.1) / 2.0, (b.offs.0 + b.offs.1) / 2.0)).is_some();
    let stub = |b: &Body| Band { dir: b.dir, offs: b.offs, cuts: Vec::new(), pieces: vec![b.run], hatched: true, near: Vec::new() };
    let mut stubs: Vec<Band> = all.iter().filter(|b| !is_lasting(b) && is_solid(b)).map(stub).collect();
    let other = |b: &&Body| !is_lasting(b) || short(b) && (is_end(drawing, b, &all) || is_beside(b, &all));
    for b in all.iter().filter(other) {
        let (stations, accepted) = &mut ways[b.dir];
        for (_, pairs) in stations.iter().zip(accepted).filter(|(s, _)| s.t.0 >= b.run.0 - EPS && s.t.1 <= b.run.1 + EPS) {
            pairs.remove(&b.pair);
        }
    }
    let hatched: Vec<Hatches> = ways.iter().enumerate().map(|(dir, (stations, accepted))| hatches(drawing, dir, stations, accepted)).collect();
    let of_walls = kinds_of_walls(&ways.iter().zip(&hatched).map(|((stations, _), here)| (stations.as_slice(), here)).collect::<Vec<_>>());
    for (dir, (stations, accepted)) in ways.into_iter().enumerate() {
        let lines = &drawing.lines[dir];
        let first = bands.len();
        let by_column = |s: usize, (a, b): (usize, usize)| {
            let middle = (stations[s].t.0 + stations[s].t.1) / 2.0;
            posts.iter().filter_map(|p| p.takes(&drawing.dirs[dir], (lines[a].off, lines[b].off))).any(|t| t.0 < middle && middle < t.1)
        };
        let apart = apart(&stations, &hatched[dir], &of_walls, &by_column);
        for (station, walls) in stations.iter().zip(layered(drawing, dir, &stations, &accepted, &apart)) {
            for wall in walls {
                let faces: Vec<f64> = wall.iter().map(|&i| lines[i].off).collect();
                let (offs, cuts) = ((faces[0], faces[faces.len() - 1]), &faces[1..faces.len() - 1]);
                let middle = (station.t.0 + station.t.1) / 2.0;
                let hatched = faces.windows(2).any(|w| drawing.hatched(drawing.dirs[dir].point(middle, (w[0] + w[1]) / 2.0)).is_some());
                let same = |band: &&mut Band| {
                    let close = |a: f64, b: f64| (a - b).abs() <= EPS;
                    close(band.offs.0, offs.0) && close(band.offs.1, offs.1) && band.cuts.len() == cuts.len() && band.cuts.iter().zip(cuts).all(|(a, b)| close(*a, *b))
                };
                match bands[first..].iter_mut().find(same) {
                    Some(band) => {
                        band.pieces.push(station.t);
                        band.hatched |= hatched;
                    }
                    None => bands.push(Band { dir, offs, cuts: cuts.to_vec(), pieces: vec![station.t], hatched, near: Vec::new() }),
                }
            }
        }
    }
    for band in &mut bands {
        band.pieces = union(std::mem::take(&mut band.pieces));
    }
    // Something never longer than it is thick is not a wall either.
    let (bands, thick): (Vec<Band>, Vec<Band>) = straight(drawing, bands).into_iter().partition(|b| b.pieces.iter().any(|p| p.1 - p.0 >= b.thickness() - EPS));
    stubs.extend(thick.into_iter().filter(|b| b.hatched));
    Found { bands, short: stubs, ambiguous, steps }
}

/// Pieces that go on one another a few millimetres aside are one wall by the faces of the longest of them.
fn straight(drawing: &Drawing, mut bands: Vec<Band>) -> Vec<Band> {
    let long = |b: &Band| b.pieces.iter().map(|p| p.1 - p.0).sum::<f64>();
    let close = |a: f64, b: f64| (a - b).abs() <= SLOP_MM;
    let how = |b: &Band, piece: &(f64, f64)| -> Vec<Option<&Hatched>> {
        let faces: Vec<f64> = [b.offs.0].into_iter().chain(b.cuts.iter().copied()).chain([b.offs.1]).collect();
        faces.windows(2).map(|w| drawing.hatched(drawing.dirs[b.dir].point((piece.0 + piece.1) / 2.0, (w[0] + w[1]) / 2.0))).collect()
    };
    bands.sort_by(|a, b| a.dir.cmp(&b.dir).then(long(b).total_cmp(&long(a))));
    let mut out: Vec<Band> = Vec::new();
    for mut band in bands {
        let mut apart: Vec<(f64, f64)> = Vec::new();
        for near in band.pieces.chunk_by(|a, b| b.0 - a.1 <= WIDE_GAP_MM) {
            let goes_on = |other: &&mut Band| {
                let alike = other.dir == band.dir && close(other.offs.0, band.offs.0) && close(other.offs.1, band.offs.1);
                let layers = || other.cuts.len() == band.cuts.len() && other.cuts.iter().zip(&band.cuts).all(|(a, b)| close(*a, *b));
                let away = |p: &(f64, f64)| other.pieces.iter().map(|q| (p.0 - q.1).max(q.0 - p.1)).fold(f64::MAX, f64::min);
                let beside = || near.iter().all(|p| away(p) >= -EPS) && near.iter().any(|p| away(p) <= WIDE_GAP_MM);
                let same = || how(other, &other.pieces[0]).iter().zip(how(&band, &near[0])).all(|(a, b)| a.is_none() || b.is_none() || *a == b);
                alike && layers() && beside() && same()
            };
            match out.iter_mut().find(goes_on) {
                Some(other) => {
                    other.pieces.extend(near);
                    other.pieces = union(std::mem::take(&mut other.pieces));
                    other.hatched |= band.hatched;
                    other.near.extend([band.offs.0, band.offs.1].into_iter().chain(band.cuts.iter().copied()));
                }
                None => apart.extend(near),
            }
        }
        band.pieces = apart;
        if !band.pieces.is_empty() {
            out.push(band);
        }
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_few_millimetres_are_no_break() {
        let stations: Vec<Station> = [(0.0, 100.0), (100.0, 105.0), (105.0, 300.0), (300.0, 400.0), (400.0, 450.0)].map(|t| Station { t, chains: Vec::new(), steps: Vec::new() }).into();
        let got = unbroken(&stations, &[vec!['a', 'b'], vec!['b'], vec!['a'], vec![], vec!['a']]);
        assert_eq!(got[0], BTreeMap::from([('a', 295.0), ('b', 105.0)]));
        assert_eq!((got[2][&'a'], got[4][&'a']), (295.0, 50.0), "each run by itself");
    }
}
