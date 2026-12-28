//! Cells: rectangles closed by lines, found around the texts that stand in them.

use std::collections::HashMap;

use crate::Extents;
use crate::scene::{Note, Scene};

/// A cell is not larger, in heights of its text: beyond that it is a room, a frame of a sheet.
const WIDEST: f64 = 130.0;
const HIGHEST: f64 = 45.0;
/// No text fits into a narrower one: a wall, a double line.
const NARROWEST: f64 = 1.1;
/// Lines of a cell meet with this accuracy, in heights of its text.
const LOOSE: f64 = 0.12;
/// A point beside a border is so far from it: double lines are passed over.
pub const ASIDE: f64 = 0.45;
/// More cells in one piece are not a table but a facade or a floor of tiles.
pub const MOST: usize = 8_000;

/// Lines of one direction. `at` is where a line stands across it.
struct Strokes {
    step: f64,
    /// By the place along the lines; sorted by `at`.
    bins: HashMap<i64, Vec<Stroke>>,
}

#[derive(Clone, Copy)]
struct Stroke {
    at: f64,
    from: f64,
    to: f64,
}

impl Strokes {
    fn new(lines: Vec<Stroke>, step: f64, reach: (f64, f64)) -> Self {
        let mut bins: HashMap<i64, Vec<Stroke>> = HashMap::new();
        for s in lines {
            let (from, to) = (s.from.max(reach.0), s.to.min(reach.1));
            for bin in (from / step).floor() as i64..=(to / step).floor() as i64 {
                bins.entry(bin).or_default().push(s);
            }
        }
        for bin in bins.values_mut() {
            bin.sort_by(|a, b| a.at.total_cmp(&b.at));
        }
        Strokes { step, bins }
    }

    fn near(&self, along: f64) -> &[Stroke] {
        self.bins.get(&((along / self.step).floor() as i64)).map_or(&[], Vec::as_slice)
    }

    /// The nearest line beyond `at` that passes `along`.
    fn next(&self, at: f64, along: f64, forward: bool, loose: f64) -> Option<f64> {
        let here = self.near(along);
        let passes = |s: &&Stroke| s.from - loose <= along && along <= s.to + loose;
        if forward {
            here[here.partition_point(|s| s.at <= at + loose / 2.0)..].iter().find(passes).map(|s| s.at)
        } else {
            here[..here.partition_point(|s| s.at < at - loose / 2.0)].iter().rev().find(passes).map(|s| s.at)
        }
    }

    /// Whether the lines at this place cover the whole stretch.
    fn cover(&self, at: f64, from: f64, to: f64, loose: f64) -> bool {
        let mut reached = from + loose;
        while reached < to - loose {
            let here = self.near(reached);
            let same = here[here.partition_point(|s| s.at < at - loose)..].iter().take_while(|s| s.at <= at + loose);
            let further = same.filter(|s| s.from <= reached + loose && s.to > reached).map(|s| s.to).fold(reached, f64::max);
            if further <= reached {
                return false;
            }
            reached = further;
        }
        true
    }
}

/// All the lines of a drawing from which cells can be made.
pub struct Grid {
    across: Strokes,
    along: Strokes,
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Cell {
    pub min: [f64; 2],
    pub max: [f64; 2],
}

impl Cell {
    pub fn has(&self, p: [f64; 2]) -> bool {
        (0..2).all(|k| self.min[k] <= p[k] && p[k] <= self.max[k])
    }

    pub fn width(&self) -> f64 {
        self.max[0] - self.min[0]
    }

    pub fn height(&self) -> f64 {
        self.max[1] - self.min[1]
    }

    pub fn middle(&self) -> [f64; 2] {
        [0, 1].map(|k| (self.min[k] + self.max[k]) / 2.0)
    }

    pub fn join(cells: impl IntoIterator<Item = Cell>) -> Option<Extents> {
        Extents::of(cells.into_iter().flat_map(|c| [c.min, c.max]))
    }
}

/// Cells that stand side by side.
pub struct Piece {
    pub cells: Vec<Cell>,
    /// Height of the text it was found by.
    pub text_mm: f64,
}

/// Texts that a person sees, those that have a size.
pub fn notes(scene: &Scene) -> impl Iterator<Item = &Note> {
    scene.notes.iter().filter(|n| n.height_mm > 0.0 && n.frame.width_mm > 0.0 && !scene.is_hidden(&n.item.layer))
}

impl Grid {
    pub fn new(scene: &Scene) -> Option<Self> {
        let mut heights: Vec<f64> = notes(scene).map(|n| n.height_mm).collect();
        heights.sort_by(f64::total_cmp);
        let height = *heights.get(heights.len() / 2)?;
        let reach = Extents::of(notes(scene).map(|n| n.frame.middle))?;
        // A table reaches beyond its texts.
        let far = heights[heights.len() - 1] * WIDEST;
        let (mut across, mut along) = (Vec::new(), Vec::new());
        for s in scene.segments.iter().filter(|s| !s.hatch && !scene.is_hidden(&s.layer)) {
            let d = [s.b[0] - s.a[0], s.b[1] - s.a[1]];
            let long = d[0].abs().max(d[1].abs());
            // A line that leans by a thousandth is still straight for a table.
            if long < height * 0.2 {
                continue;
            }
            let stroke = |k: usize| Stroke { at: (s.a[1 - k] + s.b[1 - k]) / 2.0, from: s.a[k].min(s.b[k]), to: s.a[k].max(s.b[k]) };
            if d[1].abs() <= long * 0.001 {
                along.push(stroke(0));
            } else if d[0].abs() <= long * 0.001 {
                across.push(stroke(1));
            }
        }
        let limits = |k: usize| (reach.min_mm[k] - far, reach.max_mm[k] + far);
        // Not finer than what gives a million of places to the longest line.
        let step = |k: usize| (height * 20.0).max((limits(k).1 - limits(k).0) / 20_000.0);
        Some(Grid { across: Strokes::new(across, step(1), limits(1)), along: Strokes::new(along, step(0), limits(0)) })
    }

    /// The smallest closed rectangle around a point. Lines that end inside it, such as one under a word, are passed over.
    pub fn cell(&self, p: [f64; 2], height: f64) -> Option<Cell> {
        let loose = height * LOOSE;
        let mut min = [self.across.next(p[0], p[1], false, loose)?, self.along.next(p[1], p[0], false, loose)?];
        let mut max = [self.across.next(p[0], p[1], true, loose)?, self.along.next(p[1], p[0], true, loose)?];
        for _ in 0..40 {
            if max[0] - min[0] > height * WIDEST || max[1] - min[1] > height * HIGHEST {
                return None;
            }
            if !self.across.cover(min[0], min[1], max[1], loose) {
                min[0] = self.across.next(min[0], p[1], false, loose)?;
            } else if !self.across.cover(max[0], min[1], max[1], loose) {
                max[0] = self.across.next(max[0], p[1], true, loose)?;
            } else if !self.along.cover(min[1], min[0], max[0], loose) {
                min[1] = self.along.next(min[1], p[0], false, loose)?;
            } else if !self.along.cover(max[1], min[0], max[0], loose) {
                max[1] = self.along.next(max[1], p[0], true, loose)?;
            } else {
                let fits = (0..2).all(|k| max[k] - min[k] >= height * NARROWEST);
                return fits.then_some(Cell { min, max });
            }
        }
        None
    }

    /// The cells beyond a side, from the left or from the bottom. `k` is the direction across the side.
    fn beyond(&self, cell: &Cell, k: usize, forward: bool, height: f64) -> Vec<Cell> {
        let aside = height * ASIDE;
        let at = if forward { cell.max[k] + aside } else { cell.min[k] - aside };
        let mut along = cell.min[1 - k] + aside;
        let mut out = Vec::new();
        while along < cell.max[1 - k] {
            let p = if k == 0 { [at, along] } else { [along, at] };
            match self.cell(p, height) {
                Some(next) => {
                    along = along.max(next.max[1 - k]) + aside;
                    out.push(next);
                }
                None => along += height,
            }
        }
        out
    }

    /// All the cells that can be reached from this one.
    pub fn piece(&self, first: Cell, height: f64) -> Piece {
        let place = |c: &Cell| ((c.middle()[0] / height / LOOSE / 2.0).round() as i64, (c.middle()[1] / height / LOOSE / 2.0).round() as i64);
        let mut known: std::collections::HashSet<(i64, i64)> = [place(&first)].into();
        let mut cells = vec![first];
        let mut at = 0;
        while at < cells.len() && cells.len() < MOST {
            let cell = cells[at];
            for (k, forward) in [(0, false), (0, true), (1, false), (1, true)] {
                for next in self.beyond(&cell, k, forward, height) {
                    let (x, y) = place(&next);
                    // Rounding may put the same cell into a neighbouring place.
                    let same = (-1..=1).any(|i| (-1..=1).any(|j| known.contains(&(x + i, y + j))));
                    if !same {
                        known.insert((x, y));
                        cells.push(next);
                    }
                }
            }
            at += 1;
        }
        Piece { cells, text_mm: height }
    }

    /// The pieces of the whole drawing.
    pub fn pieces(&self, scene: &Scene) -> Vec<Piece> {
        let mut out: Vec<Piece> = Vec::new();
        let mut boxes: Vec<Extents> = Vec::new();
        // The least letters see the narrowest cells.
        let mut seeds: Vec<&Note> = notes(scene).collect();
        seeds.sort_by(|a, b| a.height_mm.total_cmp(&b.height_mm));
        for note in seeds {
            let at = note.frame.middle;
            let known = out.iter().zip(&boxes).any(|(piece, all)| all.has(at) && piece.cells.iter().any(|c| c.has(at)));
            if known {
                continue;
            }
            if let Some(cell) = self.cell(at, note.height_mm) {
                let piece = self.piece(cell, note.height_mm);
                boxes.extend(Cell::join(piece.cells.iter().copied()));
                out.push(piece);
            }
        }
        out
    }
}

/// The cells again as pieces, after some were taken out of them.
pub fn apart(cells: Vec<Cell>, loose: f64) -> Vec<Vec<Cell>> {
    let mut left = cells;
    let mut out = Vec::new();
    while let Some(first) = left.pop() {
        let mut piece = vec![first];
        let mut at = 0;
        while at < piece.len() {
            let c = piece[at];
            let beside = |o: &Cell| {
                let common = |k: usize| c.max[k].min(o.max[k]) - c.min[k].max(o.min[k]);
                let (x, y) = (common(0), common(1));
                x > loose && y >= -loose || y > loose && x >= -loose
            };
            let (near, rest): (Vec<Cell>, Vec<Cell>) = left.into_iter().partition(beside);
            piece.extend(near);
            left = rest;
            at += 1;
        }
        out.push(piece);
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::TextItem;
    use crate::art::Frame;
    use crate::scene::Segment;

    fn segment(a: [f64; 2], b: [f64; 2]) -> Segment {
        Segment { a, b, layer: "0".into(), block: None, hatch: false }
    }

    fn note(at: [f64; 2], text: &str) -> Note {
        let frame = Frame { middle: at, along: [1.0, 0.0], width_mm: 2.0 * text.chars().count() as f64, height_mm: 2.5 };
        Note { item: TextItem { at_mm: at, layer: "0".into(), text: text.into() }, height_mm: 2.5, frame, lines: Vec::new() }
    }

    /// Two rows of 8 and 16 mm, columns of 15, 60 and 20 mm; the second line stops at the last column, whose cell is one.
    fn table() -> Scene {
        let mut segments: Vec<Segment> = [0.0, 24.0].into_iter().map(|y| segment([0.0, y], [95.0, y])).collect();
        // The middle line is drawn piece by piece.
        segments.extend([(0.0, 15.0), (15.0, 40.0), (40.0, 75.0)].map(|(a, b)| segment([a, 16.0], [b, 16.0])));
        segments.extend([0.0, 15.0, 75.0, 95.0].map(|x| segment([x, 24.0], [x, 0.0])));
        // A line under a word.
        segments.push(segment([20.0, 6.0], [40.0, 6.0]));
        let mut scene = Scene::default();
        scene.segments = segments;
        scene.notes = vec![note([7.0, 20.0], "No."), note([30.0, 8.0], "Wall"), note([200.0, 200.0], "Plan")];
        scene
    }

    #[test]
    fn cells_are_found_around_texts_and_beside_one_another() {
        let scene = table();
        let grid = Grid::new(&scene).unwrap();
        let cell = |x: f64, y: f64| grid.cell([x, y], 2.5).map(|c| (c.min, c.max));
        assert_eq!(cell(30.0, 8.0), Some(([15.0, 0.0], [75.0, 16.0])), "the line under the word does not close anything");
        assert_eq!(cell(85.0, 20.0), Some(([75.0, 0.0], [95.0, 24.0])));
        assert_eq!((cell(200.0, 200.0), cell(-5.0, 8.0)), (None, None));
        let pieces = grid.pieces(&scene);
        assert_eq!(pieces.iter().map(|p| p.cells.len()).collect::<Vec<_>>(), [5]);
        let below = apart(pieces[0].cells.iter().copied().filter(|c| c.max[1] <= 16.0).collect(), 0.3);
        assert_eq!(below.iter().map(Vec::len).collect::<Vec<_>>(), [2]);
        // Without the first column nothing holds the rows of the last one together with it.
        let far = apart(pieces[0].cells.iter().copied().filter(|c| c.min[0] != 15.0).collect(), 0.3);
        assert_eq!(far.len(), 2);
    }
}
