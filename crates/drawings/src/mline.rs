//! A multiline as the straight lines it is drawn by.

use crate::file::Entity;

pub struct Lines {
    /// In the order of their offsets, so that the first and the last are the outer ones; each may be cut into pieces.
    pub lines: Vec<Vec<[[f64; 2]; 2]>>,
    /// The lines that close its ends.
    pub ends: Vec<[[f64; 2]; 2]>,
    /// There is something between the outer lines besides an axis in the middle.
    pub layered: bool,
}

#[derive(Default)]
struct Vertex {
    at: [f64; 2],
    along: [f64; 2],
    miter: [f64; 2],
    /// For every line: its offset along the miter, then where along the side it starts, stops, starts again.
    cuts: Vec<Vec<f64>>,
}

/// None when the data is not complete.
pub fn read(e: &Entity, caps: [bool; 2]) -> Option<Lines> {
    let mut vertices: Vec<Vertex> = Vec::new();
    for (code, value) in &e.pairs {
        let v = || value.number();
        if *code == 11 {
            vertices.push(Vertex { at: [v()?, 0.0], ..Vertex::default() });
            continue;
        }
        let Some(last) = vertices.last_mut() else { continue };
        match code {
            21 => last.at[1] = v()?,
            12 => last.along[0] = v()?,
            22 => last.along[1] = v()?,
            13 => last.miter[0] = v()?,
            23 => last.miter[1] = v()?,
            74 => last.cuts.push(Vec::new()),
            41 => last.cuts.last_mut()?.push(v()?),
            _ => {}
        }
    }
    let count = vertices.first()?.cuts.len();
    if vertices.len() < 2 || count == 0 || vertices.iter().any(|v| v.cuts.len() != count || v.cuts.iter().any(Vec::is_empty)) {
        return None;
    }
    let mut order: Vec<usize> = (0..count).collect();
    order.sort_by(|&a, &b| vertices[0].cuts[a][0].total_cmp(&vertices[0].cuts[b][0]));

    let flags = e.flags(71);
    let closed = flags & 2 != 0;
    let on = |v: &Vertex, line: usize| [0, 1].map(|k| v.at[k] + v.miter[k] * v.cuts[line][0]);
    let sides = if closed { vertices.len() } else { vertices.len() - 1 };
    let line = |&j: &usize| {
        let mut pieces = Vec::new();
        for i in 0..sides {
            let (from, next) = (&vertices[i], &vertices[(i + 1) % vertices.len()]);
            let (a, b) = (on(from, j), on(next, j));
            let long = (b[0] - a[0]) * from.along[0] + (b[1] - a[1]) * from.along[1];
            let at = |t: f64| if t <= 0.0 { a } else if t >= long { b } else { [0, 1].map(|k| a[k] + from.along[k] * t) };
            for stretch in from.cuts[j][1..].chunks(2) {
                let (start, stop) = (stretch[0], stretch.get(1).copied().unwrap_or(long));
                if stop > start && start < long {
                    pieces.push([at(start), at(stop)]);
                }
            }
        }
        pieces
    };
    let (first, last) = (order[0], order[count - 1]);
    let across = |v: &Vertex| [on(v, first), on(v, last)];
    let mut ends = Vec::new();
    if !closed && count > 1 {
        // The multiline itself may tell to leave out what its style draws.
        if caps[0] && flags & 4 == 0 {
            ends.push(across(&vertices[0]));
        }
        if caps[1] && flags & 8 == 0 {
            ends.push(across(&vertices[vertices.len() - 1]));
        }
    }
    let offset = |i: usize| vertices[0].cuts[order[i]][0];
    let axis = count == 3 && (2.0 * offset(1) - offset(0) - offset(2)).abs() <= 1e-6 * (offset(2) - offset(0)).abs();
    Some(Lines { lines: order.iter().map(line).collect(), ends, layered: count > 2 && !axis })
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A corner of a wall 200 thick: 3000 to the right, then 2000 up; the axis goes along the middle.
    fn corner(first: &[f64]) -> Entity {
        let half = 100.0;
        let mut e = Entity::new("MLINE").with(71, 1.0).with(73, 3.0);
        let points = [([0.0, 0.0], [1.0, 0.0], [0.0, 1.0], 1.0), ([3000.0, 0.0], [0.0, 1.0], [-1.0, 1.0], 1.0), ([3000.0, 2000.0], [0.0, 1.0], [-1.0, 0.0], 1.0)];
        for (i, (at, along, miter, k)) in points.into_iter().enumerate() {
            e = e.at(11, &at).at(12, &along).at(13, &miter);
            for offset in [half * k, 0.0, -half * k] {
                let cuts = if i == 0 { first } else { &[0.0][..] };
                e = e.with(74, cuts.len() as f64 + 1.0).with(41, offset);
                e = cuts.iter().fold(e, |e, &c| e.with(41, c));
            }
        }
        e
    }

    #[test]
    fn outer_lines_meet_at_the_corner_and_caps_close_the_ends() {
        let got = read(&corner(&[0.0]), [true, true]).unwrap();
        assert_eq!(got.lines[0], [[[0.0, -100.0], [3100.0, -100.0]], [[3100.0, -100.0], [3100.0, 2000.0]]]);
        assert_eq!(got.lines[2], [[[0.0, 100.0], [2900.0, 100.0]], [[2900.0, 100.0], [2900.0, 2000.0]]]);
        assert_eq!(got.ends, [[[0.0, -100.0], [0.0, 100.0]], [[3100.0, 2000.0], [2900.0, 2000.0]]]);
        assert!(!got.layered, "the line in the middle is the axis");
        let mut left_out = corner(&[0.0]);
        left_out.pairs[0].1 = 13.0.into();
        assert!(read(&left_out, [true, true]).unwrap().ends.is_empty());
    }

    #[test]
    fn a_gap_is_left_where_it_was_cut() {
        let got = read(&corner(&[0.0, 1000.0, 1900.0]), [false, false]).unwrap();
        assert_eq!(got.lines[0][..2], [[[0.0, -100.0], [1000.0, -100.0]], [[1900.0, -100.0], [3100.0, -100.0]]]);
        assert!(got.ends.is_empty());
    }

    #[test]
    fn data_that_is_not_complete_is_not_drawn() {
        assert!(read(&Entity::new("MLINE"), [false, false]).is_none());
        let mut cut = corner(&[0.0]);
        cut.pairs.truncate(cut.pairs.len() - 2);
        assert!(read(&cut, [false, false]).is_none());
    }
}
