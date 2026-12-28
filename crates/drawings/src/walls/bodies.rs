//! Every hatched body must be part of a wall or of a column; whatever is not goes to the doubts and still closes the rooms.

use super::faces::Drawing;
use super::{Doubt, Wall, subtract, union};
use crate::Extents;
use crate::columns::Post;
use crate::rooms::Bar;
use crate::scene::Area;

/// The bodies are looked through along lines so far apart.
const STEP_MM: f64 = 50.0;
/// A hatch may go so far beyond the faces of its wall.
const LOOSE_MM: f64 = 15.0;
/// Smaller and thinner pieces are unevenness of the drawing: a pier may be a little thicker than its window.
const LEAST_MM: f64 = 60.0;
const LEAST_M2: f64 = 0.02;

/// A place of a body that no wall takes.
struct Rest {
    around: Extents,
    mm2: f64,
    /// The length of its longest piece with the middle of it.
    longest: (f64, [f64; 2]),
    /// The last row that it is in, with its piece there.
    last: (usize, (f64, f64)),
}

/// Closed lines around a figure and around its holes, with their box.
type Figure = (Extents, Vec<Vec<[f64; 2]>>);

/// Where a line at this height is inside the figure.
fn spans(loops: &[Vec<[f64; 2]>], y: f64) -> Vec<(f64, f64)> {
    let sides = loops.iter().flat_map(|l| (0..l.len()).map(move |i| (l[i], l[(i + 1) % l.len()])));
    let mut at: Vec<f64> = sides.filter(|(a, b)| (a[1] > y) != (b[1] > y)).map(|(a, b)| a[0] + (y - a[1]) / (b[1] - a[1]) * (b[0] - a[0])).collect();
    at.sort_by(f64::total_cmp);
    at.as_chunks::<2>().0.iter().map(|p| (p[0], p[1])).collect()
}

/// The corners of a bar that is a little larger on every side.
fn grown(bar: &Bar) -> Option<Vec<[f64; 2]>> {
    let d = [bar.b[0] - bar.a[0], bar.b[1] - bar.a[1]];
    let long = d[0].hypot(d[1]);
    let (u, half) = (d.map(|v| v / long), bar.half + LOOSE_MM);
    let corner = |p: [f64; 2], along: f64, across: f64| [p[0] + u[0] * along - u[1] * across, p[1] + u[1] * along + u[0] * across];
    (long > 0.0).then(|| vec![corner(bar.a, -LOOSE_MM, -half), corner(bar.b, LOOSE_MM, -half), corner(bar.b, LOOSE_MM, half), corner(bar.a, -LOOSE_MM, half)])
}

/// The parts of hatched bodies that are neither walls nor columns, cut out of the bodies.
pub fn left(drawing: &Drawing, walls: &[Wall], posts: &[Post], thickest: f64, doubts: &mut Vec<Doubt>) -> Vec<Area> {
    let of_walls = walls.iter().map(|w| Bar { a: w.point(w.start - w.reach.0), b: w.point(w.end + w.reach.1), half: w.thickness() / 2.0 });
    let known: Vec<Figure> = of_walls.chain(posts.iter().map(Post::bar)).filter_map(|b| grown(&b)).filter_map(|c| Some((Extents::of(c.iter().copied())?, vec![c]))).collect();
    let mut out = Vec::new();
    for (around, area) in &drawing.solids {
        let near: Vec<&Figure> = known.iter().filter(|(k, _)| (0..2).all(|i| k.min_mm[i] <= around.max_mm[i] && k.max_mm[i] >= around.min_mm[i])).collect();
        let high = around.max_mm[1] - around.min_mm[1];
        let rows = (high / STEP_MM).ceil().max(1.0);
        let step = high / rows;
        let mut whole = 0.0;
        let mut found: Vec<Rest> = Vec::new();
        for row in 0..rows as usize {
            let y = around.min_mm[1] + (row as f64 + 0.5) * step;
            let taken = union(near.iter().filter(|(k, _)| k.min_mm[1] < y && k.max_mm[1] > y).flat_map(|(_, corners)| spans(corners, y)).collect());
            for span in spans(&area.loops, y) {
                whole += (span.1 - span.0) * step;
                for piece in subtract(span, &taken) {
                    let long = piece.1 - piece.0;
                    let own = Extents { min_mm: [piece.0, y - step / 2.0], max_mm: [piece.1, y + step / 2.0] };
                    let place = (long, [(piece.0 + piece.1) / 2.0, y]);
                    let above = |r: &&mut Rest| r.last.0 + 1 >= row && r.last.1.0 < piece.1 && r.last.1.1 > piece.0;
                    match found.iter_mut().find(above) {
                        Some(rest) => {
                            rest.around.add(own.min_mm);
                            rest.around.add(own.max_mm);
                            rest.mm2 += long * step;
                            rest.last = (row, piece);
                            if long > rest.longest.0 {
                                rest.longest = place;
                            }
                        }
                        None => found.push(Rest { around: own, mm2: long * step, longest: place, last: (row, piece) }),
                    }
                }
            }
        }
        // A hatched floor or a slab is wider than any wall.
        let sides = area.loops.iter().flat_map(|l| (0..l.len()).map(move |i| (l[i], l[(i + 1) % l.len()])));
        let around_it: f64 = sides.map(|(a, b)| (a[0] - b[0]).hypot(a[1] - b[1])).sum();
        if 2.0 * whole > thickest * around_it {
            continue;
        }
        let is_body = |r: &Rest| {
            let long = (0..2).map(|k| r.around.max_mm[k] - r.around.min_mm[k]).fold(0.0, f64::max);
            r.mm2 >= LEAST_M2 * 1e6 && r.mm2 >= LEAST_MM * long
        };
        for rest in found.into_iter().filter(is_body) {
            let middle = [0, 1].map(|k| (rest.around.min_mm[k] + rest.around.max_mm[k]) / 2.0);
            let at = if area.has(middle) { middle } else { rest.longest.1 };
            doubts.push(Doubt::new(at, &area.how.layer, "hatched like a wall, but read neither as a wall nor as a column: the body has a complex shape or is shorter than its thickness"));
            let mut place = rest.around;
            place.min_mm = place.min_mm.map(|v| v - STEP_MM);
            place.max_mm = place.max_mm.map(|v| v + STEP_MM);
            let loops = area.loops.iter().map(|l| place.polygon(l)).filter(|l| l.len() > 2).collect();
            out.push(Area { how: area.how.clone(), loops, bounds: area.bounds.clone() });
        }
    }
    out
}
