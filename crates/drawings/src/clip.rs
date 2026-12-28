//! What of a figure lies inside a rectangle.

use crate::Extents;

impl Extents {
    pub(crate) fn has(&self, p: [f64; 2]) -> bool {
        (0..2).all(|k| p[k] >= self.min_mm[k] && p[k] <= self.max_mm[k])
    }

    /// The box of the points; None without points.
    pub(crate) fn of(points: impl IntoIterator<Item = [f64; 2]>) -> Option<Self> {
        let mut points = points.into_iter();
        let first = points.next()?;
        let mut out = Self { min_mm: first, max_mm: first };
        points.for_each(|p| out.add(p));
        Some(out)
    }

    pub(crate) fn add(&mut self, p: [f64; 2]) {
        for (k, v) in p.into_iter().enumerate() {
            self.min_mm[k] = self.min_mm[k].min(v);
            self.max_mm[k] = self.max_mm[k].max(v);
        }
    }

    /// The part of a segment that is inside (Liang-Barsky).
    pub(crate) fn segment(&self, a: [f64; 2], b: [f64; 2]) -> Option<([f64; 2], [f64; 2])> {
        if self.has(a) && self.has(b) {
            return Some((a, b));
        }
        let d = [b[0] - a[0], b[1] - a[1]];
        let (mut from, mut to) = (0.0_f64, 1.0_f64);
        for k in 0..2 {
            let (low, high) = (self.min_mm[k], self.max_mm[k]);
            if d[k] == 0.0 {
                if a[k] < low || a[k] > high {
                    return None;
                }
                continue;
            }
            let (t0, t1) = ((low - a[k]) / d[k], (high - a[k]) / d[k]);
            from = from.max(t0.min(t1));
            to = to.min(t0.max(t1));
        }
        let at = |t: f64| [a[0] + d[0] * t, a[1] + d[1] * t];
        (from <= to).then(|| (at(from), at(to)))
    }

    /// The pieces of a line that are inside.
    pub(crate) fn line(&self, points: Vec<[f64; 2]>) -> Vec<Vec<[f64; 2]>> {
        if points.iter().all(|p| self.has(*p)) {
            return vec![points];
        }
        let mut out: Vec<Vec<[f64; 2]>> = Vec::new();
        for w in points.windows(2) {
            let Some((a, b)) = self.segment(w[0], w[1]) else { continue };
            match out.last_mut().filter(|piece| piece.last() == Some(&a)) {
                Some(piece) => piece.push(b),
                None => out.push(vec![a, b]),
            }
        }
        out
    }

    /// A filled polygon cut to the rectangle (Sutherland-Hodgman).
    pub(crate) fn polygon(&self, points: &[[f64; 2]]) -> Vec<[f64; 2]> {
        let mut out = points.to_vec();
        for k in 0..2 {
            for (edge, sign) in [(self.min_mm[k], 1.0), (self.max_mm[k], -1.0)] {
                let input = std::mem::take(&mut out);
                for (i, &b) in input.iter().enumerate() {
                    let a = input[(i + input.len() - 1) % input.len()];
                    let (da, db) = ((a[k] - edge) * sign, (b[k] - edge) * sign);
                    if (da < 0.0) != (db < 0.0) {
                        let t = da / (da - db);
                        out.push([a[0] + (b[0] - a[0]) * t, a[1] + (b[1] - a[1]) * t]);
                    }
                    if db >= 0.0 {
                        out.push(b);
                    }
                }
            }
        }
        out
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const SQUARE: Extents = Extents { min_mm: [0.0, 0.0], max_mm: [100.0, 100.0] };

    #[test]
    fn a_line_is_cut_into_the_pieces_inside() {
        let zigzag = vec![[-50.0, 50.0], [50.0, 50.0], [50.0, 150.0], [80.0, 150.0], [80.0, 20.0]];
        assert_eq!(SQUARE.line(zigzag), [vec![[0.0, 50.0], [50.0, 50.0], [50.0, 100.0]], vec![[80.0, 100.0], [80.0, 20.0]]]);
        assert!(SQUARE.line(vec![[-5.0, -5.0], [-5.0, 500.0]]).is_empty());
    }

    #[test]
    fn a_polygon_keeps_the_part_inside() {
        let mut cut = SQUARE.polygon(&[[50.0, 50.0], [200.0, 50.0], [200.0, 80.0], [50.0, 80.0]]);
        cut.sort_by(|a, b| a[0].total_cmp(&b[0]).then(a[1].total_cmp(&b[1])));
        assert_eq!(cut, [[50.0, 50.0], [50.0, 80.0], [100.0, 50.0], [100.0, 80.0]]);
        assert!(SQUARE.polygon(&[[200.0, 0.0], [300.0, 0.0], [300.0, 50.0]]).is_empty());
    }
}
