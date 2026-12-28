//! Railings on the layers of walls: two lines close to one another with posts in the middle between them. The edge of the
//! slab often runs beside them, and three lines so close cannot be told apart later.

use std::collections::BTreeMap;
use std::ops::RangeInclusive;

use crate::scene::Segment;
use crate::walls::{Axis, cross, dot, sub};

/// The lines stand no further apart, and a post is no larger.
const WIDE_MM: f64 = 120.0;
/// From one post to the next. Risers in a partition stand closer.
const STEP_MM: RangeInclusive<f64> = 250.0..=2500.0;
const LOOSE_MM: f64 = 1.0;

pub struct Railing {
    axis: Axis,
    offs: (f64, f64),
    t: (f64, f64),
}

impl Railing {
    /// Whether a line is one of its two lines or closes them.
    pub fn has(&self, a: [f64; 2], b: [f64; 2]) -> bool {
        let within = |v: f64, range: (f64, f64)| v >= range.0 - LOOSE_MM && v <= range.1 + LOOSE_MM;
        [a, b].iter().all(|&p| within(self.axis.off(p), self.offs) && within(self.axis.t(p), self.t))
    }

    pub fn middle(&self) -> [f64; 2] {
        self.axis.point((self.t.0 + self.t.1) / 2.0, (self.offs.0 + self.offs.1) / 2.0)
    }
}

/// `circles` are middles and radii.
pub fn find(lines: &[&Segment], circles: &[([f64; 2], f64, String)]) -> Vec<Railing> {
    let mut posts: Vec<[f64; 2]> = circles.iter().filter(|c| 2.0 * c.1 <= WIDE_MM).map(|c| c.0).collect();
    posts.sort_by(|a, b| a[0].total_cmp(&b[0]));
    // The lines that pass each post, and on which side of the line and how far from it the post is.
    let mut beside: Vec<Vec<(usize, f64)>> = vec![Vec::new(); posts.len()];
    for (i, s) in lines.iter().enumerate() {
        let way = sub(s.b, s.a);
        let long = way[0].hypot(way[1]);
        if long < *STEP_MM.start() {
            continue;
        }
        let u = way.map(|v| v / long);
        let from = posts.partition_point(|p| p[0] < s.a[0].min(s.b[0]) - WIDE_MM);
        for (k, p) in posts.iter().enumerate().skip(from).take_while(|(_, p)| p[0] <= s.a[0].max(s.b[0]) + WIDE_MM) {
            let d = sub(*p, s.a);
            if (0.0..=long).contains(&dot(d, u)) && cross(u, d).abs() <= WIDE_MM {
                beside[k].push((i, cross(u, d)));
            }
        }
    }
    let way = |i: usize| sub(lines[i].b, lines[i].a);
    let mut pairs: BTreeMap<(usize, usize), Vec<[f64; 2]>> = BTreeMap::new();
    for (post, beside) in posts.iter().zip(&beside) {
        for (k, &(i, a)) in beside.iter().enumerate() {
            for &(j, b) in &beside[k + 1..] {
                let (u, v) = (way(i), way(j));
                let scale = u[0].hypot(u[1]) * v[0].hypot(v[1]);
                let between = a * b * dot(u, v).signum() < 0.0;
                let wide = a.abs() + b.abs();
                if between && cross(u, v).abs() <= 0.02 * scale && wide <= WIDE_MM && (a.abs() - b.abs()).abs() <= wide / 4.0 {
                    pairs.entry((i, j)).or_default().push(*post);
                }
            }
        }
    }
    let railing = |((i, j), posts): ((usize, usize), Vec<[f64; 2]>)| {
        let long = way(i)[0].hypot(way(i)[1]);
        let u = way(i).map(|v| v / long);
        let axis = Axis { u, n: [-u[1], u[0]] };
        let mut at: Vec<f64> = posts.iter().map(|p| axis.t(*p)).collect();
        at.sort_by(f64::total_cmp);
        // The same post may be drawn twice.
        at.dedup_by(|b, a| *b - *a <= LOOSE_MM);
        let ends = [lines[i].a, lines[i].b, lines[j].a, lines[j].b];
        let range = |of: &dyn Fn([f64; 2]) -> f64| ends.iter().fold((f64::MAX, f64::MIN), |(low, high), &p| (low.min(of(p)), high.max(of(p))));
        let is_row = at.len() > 1 && at.windows(2).all(|w| STEP_MM.contains(&(w[1] - w[0])));
        is_row.then(|| Railing { axis, offs: range(&|p| axis.off(p)), t: range(&|p| axis.t(p)) })
    };
    pairs.into_iter().filter_map(railing).collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn line(a: [f64; 2], b: [f64; 2]) -> Segment {
        Segment { a, b, layer: "Walls".to_owned(), block: None, hatch: false }
    }

    fn found(posts: &[[f64; 2]]) -> Vec<Railing> {
        // Two lines, one of them drawn backwards, and the edge of the slab beside them.
        let lines = [line([0.0, 0.0], [3000.0, 0.0]), line([2950.0, 50.0], [0.0, 50.0]), line([0.0, 110.0], [3000.0, 110.0])];
        let circles: Vec<_> = posts.iter().map(|&p| (p, 40.0, "Walls".to_owned())).collect();
        find(&lines.iter().collect::<Vec<_>>(), &circles)
    }

    #[test]
    fn posts_in_a_row_between_two_lines_make_a_railing() {
        let one = found(&[[500.0, 25.0], [1000.0, 25.0], [1500.0, 25.0], [1500.0, 25.0]]);
        assert_eq!(one.len(), 1);
        assert!(one[0].has([0.0, 0.0], [3000.0, 0.0]) && one[0].has([0.0, 50.0], [2950.0, 50.0]) && one[0].has([0.0, 0.0], [0.0, 50.0]));
        assert!(!one[0].has([0.0, 110.0], [3000.0, 110.0]), "the edge of the slab stays");
        assert_eq!(one[0].middle(), [1500.0, 25.0]);
    }

    #[test]
    fn pipes_and_lone_circles_are_no_posts() {
        assert!(found(&[[500.0, 25.0]]).is_empty(), "one says nothing");
        assert!(found(&[[500.0, 25.0], [600.0, 25.0]]).is_empty(), "two risers in a partition");
        assert!(found(&[[500.0, 5.0], [1000.0, 5.0]]).is_empty(), "not in the middle");
        assert!(found(&[[500.0, 25.0], [2900.0, 400.0]]).is_empty());
    }
}
