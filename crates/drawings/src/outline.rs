//! Which walls part the rooms from the street. The walls with their openings shut are laid on a grid, and the street is
//! all that can be reached from beyond the plan. Where the walls do not close, both sides are the street and nothing is
//! said.

use archi_core::model::Side;

use crate::Extents;
use crate::columns::Post;
use crate::scene::Area;
use crate::walls::{Wall, cross, sub};

#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Stands {
    /// The street is on this side, rooms are on the other one.
    Outer(Side),
    /// Rooms are on both sides.
    Inner,
}

const CELL_MM: f64 = 100.0;
/// A cell as large as this would hide a narrow room.
const LARGEST_CELL_MM: f64 = 250.0;
/// Cells along the longer side of the grid.
const MOST_CELLS: f64 = 4000.0;
/// So much of a side must look at the street; the rest is a niche.
const MOSTLY: f64 = 0.9;

#[derive(Clone, Copy, PartialEq)]
enum Cell {
    Room,
    Wall,
    Street,
}

struct Grid {
    low: [f64; 2],
    cell: f64,
    size: [usize; 2],
    cells: Vec<Cell>,
}

impl Grid {
    /// None when there is nothing to lay out or it is too large.
    fn new(walls: &[Wall], posts: &[Post], bodies: &[Area]) -> Option<Self> {
        let ends: Vec<[f64; 2]> = walls.iter().flat_map(|w| [w.start, w.end].map(|t| [w.offs.0, w.offs.1].map(|off| w.axis.point(t, off)))).flatten().collect();
        let edge = |k: usize, pick: fn(f64, f64) -> f64| ends.iter().map(|p| p[k]).reduce(pick);
        let (low, high) = ([edge(0, f64::min)?, edge(1, f64::min)?], [edge(0, f64::max)?, edge(1, f64::max)?]);
        let cell = CELL_MM.max((high[0] - low[0]).max(high[1] - low[1]) / MOST_CELLS);
        if cell > LARGEST_CELL_MM {
            return None;
        }
        // Three free cells around: a probe goes a cell and a half away from a wall.
        let size = [0, 1].map(|k| ((high[k] - low[k]) / cell) as usize + 7);
        let mut grid = Self { low: low.map(|v| v - 3.0 * cell), cell, size, cells: vec![Cell::Room; size[0] * size[1]] };
        for w in walls {
            for t in steps(w.start, w.end, cell / 2.0) {
                for off in steps(w.offs.0, w.offs.1, cell / 2.0) {
                    let i = grid.index(w.axis.point(t, off));
                    grid.cells[i] = Cell::Wall;
                }
            }
        }
        // The columns that stand between the ends of the walls.
        for bar in posts.iter().map(Post::bar) {
            let d = sub(bar.b, bar.a);
            let long = d[0].hypot(d[1]).max(1e-9);
            let u = d.map(|v| v / long);
            for t in steps(0.0, long, cell / 2.0) {
                for off in steps(-bar.half, bar.half, cell / 2.0) {
                    let p = [bar.a[0] + u[0] * t - u[1] * off, bar.a[1] + u[1] * t + u[0] * off];
                    if (0..2).all(|k| p[k] >= low[k] && p[k] <= high[k]) {
                        let i = grid.index(p);
                        grid.cells[i] = Cell::Wall;
                    }
                }
            }
        }
        for body in bodies {
            let Some(around) = Extents::of(body.loops.iter().flatten().copied()) else { continue };
            for x in steps(around.min_mm[0].max(low[0]), around.max_mm[0].min(high[0]), cell / 2.0) {
                for y in steps(around.min_mm[1].max(low[1]), around.max_mm[1].min(high[1]), cell / 2.0).filter(|&y| body.has([x, y])) {
                    let i = grid.index([x, y]);
                    grid.cells[i] = Cell::Wall;
                }
            }
        }
        grid.flood();
        Some(grid)
    }

    fn index(&self, p: [f64; 2]) -> usize {
        let [x, y] = [0, 1].map(|k| (((p[k] - self.low[k]) / self.cell) as usize).min(self.size[k] - 1));
        y * self.size[0] + x
    }

    fn flood(&mut self) {
        let [wide, high] = self.size;
        let mut next = vec![0];
        while let Some(i) = next.pop() {
            if self.cells[i] != Cell::Room {
                continue;
            }
            self.cells[i] = Cell::Street;
            let (x, y) = (i % wide, i / wide);
            next.extend([(x > 0).then(|| i - 1), (x + 1 < wide).then_some(i + 1), (y > 0).then(|| i - wide), (y + 1 < high).then_some(i + wide)].into_iter().flatten());
        }
    }

    /// How much of the street and of rooms is seen from the wall at this offset from its axis.
    fn seen(&self, walls: &[Wall], w: &Wall, off: f64) -> (usize, usize) {
        // In a sharp corner the way to that place goes through the other wall.
        let near = |t: &f64| !walls.iter().any(|o| !std::ptr::eq(o, w) && meet([w.point(*t), w.axis.point(*t, off)], [o.point(o.start), o.point(o.end)]));
        let seen: Vec<Cell> = steps(w.start, w.end, self.cell).filter(near).map(|t| self.cells[self.index(w.axis.point(t, off))]).collect();
        let count = |what: Cell| seen.iter().filter(|c| **c == what).count();
        (count(Cell::Street), count(Cell::Room))
    }
}

/// Do two segments cross or touch?
fn meet(a: [[f64; 2]; 2], b: [[f64; 2]; 2]) -> bool {
    let apart = |k: usize| a[0][k].max(a[1][k]) < b[0][k].min(b[1][k]) || b[0][k].max(b[1][k]) < a[0][k].min(a[1][k]);
    let sides = |a: [[f64; 2]; 2], b: [[f64; 2]; 2]| b.map(|p| cross(sub(a[1], a[0]), sub(p, a[0])));
    let parted = |[p, q]: [f64; 2]| p * q > 0.0;
    !apart(0) && !apart(1) && !parted(sides(a, b)) && !parted(sides(b, a))
}

/// From one number to another by equal steps no longer than this, both ends included.
fn steps(from: f64, to: f64, step: f64) -> impl Iterator<Item = f64> {
    let count = ((to - from) / step).ceil().max(1.0);
    (0..=count as usize).map(move |i| from + (to - from) * i as f64 / count)
}

/// `bodies` are hatched like walls and became none.
pub fn stands(walls: &[Wall], posts: &[Post], bodies: &[Area]) -> Vec<Option<Stands>> {
    let Some(grid) = Grid::new(walls, posts, bodies) else { return vec![None; walls.len()] };
    let of = |w: &Wall| {
        let aside = 1.5 * grid.cell;
        let (right, left) = (grid.seen(walls, w, w.offs.0 - aside), grid.seen(walls, w, w.offs.1 + aside));
        let open = |(street, room): (usize, usize)| street > 0 && street as f64 >= MOSTLY * (street + room) as f64;
        let shut = |(street, room): (usize, usize)| street == 0 && room > 0;
        match () {
            _ if open(left) && shut(right) => Some(Stands::Outer(Side::Left)),
            _ if open(right) && shut(left) => Some(Stands::Outer(Side::Right)),
            _ if shut(left) && shut(right) => Some(Stands::Inner),
            _ => None,
        }
    };
    walls.iter().map(of).collect()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::walls::Axis;

    /// A wall 200 thick along x or y, by its ends and the place of its middle.
    fn wall(along_x: bool, from: f64, to: f64, at: f64) -> Wall {
        let (u, n, at) = if along_x { ([1.0, 0.0], [0.0, 1.0], at) } else { ([0.0, 1.0], [-1.0, 0.0], -at) };
        Wall { dir: 0, axis: Axis { u, n }, offs: (at - 100.0, at + 100.0), cuts: vec![], hatched: false, start: from, end: to, gaps: vec![], pieces: vec![], reach: (0.0, 0.0), layer: String::new(), hatches: vec![], near: vec![] }
    }

    #[test]
    fn nothing_is_said_when_the_grid_would_be_too_rough() {
        let with_far = |at: f64| stands(&[wall(true, 0.0, 5000.0, 0.0), wall(true, 0.0, 5000.0, 4000.0), wall(false, 0.0, 4000.0, 0.0), wall(false, 0.0, 4000.0, 5000.0), wall(true, 0.0, 5000.0, at)], &[], &[]);
        let outer = |side| Some(Stands::Outer(side));
        assert_eq!(with_far(900_000.0), [outer(Side::Right), outer(Side::Left), outer(Side::Left), outer(Side::Right), None]);
        assert!(with_far(1_100_000.0).iter().all(Option::is_none));
    }
}
