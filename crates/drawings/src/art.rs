//! What only a picture needs: curves as polylines, filled areas and texts with their size and direction.

use std::collections::BTreeMap;

use crate::Extents;
use crate::file::Entity;
use crate::hatch::{self, Family, Hatch};
use crate::text;

/// Curve points kept for one picture.
const MAX_POINTS: usize = 3_000_000;
/// Degrees of a curve drawn by one straight piece.
const STEP: f64 = 3.0;
/// Distance between the baselines of a multiline text, in text heights.
pub const LINE_SPACING: f64 = 5.0 / 3.0;
/// Width of an average letter with the space after it, in text heights.
const LETTER: f64 = 0.75;

pub struct Curve {
    pub layer: String,
    pub points: Vec<[f64; 2]>,
}

/// An area filled with one colour; what is inside two of its loops is a hole.
pub struct Fill {
    pub layer: String,
    pub loops: Vec<Vec<[f64; 2]>>,
    /// A thick line or an arrow rather than a tint behind other lines.
    pub strong: bool,
}

#[derive(Clone, Copy, PartialEq)]
pub enum Vertical {
    Baseline,
    Bottom,
    Middle,
    Top,
}

pub struct Written {
    pub layer: String,
    pub at: [f64; 2],
    /// Unit vector of the baseline.
    pub along: [f64; 2],
    pub height_mm: f64,
    /// 0 when `at` is the left end of the text, 0.5 the middle, 1 the right end.
    pub across: f64,
    pub vertical: Vertical,
    pub text: String,
    /// As the file says it; it is supposed by the number of letters otherwise.
    pub width_mm: Option<f64>,
    /// Longer lines are broken here.
    pub wrap_mm: Option<f64>,
    /// How many times the letters are wider than usual.
    pub stretch: f64,
}

/// The room a text takes: a box along its line.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Frame {
    pub middle: [f64; 2],
    /// Unit vector of the line.
    pub along: [f64; 2],
    pub width_mm: f64,
    /// Of all its lines together.
    pub height_mm: f64,
}

impl Frame {
    /// A point of the box: -1 is the left end or the bottom, 1 the right end or the top.
    pub fn at(&self, x: f64, y: f64) -> [f64; 2] {
        let (x, y) = (x * self.width_mm / 2.0, y * self.height_mm / 2.0);
        [self.middle[0] + self.along[0] * x - self.along[1] * y, self.middle[1] + self.along[1] * x + self.along[0] * y]
    }

    /// How far the point is from the box; zero inside it.
    pub fn distance(&self, p: [f64; 2]) -> f64 {
        let d = [p[0] - self.middle[0], p[1] - self.middle[1]];
        let along = (d[0] * self.along[0] + d[1] * self.along[1]).abs() - self.width_mm / 2.0;
        let across = (d[1] * self.along[0] - d[0] * self.along[1]).abs() - self.height_mm / 2.0;
        along.max(0.0).hypot(across.max(0.0))
    }
}

impl Written {
    pub fn frame(&self) -> Frame {
        let long = |line: &str| line.chars().count() as f64 * LETTER * self.stretch * self.height_mm;
        let room = self.wrap_mm.unwrap_or(f64::MAX);
        let lines: f64 = self.text.split('\n').map(|l| (long(l) / room).ceil().clamp(1.0, 100.0)).sum();
        let longest = self.text.split('\n').map(long).fold(0.0, f64::max);
        let width_mm = self.width_mm.unwrap_or(longest.min(room));
        let height_mm = self.height_mm * (1.0 + (lines - 1.0) * LINE_SPACING);
        let side = (0.5 - self.across) * width_mm;
        let up = match self.vertical {
            Vertical::Baseline | Vertical::Bottom => height_mm / 2.0,
            Vertical::Middle => 0.0,
            Vertical::Top => -height_mm / 2.0,
        };
        let middle = [self.at[0] + self.along[0] * side - self.along[1] * up, self.at[1] + self.along[1] * side + self.along[0] * up];
        Frame { middle, along: self.along, width_mm, height_mm }
    }
}

/// TEXT, ATTRIB and ATTDEF as they stand. `place` takes object coordinates into millimetres of the drawing.
pub fn written(e: &Entity, layer: &str, value: String, place: impl Fn([f64; 2]) -> [f64; 2], flip: f64) -> Option<Written> {
    let code = if e.kind == "TEXT" { 73 } else { 74 };
    let (horizontal, vertical) = (e.flags(72), e.flags(code));
    // Aligned and centred texts are anchored at the second point.
    let x = if (horizontal != 0 || vertical != 0) && !matches!(horizontal, 3 | 5) && e.has(11) { 11 } else { 10 };
    let at = pair(e, x)?;
    let turn = number(e, 50).unwrap_or(0.0).to_radians();
    let across = match horizontal {
        1 | 4 => 0.5,
        2 => 1.0,
        _ => 0.0,
    };
    let vertical = match (horizontal, vertical) {
        (4, _) | (_, 2) => Vertical::Middle,
        (_, 1) => Vertical::Bottom,
        (_, 3) => Vertical::Top,
        _ => Vertical::Baseline,
    };
    let along = [turn.cos(), turn.sin()];
    let mut out = stand(layer, value, at, along, number(e, 40), (across, vertical), place, flip)?;
    out.stretch = number(e, 41).filter(|w| (0.1..=10.0).contains(w)).unwrap_or(1.0);
    Some(out)
}

/// MTEXT: its own line breaks are kept, wrapping by width is not done.
pub fn paragraph(e: &Entity, layer: &str, raw: &str, place: impl Fn([f64; 2]) -> [f64; 2]) -> Option<Written> {
    let at = pair(e, 10)?;
    let along = match pair(e, 11) {
        Some(direction) if direction[0].hypot(direction[1]) > 1e-9 => direction,
        _ => {
            let turn = number(e, 50).unwrap_or(0.0).to_radians();
            [turn.cos(), turn.sin()]
        }
    };
    let corner = e.flags(71).clamp(1, 9) - 1;
    let across = (corner % 3) as f64 / 2.0;
    let vertical = [Vertical::Top, Vertical::Middle, Vertical::Bottom][(corner / 3) as usize];
    let value = text::mtext(&raw.replace("\\P", "\n"));
    let height = number(e, 40);
    let mut out = stand(layer, value, at, along, height, (across, vertical), place, 1.0)?;
    let size = |code: i32| number(e, code).zip(height).filter(|(size, height)| *size > 0.0 && *height > 0.0).map(|(size, height)| size * out.height_mm / height);
    // The program that wrote the file has measured the words with their own font.
    (out.wrap_mm, out.width_mm) = (size(41), size(42));
    Some(out)
}

#[allow(clippy::too_many_arguments)]
fn stand(layer: &str, value: String, at: [f64; 2], along: [f64; 2], height: Option<f64>, anchor: (f64, Vertical), place: impl Fn([f64; 2]) -> [f64; 2], flip: f64) -> Option<Written> {
    if value.is_empty() {
        return None;
    }
    let height = height.filter(|h| *h > 0.0).unwrap_or(2.5);
    // Object coordinates of a text drawn "from below" are mirrored, its direction with them.
    let origin = place(at);
    let step = |v: [f64; 2]| {
        let to = place([at[0] + v[0], at[1] + v[1]]);
        [to[0] - origin[0], to[1] - origin[1]]
    };
    let (mut a, up) = (step(along), step([-along[1] * flip * flip, along[0]]));
    let (mut across, vertical) = anchor;
    // A mirrored text stays readable: it runs the other way from the same anchor.
    if a[0] * up[1] - a[1] * up[0] < 0.0 {
        a = [-a[0], -a[1]];
        across = 1.0 - across;
    }
    let length = a[0].hypot(a[1]);
    let height_mm = height * up[0].hypot(up[1]) / along[0].hypot(along[1]);
    let sound = length > 0.0 && height_mm.is_finite() && origin.iter().all(|v| v.is_finite());
    sound.then(|| Written { layer: layer.to_owned(), at: origin, along: [a[0] / length, a[1] / length], height_mm, across, vertical, text: value, width_mm: None, wrap_mm: None, stretch: 1.0 })
}

#[derive(Default)]
pub struct Art {
    pub curves: Vec<Curve>,
    pub fills: Vec<Fill>,
    pub hatches: Vec<Hatch>,
    pub texts: Vec<Written>,
    /// What is in the drawing but not on the picture, with counts.
    pub skipped: BTreeMap<String, usize>,
    /// Objects walked inside dimension blocks.
    pub ghosts: usize,
    /// Nothing outside is kept: a window of a sheet.
    pub clip: Option<Extents>,
    points: usize,
}

impl Art {
    pub fn skip(&mut self, what: &str) {
        *self.skipped.entry(what.to_owned()).or_default() += 1;
    }

    /// Is there room for more points?
    fn room(&mut self, points: usize) -> bool {
        if self.points >= MAX_POINTS {
            self.skip("a curve beyond the limit (the drawing is too large)");
            return false;
        }
        self.points += points;
        true
    }

    pub fn line(&mut self, layer: &str, points: impl IntoIterator<Item = [f64; 2]>) {
        let points: Vec<_> = points.into_iter().collect();
        let pieces = match self.clip {
            Some(clip) => clip.line(points),
            None => vec![points],
        };
        for points in pieces {
            if points.len() > 1 && self.room(points.len()) {
                self.curves.push(Curve { layer: layer.to_owned(), points });
            }
        }
    }

    fn cut(&self, loops: Vec<Vec<[f64; 2]>>) -> Vec<Vec<[f64; 2]>> {
        match self.clip {
            Some(clip) => loops.iter().map(|l| clip.polygon(l)).filter(|l| l.len() > 2).collect(),
            None => loops,
        }
    }

    pub fn fill(&mut self, layer: &str, loops: Vec<Vec<[f64; 2]>>, strong: bool) {
        let loops = self.cut(loops);
        if !loops.is_empty() && self.room(loops.iter().map(Vec::len).sum()) {
            self.fills.push(Fill { layer: layer.to_owned(), loops, strong });
        }
    }

    /// A side of a polyline that has a width: `widths` at its beginning and at its end.
    pub fn thick(&mut self, layer: &str, side: &[[f64; 2]], widths: [f64; 2], place: impl Fn([f64; 2]) -> [f64; 2]) {
        let mut lengths = vec![0.0];
        for w in side.windows(2) {
            lengths.push(lengths[lengths.len() - 1] + (w[1][0] - w[0][0]).hypot(w[1][1] - w[0][1]));
        }
        let long = lengths[lengths.len() - 1];
        if long <= 0.0 || widths.iter().all(|w| *w <= 0.0) {
            return;
        }
        let edge = |i: usize, sign: f64| {
            let (a, b) = (side[i.saturating_sub(1)], side[(i + 1).min(side.len() - 1)]);
            let d = [b[0] - a[0], b[1] - a[1]];
            let half = sign * (widths[0] + (widths[1] - widths[0]) * lengths[i] / long) / 2.0 / d[0].hypot(d[1]).max(f64::MIN_POSITIVE);
            place([side[i][0] - d[1] * half, side[i][1] + d[0] * half])
        };
        let outline = (0..side.len()).map(|i| edge(i, 1.0)).chain((0..side.len()).rev().map(|i| edge(i, -1.0))).collect();
        self.fill(layer, vec![outline], true);
    }

    pub fn hatch(&mut self, e: &Entity, layer: &str, place: impl Fn([f64; 2]) -> [f64; 2]) {
        let (loops, solid, families) = match hatch::read(e) {
            Ok(body) => (body.loops, body.solid, body.families),
            Err(why) => return self.skip(why),
        };
        let loops: Vec<Vec<_>> = loops.into_iter().map(|l| hatch::joined(l).into_iter().map(&place).collect()).collect();
        if solid {
            return self.fill(layer, loops, false);
        }
        if families.is_empty() {
            return self.skip(hatch::NO_LINES);
        }
        let origin = place([0.0; 2]);
        let vector = |v: [f64; 2]| {
            let to = place(v);
            [to[0] - origin[0], to[1] - origin[1]]
        };
        let families = families.into_iter().map(|f| Family { from: place(f.from), step: vector(f.step), along: vector(f.along), dashes: f.dashes }).collect();
        let loops = self.cut(loops);
        if !loops.is_empty() && self.room(loops.iter().map(Vec::len).sum()) {
            self.hatches.push(Hatch { layer: layer.to_owned(), loops, families });
        }
    }

    pub fn curve(&mut self, what: &str, layer: &str, points: Option<Vec<[f64; 2]>>, place: impl Fn([f64; 2]) -> [f64; 2]) {
        match points {
            Some(points) => self.line(layer, points.into_iter().map(place)),
            None => self.skip(&format!("{what} with incomplete data")),
        }
    }

    pub fn text(&mut self, text: Written) {
        if self.clip.is_none_or(|c| c.has(text.at)) {
            self.texts.push(text);
        }
    }
}

pub fn steps(sweep_degrees: f64) -> usize {
    ((sweep_degrees.abs() / STEP).ceil() as usize).clamp(2, 120)
}

fn number(e: &Entity, code: i32) -> Option<f64> {
    e.number(code).ok().flatten()
}

fn pair(e: &Entity, x: i32) -> Option<[f64; 2]> {
    Some([number(e, x)?, number(e, x + 10)?])
}

/// Every value of a repeated group, broken and absurd ones left out.
fn all(e: &Entity, code: i32) -> impl Iterator<Item = f64> {
    e.pairs.iter().filter(move |p| p.0 == code).filter_map(|p| p.1.number())
}

pub fn vertices(e: &Entity, x: i32) -> Vec<[f64; 2]> {
    all(e, x).zip(all(e, x + 10)).map(|(a, b)| [a, b]).collect()
}

/// SOLID and TRACE list the third and fourth corners crosswise.
pub fn outline(e: &Entity) -> Vec<[f64; 2]> {
    let order: &[i32] = if e.kind == "3DFACE" { &[10, 11, 12, 13, 10] } else { &[10, 11, 13, 12, 10] };
    order.iter().filter_map(|&x| pair(e, x)).collect()
}

/// The arc of a polyline side: the bulge is the tangent of a quarter of its angle, positive anticlockwise.
pub fn bulge(a: [f64; 2], b: [f64; 2], bulge: f64) -> Vec<[f64; 2]> {
    let k = (1.0 - bulge * bulge) / (4.0 * bulge);
    let centre = [(a[0] + b[0]) / 2.0 - (b[1] - a[1]) * k, (a[1] + b[1]) / 2.0 + (b[0] - a[0]) * k];
    let radius = (a[0] - centre[0]).hypot(a[1] - centre[1]);
    let from = (a[1] - centre[1]).atan2(a[0] - centre[0]);
    let sweep = 4.0 * bulge.atan();
    let steps = steps(sweep.to_degrees());
    let mut out: Vec<_> = (0..steps).map(|i| from + sweep * i as f64 / steps as f64).map(|t| [centre[0] + radius * t.cos(), centre[1] + radius * t.sin()]).collect();
    out.push(b);
    out
}

pub fn ellipse(e: &Entity) -> Option<Vec<[f64; 2]>> {
    let (centre, major, ratio) = (pair(e, 10)?, pair(e, 11)?, number(e, 40)?);
    // The minor axis is a quarter turn from the major one, clockwise when seen "from below".
    let side = if number(e, 230).is_some_and(|z| z < 0.0) { -ratio } else { ratio };
    let minor = [-major[1] * side, major[0] * side];
    let from = number(e, 41).unwrap_or(0.0);
    let sweep = match (number(e, 42).unwrap_or(std::f64::consts::TAU) - from).rem_euclid(std::f64::consts::TAU) {
        s if s < 1e-9 => std::f64::consts::TAU,
        s => s,
    };
    let steps = steps(sweep.to_degrees());
    Some((0..=steps).map(|i| from + sweep * i as f64 / steps as f64).map(|t| [0, 1].map(|k| centre[k] + major[k] * t.cos() + minor[k] * t.sin())).collect())
}

/// A smooth curve through the points: cubic pieces joined without a jump of curvature, as CAD draws it.
/// `ends` are the directions at the first and the last point, when they are given.
fn through(points: &[[f64; 2]], ends: [Option<[f64; 2]>; 2]) -> Option<Vec<[f64; 2]>> {
    let mut points = points.to_vec();
    points.dedup();
    let n = points.len().checked_sub(1).filter(|n| *n > 0)?;
    let long: Vec<f64> = points.windows(2).map(|w| (w[1][0] - w[0][0]).hypot(w[1][1] - w[0][1])).collect();
    let slope = |i: usize| [0, 1].map(|k| (points[i + 1][k] - points[i][k]) / long[i]);
    // Rows of three neighbours and the right side; the unknowns are the directions at the points.
    let end = |given: Option<[f64; 2]>, slope: [f64; 2]| match given.map(|v| (v, v[0].hypot(v[1]))).filter(|(_, size)| *size > 1e-9) {
        Some((v, size)) => (1.0, 0.0, v.map(|c| c / size)),
        None => (2.0, 1.0, slope.map(|c| 3.0 * c)),
    };
    let (first, last) = (end(ends[0], slope(0)), end(ends[1], slope(n - 1)));
    let mut rows = vec![(0.0, first.0, first.1, first.2)];
    for i in 1..n {
        let (s, t) = (slope(i - 1), slope(i));
        rows.push((long[i], 2.0 * (long[i - 1] + long[i]), long[i - 1], [0, 1].map(|k| 3.0 * (long[i] * s[k] + long[i - 1] * t[k]))));
    }
    rows.push((last.1, last.0, 0.0, last.2));
    for i in 1..=n {
        let (_, above, right, value) = rows[i - 1];
        let k = rows[i].0 / above;
        rows[i].1 -= k * right;
        rows[i].3 = [0, 1].map(|c| rows[i].3[c] - k * value[c]);
    }
    let mut way = vec![[0.0; 2]; n + 1];
    for i in (0..=n).rev() {
        let next = if i < n { way[i + 1] } else { [0.0; 2] };
        way[i] = [0, 1].map(|c| (rows[i].3[c] - rows[i].2 * next[c]) / rows[i].1);
    }
    let pieces = (4000 / n).clamp(2, 12);
    let mut out = vec![points[0]];
    for i in 0..n {
        for j in 1..=pieces {
            let t = j as f64 / pieces as f64;
            let (a, b) = (t * t * (3.0 - 2.0 * t), t * (1.0 - t));
            out.push([0, 1].map(|c| points[i][c] * (1.0 - a) + points[i + 1][c] * a + long[i] * b * (way[i][c] * (1.0 - t) - way[i + 1][c] * t)));
        }
    }
    Some(out)
}

/// A rational B-spline by its control points; by the points it goes through when it has none.
pub fn spline(e: &Entity) -> Option<Vec<[f64; 2]>> {
    let control = vertices(e, 10);
    if control.len() < 2 {
        let mut fit = vertices(e, 11);
        if e.flags(70) & 1 == 1 && fit.first() != fit.last() {
            fit.extend(fit.first().copied());
        }
        return through(&fit, [pair(e, 12), pair(e, 13)]);
    }
    let degree = usize::try_from(e.flags(71)).ok().filter(|d| (1..=11).contains(d) && *d < control.len())?;
    let knots: Vec<f64> = all(e, 40).collect();
    if knots.len() != control.len() + degree + 1 || knots.windows(2).any(|w| w[1] < w[0]) {
        return None;
    }
    let weights: Vec<f64> = all(e, 41).collect();
    let weight = |i: usize| if weights.len() == control.len() { weights[i] } else { 1.0 };
    // Up to 32 pieces for each span between knots, fewer for very long splines.
    let per_span = (4000 / control.len()).clamp(2, 32);
    let mut out = Vec::new();
    for span in degree..control.len() {
        let (low, high) = (knots[span], knots[span + 1]);
        if high <= low {
            continue;
        }
        for i in 0..=per_span {
            let t = low + (high - low) * i as f64 / per_span as f64;
            // De Boor's algorithm in homogeneous coordinates.
            let mut d: Vec<[f64; 3]> = (span - degree..=span).map(|i| [control[i][0] * weight(i), control[i][1] * weight(i), weight(i)]).collect();
            for r in 1..=degree {
                for j in (r..=degree).rev() {
                    let left = knots[span - degree + j];
                    let width = knots[span + 1 + j - r] - left;
                    let a = if width > 0.0 { (t - left) / width } else { 0.0 };
                    d[j] = [0, 1, 2].map(|k| (1.0 - a) * d[j - 1][k] + a * d[j][k]);
                }
            }
            let [x, y, w] = d[degree];
            if w.abs() > 1e-12 {
                out.push([x / w, y / w]);
            }
        }
    }
    (out.len() > 1).then_some(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_curve_through_points_of_a_circle_is_that_circle() {
        let point = |degrees: f64| [1000.0 * degrees.to_radians().cos(), 1000.0 * degrees.to_radians().sin()];
        let e = (0..=6).fold(Entity::new("SPLINE").at(12, &[0.0, 5.0]).at(13, &[-1.0, 0.0]), |e, i| e.at(11, &point(15.0 * f64::from(i))));
        let got = spline(&e).unwrap();
        assert!(got.len() > 60);
        for p in &got {
            assert!((p[0].hypot(p[1]) - 1000.0).abs() < 0.1, "{p:?}");
        }
        let straight = spline(&Entity::new("SPLINE").at(11, &[0.0, 0.0]).at(11, &[50.0, 0.0]).at(11, &[50.0, 0.0]).at(11, &[90.0, 0.0])).unwrap();
        assert!(straight.iter().all(|p| p[1] == 0.0) && straight.windows(2).all(|w| w[1][0] > w[0][0]), "{straight:?}");
        assert!(spline(&Entity::new("SPLINE").at(11, &[1.0, 1.0]).at(11, &[1.0, 1.0])).is_none());
    }

    #[test]
    fn a_thick_side_is_a_band_that_may_narrow() {
        let mut art = Art::default();
        art.thick("a", &[[0.0, 0.0], [1000.0, 0.0]], [200.0, 0.0], |p| p);
        assert_eq!(art.fills[0].loops, [[[0.0, 100.0], [1000.0, 0.0], [1000.0, -0.0], [0.0, -100.0]]]);
        art.thick("a", &[[0.0, 0.0], [1000.0, 0.0]], [0.0, 0.0], |p| p);
        assert_eq!(art.fills.len(), 1);
    }
}
