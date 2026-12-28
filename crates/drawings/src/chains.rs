//! What dimensions say together: chains against the size over them, the steps of the axes, the unit of the drawing.

use serde::Serialize;

use crate::axes::Axis;
use crate::dimensions::value;
use crate::objects::Dimension;
use crate::round;
use crate::walls::{cross, dot};

/// The line of a dimension: a point on it and its unit vector.
#[derive(Clone, Copy, Debug)]
pub struct Span {
    pub through: [f64; 2],
    pub along: [f64; 2],
}

/// Two neighbouring axes.
#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Step {
    pub from: String,
    pub to: String,
    /// As it is drawn.
    pub mm: f64,
    /// The number on the dimension between them.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub written: Option<String>,
}

/// Dimensions one after another on one line and the size over all of them.
#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Chain {
    pub from_mm: [f64; 2],
    pub to_mm: [f64; 2],
    pub sizes: Vec<String>,
    /// The sum of the numbers, in the units they are written in.
    pub sum: f64,
    /// The number over the whole chain.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub overall: Option<String>,
}

/// The unit that the numbers on the dimensions prove.
#[derive(Clone, Copy, Debug, PartialEq, Serialize)]
pub struct Proved {
    pub mm_per_unit: f64,
    /// So many dimensions agree with it, out of so many.
    pub agree: usize,
    pub of: usize,
}

/// Points closer than this are one; in a drawing of small sizes, such a share of a usual size.
const SAME_MM: f64 = 2.0;
const SAME: f64 = 0.002;
/// Lines of one direction.
const PARALLEL: f64 = 0.001;
/// Neighbouring axes of one plan are not further apart, and they go beside one another for such a share of their length.
const FAR_MM: f64 = 60_000.0;
const BESIDE: f64 = 0.5;

/// A dimension along its own line.
struct Laid<'a> {
    of: &'a Dimension,
    u: [f64; 2],
    off: f64,
    t: (f64, f64),
}

fn loose(dimensions: &[(String, Dimension)]) -> f64 {
    let mut sizes: Vec<f64> = dimensions.iter().map(|d| d.1.measured_mm).collect();
    sizes.sort_by(f64::total_cmp);
    sizes.get(sizes.len() / 2).map_or(SAME_MM, |middle| (middle * SAME).clamp(0.01, SAME_MM))
}

/// Along a direction that goes to the right or upwards.
fn laid<'a>(dimensions: &'a [(String, Dimension)], spans: &[Option<Span>]) -> Vec<Laid<'a>> {
    let one = |((_, d), span): (&'a (String, Dimension), &Option<Span>)| {
        let span = (*span)?;
        let back = span.along[0] < -PARALLEL || span.along[0].abs() <= PARALLEL && span.along[1] < 0.0;
        let u = if back { span.along.map(|v| -v) } else { span.along };
        let (a, b) = (dot(d.from_mm, u), dot(d.to_mm, u));
        Some(Laid { of: d, u, off: cross(u, span.through), t: (a.min(b), a.max(b)) })
    };
    dimensions.iter().zip(spans).filter_map(one).filter(|l| l.t.1 > l.t.0).collect()
}

fn parallel(a: [f64; 2], b: [f64; 2]) -> bool {
    cross(a, b).abs() < PARALLEL
}

/// Chains of two and more dimensions.
pub fn find(dimensions: &[(String, Dimension)], spans: &[Option<Span>]) -> Vec<Chain> {
    let same = loose(dimensions);
    let mut all = laid(dimensions, spans);
    all.retain(|l| l.t.1 - l.t.0 > same);
    all.sort_by(|a, b| (a.u[1].total_cmp(&b.u[1])).then(a.off.total_cmp(&b.off)).then(a.t.0.total_cmp(&b.t.0)));
    let mut used = vec![false; all.len()];
    let mut out = Vec::new();
    for first in 0..all.len() {
        if used[first] {
            continue;
        }
        let mut chain = vec![first];
        used[first] = true;
        // The next one begins where the last one ends, on the same line.
        while let Some(next) = {
            let last = &all[chain[chain.len() - 1]];
            (0..all.len()).find(|&i| !used[i] && parallel(all[i].u, last.u) && (all[i].off - last.off).abs() <= same && (all[i].t.0 - last.t.1).abs() <= same)
        } {
            used[next] = true;
            chain.push(next);
        }
        if chain.len() < 2 {
            continue;
        }
        let (start, end) = (&all[chain[0]], &all[chain[chain.len() - 1]]);
        let whole = |l: &&Laid| parallel(l.u, start.u) && (l.t.0 - start.t.0).abs() <= same && (l.t.1 - end.t.1).abs() <= same;
        let overall = all.iter().enumerate().filter(|(i, l)| !chain.contains(i) && whole(l)).min_by(|a, b| (a.1.off - start.off).abs().total_cmp(&(b.1.off - start.off).abs()));
        let numbers: Option<Vec<f64>> = chain.iter().map(|&i| value(&all[i].of.written).map(|n| n.0)).collect();
        let Some(numbers) = numbers else { continue };
        let at = |t: f64| [start.u[0] * t - start.u[1] * start.off, start.u[1] * t + start.u[0] * start.off].map(round);
        out.push(Chain {
            from_mm: at(start.t.0),
            to_mm: at(end.t.1),
            sizes: chain.iter().map(|&i| all[i].of.written.clone()).collect(),
            sum: round(numbers.iter().sum()),
            overall: overall.map(|(_, l)| l.of.written.clone()).filter(|w| value(w).is_some()),
        });
    }
    out
}

impl Chain {
    /// The sum of the chain is not the number over it, more than rounding explains.
    pub fn is_broken(&self) -> bool {
        let Some((overall, step)) = self.overall.as_deref().and_then(value) else { return false };
        let least = self.sizes.iter().filter_map(|s| value(s)).map(|n| n.1).fold(step, f64::min);
        (self.sum - overall).abs() > least * (self.sizes.len() + 1) as f64 / 2.0 + 1e-6
    }

    pub fn told(&self) -> String {
        format!("the chain of dimensions {} = {}, but the overall dimension above it is {}: the user decides which number is right", self.sizes.join(" + "), self.sum, self.overall.as_deref().unwrap_or_default())
    }
}

/// Whether two names stand next to one another in the row of the names: 1 and 2, B and C. The last axis of one drawing and
/// the first one of the drawing beside it do not.
fn follow(a: &str, b: &str, axes: &[Axis]) -> bool {
    let key = |name: &str| {
        let digits: String = name.chars().take_while(char::is_ascii_digit).collect();
        // Longer names of letters follow the alphabet: Z, then AA.
        (digits.is_empty(), digits.parse::<u32>().unwrap_or(0), if digits.is_empty() { name.chars().count() } else { 0 }, name[digits.len()..].to_owned())
    };
    let (a, b) = (key(a), key(b));
    let (low, high) = if a < b { (&a, &b) } else { (&b, &a) };
    a != b && a.0 == b.0 && !axes.iter().map(|x| key(&x.name)).any(|k| *low < k && k < *high)
}

/// Distances between neighbouring axes of each plan, with the numbers written between them.
pub fn steps(axes: &[Axis], dimensions: &[(String, Dimension)], spans: &[Option<Span>]) -> Vec<Step> {
    struct Line<'a> {
        axis: &'a Axis,
        u: [f64; 2],
        off: f64,
        t: (f64, f64),
    }
    let mut lines: Vec<Line> = Vec::new();
    for axis in axes {
        let d = [axis.to_mm[0] - axis.from_mm[0], axis.to_mm[1] - axis.from_mm[1]];
        let long = d[0].hypot(d[1]);
        if long <= SAME_MM {
            continue;
        }
        let back = d[1] < -PARALLEL * long || d[1].abs() <= PARALLEL * long && d[0] < 0.0;
        let u = d.map(|v| if back { -v / long } else { v / long });
        let (a, b) = (dot(axis.from_mm, u), dot(axis.to_mm, u));
        lines.push(Line { axis, u, off: cross(u, axis.from_mm), t: (a.min(b), a.max(b)) });
    }
    let laid = laid(dimensions, spans);
    let mut out: Vec<(bool, f64, Step)> = Vec::new();
    for a in &lines {
        // The nearest one beside it, on the same plan.
        let common = |b: &Line| a.t.1.min(b.t.1) - a.t.0.max(b.t.0);
        let beside = lines.iter().filter(|b| parallel(a.u, b.u) && b.off > a.off + SAME_MM && b.off - a.off <= FAR_MM && common(b) >= BESIDE * (a.t.1 - a.t.0).min(b.t.1 - b.t.0));
        let Some(b) = beside.min_by(|p, q| p.off.total_cmp(&q.off)).filter(|b| follow(&a.axis.name, &b.axis.name, axes)) else { continue };
        let mm = b.off - a.off;
        // Across the axes a dimension goes from one of them to the other.
        let between = laid.iter().find(|l| {
            let ends = [l.of.from_mm, l.of.to_mm].map(|p| cross(a.u, p));
            dot(l.u, a.u).abs() < PARALLEL && (ends[0].min(ends[1]) - a.off).abs() <= SAME_MM && (ends[0].max(ends[1]) - b.off).abs() <= SAME_MM
        });
        // From the left to the right and from the bottom to the top.
        let upright = a.u[1] > 0.5;
        let (from, to) = if upright { (b, a) } else { (a, b) };
        let step = Step { from: from.axis.name.clone(), to: to.axis.name.clone(), mm: round(mm), written: between.map(|l| l.of.written.clone()).filter(|w| !w.is_empty()) };
        match out.iter_mut().map(|s| &mut s.2).find(|s| s.from == step.from && s.to == step.to && (s.mm - step.mm).abs() <= SAME_MM) {
            Some(known) => known.written = known.written.take().or(step.written),
            None => out.push((!upright, if upright { -b.off } else { a.off }, step)),
        }
    }
    out.sort_by(|a, b| a.0.cmp(&b.0).then(a.1.total_cmp(&b.1)));
    out.into_iter().map(|s| s.2).collect()
}

impl Proved {
    /// None when the lengths were counted by the same unit.
    pub fn against(self, mm: f64) -> Option<Self> {
        ((self.mm_per_unit / mm - 1.0).abs() > 0.005).then_some(self)
    }

    pub fn told(&self, mm: f64) -> String {
        format!("by the dimensions the drawing unit is {} mm: {} of {} written dimensions say so, but the lengths were counted with {mm} mm. Set mm_per_unit = {}", self.mm_per_unit, self.agree, self.of, self.mm_per_unit)
    }
}

/// So many dimensions, and such a share of them, prove a unit.
const ENOUGH: usize = 3;
const MOSTLY: f64 = 0.7;

/// The unit by the numbers: every number is so many times the length in the units of the file. `mm` is the unit by which
/// the lengths were counted.
pub fn unit(dimensions: &[(String, Dimension)], mm: f64) -> Option<Proved> {
    let numbers: Vec<(f64, f64, bool)> = dimensions
        .iter()
        .filter_map(|(_, d)| {
            let (number, _) = value(&d.written).filter(|_| d.measured_mm > 0.0)?;
            Some((number, d.measured_mm / mm, d.written.contains(['.', ','])))
        })
        .collect();
    // With a comma the numbers are metres: `3,60`.
    let metres = numbers.iter().filter(|n| n.2).count() * 2 > numbers.len();
    let mut ratios: Vec<(f64, f64)> = numbers.iter().filter(|n| n.2 == metres).map(|(number, long, _)| (number * if metres { 1000.0 } else { 1.0 } / long, *number)).collect();
    ratios.sort_by(|a, b| a.0.total_cmp(&b.0));
    let middle = ratios.get(ratios.len() / 2)?.0;
    let same: Vec<&(f64, f64)> = ratios.iter().filter(|r| (r.0 / middle - 1.0).abs() < 0.005).collect();
    let mut different: Vec<f64> = same.iter().map(|r| r.1).collect();
    different.sort_by(f64::total_cmp);
    different.dedup();
    if different.len() < ENOUGH || (same.len() as f64) < MOSTLY * numbers.len() as f64 {
        return None;
    }
    // A unit is a round number or one of the known ones.
    let round_one = (0..=6).flat_map(|power| [1.0, 2.0, 2.5, 5.0].map(|k| k * 10_f64.powi(power - 3))).chain([25.4, 304.8]);
    let near = round_one.min_by(|a, b| (a / middle).ln().abs().total_cmp(&(b / middle).ln().abs())).filter(|unit| (unit / middle - 1.0).abs() < 0.005);
    Some(Proved { mm_per_unit: near.unwrap_or((middle * 1e4).round() / 1e4), agree: same.len(), of: numbers.len() })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn dimension(from: [f64; 2], to: [f64; 2], y: f64, written: &str) -> ((String, Dimension), Option<Span>) {
        let d = Dimension { from_mm: from, to_mm: to, at_mm: [(from[0] + to[0]) / 2.0, y], measured_mm: (to[0] - from[0]).abs(), written: written.into() };
        (("Dimensions".into(), d), Some(Span { through: [from[0], y], along: [1.0, 0.0] }))
    }

    fn split(all: Vec<((String, Dimension), Option<Span>)>) -> (Vec<(String, Dimension)>, Vec<Option<Span>>) {
        all.into_iter().unzip()
    }

    #[test]
    fn a_chain_is_checked_by_the_size_over_it() {
        let row = |last: &str, whole: &str| {
            split(vec![
                dimension([0.0, 0.0], [1200.0, 0.0], -500.0, "1200"),
                dimension([2700.0, 50.0], [1200.0, 0.0], -500.0, "1500"),
                dimension([2700.0, 0.0], [3600.0, 0.0], -500.0, last),
                dimension([0.0, 0.0], [3600.0, 0.0], -900.0, whole),
                // Another line and another place.
                dimension([3600.0, 0.0], [5000.0, 0.0], -900.0, "1400"),
            ])
        };
        let (all, spans) = row("900", "3600");
        let chains = find(&all, &spans);
        assert_eq!(chains.iter().map(|c| (c.sizes.len(), c.sum, c.overall.as_deref())).collect::<Vec<_>>(), [(2, 5000.0, None), (3, 3600.0, Some("3600"))]);
        assert_eq!((chains[1].from_mm, chains[1].to_mm), ([0.0, -500.0], [3600.0, -500.0]));
        assert!(!chains.iter().any(Chain::is_broken));
        let (all, spans) = row("950", "3600");
        let broken: Vec<String> = find(&all, &spans).iter().filter(|c| c.is_broken()).map(Chain::told).collect();
        assert_eq!(broken, ["the chain of dimensions 1200 + 1500 + 950 = 3650, but the overall dimension above it is 3600: the user decides which number is right"]);
        // Numbers rounded to ten may differ by a few tens together.
        let (all, spans) = row("900", "3610");
        assert!(!find(&all, &spans).iter().any(Chain::is_broken));
    }

    #[test]
    fn axes_have_steps_and_their_numbers() {
        let axis = |name: &str, x: f64| Axis { name: name.into(), from_mm: [x, -2000.0], to_mm: [x, 9000.0] };
        let level = |name: &str, y: f64| Axis { name: name.into(), from_mm: [-2000.0, y], to_mm: [12000.0, y] };
        let (all, spans) = split(vec![dimension([0.0, -1500.0], [3600.0, -1500.0], -1500.0, "3600")]);
        let axes = [axis("2", 3600.0), axis("1", 0.0), axis("3", 9600.0), level("A", 0.0), level("B", 6000.0)];
        let told: Vec<_> = steps(&axes, &all, &spans).into_iter().map(|s| (s.from, s.to, s.mm, s.written)).collect();
        let step = |from: &str, to: &str, mm: f64, written: Option<&str>| (from.to_owned(), to.to_owned(), mm, written.map(str::to_owned));
        assert_eq!(told, [step("1", "2", 3600.0, Some("3600")), step("2", "3", 6000.0, None), step("A", "B", 6000.0, None)]);
        // Another plan to the right of this one has its own axis 1.
        let beside = [axis("1", 0.0), axis("2", 3600.0), axis("3", 9600.0), axis("1", 20000.0), axis("2", 23600.0)];
        let told: Vec<_> = steps(&beside, &all, &spans).into_iter().map(|s| (s.from, s.to, s.mm)).collect();
        assert_eq!(told, [("1".to_owned(), "2".to_owned(), 3600.0), ("2".to_owned(), "3".to_owned(), 6000.0)]);
    }

    #[test]
    fn numbers_prove_the_unit() {
        let of = |numbers: &[(&str, f64)], mm: f64| {
            let all: Vec<_> = numbers.iter().map(|(written, long)| dimension([0.0, 0.0], [long * mm, 0.0], 0.0, written).0).collect();
            unit(&all, mm).map(|p| (p.mm_per_unit, p.agree, p.of))
        };
        // Drawn in metres, whatever the file says.
        let metres = [("3600", 3.6), ("1500", 1.5), ("900", 0.9), ("12000", 12.0)];
        assert_eq!((of(&metres, 1.0), of(&metres, 1000.0)), (Some((1000.0, 4, 4)), Some((1000.0, 4, 4))));
        assert_eq!(of(&[("3600", 3600.0), ("1500", 1502.0), ("900", 900.0)], 1000.0), Some((1.0, 3, 3)));
        assert_eq!(of(&[("3,60", 3.6), ("12,45", 12.45), ("7,20", 7.2)], 1.0), Some((1000.0, 3, 3)), "metres are written with a comma");
        assert_eq!(of(&[("3600", 36.0), ("1500", 15.0), ("900", 9.0)], 1.0), Some((100.0, 3, 3)), "drawn at the scale of the print");
        assert_eq!(of(&[("3600", 3.6), ("3600", 3.6), ("3600", 3.6)], 1.0), None, "one size proves nothing");
        assert_eq!(of(&[("3600", 3.6), ("1500", 150.0), ("900", 9.0)], 1.0), None);
    }
}
