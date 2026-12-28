//! Empty boxes between hatched bodies. Where the walls are hatched, such a box is no wall: its faces are the lines of a
//! window or of a door, drawn from jamb to jamb.

use super::faces::{Axis, Drawing};
use super::joins::{Wall, crossing};
use super::pairing::Band;
use super::{Aside, EPS, Else, Proof, REBATE_MM, SLOP_MM, Signs, WIDE_GAP_MM, subtract, union};
use crate::columns::Post;

/// A narrower box is a niche or a duct.
const LEAST_MM: f64 = 300.0;
/// Partitions may be drawn without a hatch. They are, when so much of them stands elsewhere.
const BARE_MM: f64 = 3000.0;
/// A box is about as thick as the wall in which it stands.
const AS_THICK: f64 = 0.6;
/// So far behind the end of a hatched body it is looked for, and no wall is so thick.
const BEHIND_MM: [f64; 2] = [15.0, 40.0];
const THICKEST_MM: f64 = 1500.0;
/// A hatch ends so close to the jamb.
const NEAR_MM: f64 = 50.0;
/// Between the side of a wall and an opening so much of the other wall may stand with no more than a corner of it hatched.
const NIB_MM: f64 = 250.0;

/// What stands at an end of a box.
#[derive(Clone, Copy, PartialEq)]
enum End {
    /// The end of a hatched body that goes on along the box, and the station where its jamb is drawn.
    Jamb(f64),
    /// The side of another hatched body.
    Side(f64),
    Nothing,
}

/// A stretch of a body without a hatch.
struct Bare {
    band: usize,
    t: (f64, f64),
    ends: [End; 2],
}

impl Bare {
    fn long(&self) -> f64 {
        self.t.1 - self.t.0
    }

    fn jambs(&self) -> usize {
        self.ends.iter().filter(|e| matches!(e, End::Jamb(_))).count()
    }

    fn is_shut(&self) -> bool {
        self.jambs() > 0 && !self.ends.contains(&End::Nothing)
    }
}

/// Whether both bodies lie on one line.
fn in_line(a: (f64, f64), b: (f64, f64)) -> bool {
    a.1.min(b.1) - a.0.max(b.0) >= 0.5 * (a.1 - a.0).min(b.1 - b.0)
}

/// The stretches of a body where one of its layers at least is hatched.
fn solid(drawing: &Drawing, band: &Band) -> Vec<(f64, f64)> {
    let faces: Vec<f64> = [band.offs.0].into_iter().chain(band.cuts.iter().copied()).chain([band.offs.1]).collect();
    let along = |w: &[f64]| band.pieces.iter().flat_map(|p| drawing.along(&drawing.dirs[band.dir], (w[0] + w[1]) / 2.0, *p)).collect::<Vec<_>>();
    union(faces.windows(2).flat_map(along).collect())
}

/// How thick the hatched body is that takes a half at least of this one at a station.
fn body(drawing: &Drawing, band: &Band, t: f64) -> Option<f64> {
    let axis = &drawing.dirs[band.dir];
    let across = Axis { u: axis.n, n: axis.u.map(|v| -v) };
    let pieces = drawing.along(&across, -t, (band.offs.0 - THICKEST_MM, band.offs.1 + THICKEST_MM));
    let takes = |group: &&[(f64, f64)]| group.iter().map(|p| (p.1.min(band.offs.1) - p.0.max(band.offs.0)).max(0.0)).sum::<f64>() >= 0.5 * band.thickness();
    pieces.chunk_by(|a, b| b.0 - a.1 <= SLOP_MM).find(takes).map(|group| group[group.len() - 1].1 - group[0].0)
}

/// The stretches of a body that others take where they cross it.
fn crossed<'a>(drawing: &Drawing, band: &Band, others: impl Iterator<Item = &'a Band>) -> Vec<(f64, f64)> {
    let across = |other: &'a Band| {
        let (meeting, s, reach) = crossing((&drawing.dirs[band.dir], band.offs), (&drawing.dirs[other.dir], other.offs))?;
        let meets = other.pieces.iter().any(|p| s >= p.0 - reach && s <= p.1 + reach);
        meets.then_some((meeting.t - meeting.half, meeting.t + meeting.half))
    };
    others.filter(|o| o.dir != band.dir).filter_map(across).collect()
}

/// Takes the boxes out of the bodies. `short` are the hatched bodies that are never longer than they are thick. A box in which
/// a window or a door is drawn is its frame.
pub fn take(drawing: &Drawing, bands: &mut Vec<Band>, short: &[Band], posts: &[Post], signs: &Signs) -> Vec<Aside> {
    let hatched: Vec<(&Band, Vec<(f64, f64)>)> = bands.iter().chain(short).filter(|b| b.hatched).map(|b| (b, solid(drawing, b))).collect();
    if hatched.is_empty() {
        return Vec::new();
    }
    let mut bare: Vec<Bare> = Vec::new();
    for (i, band) in bands.iter().enumerate() {
        let (axis, wall) = (&drawing.dirs[band.dir], Wall::of(drawing, band));
        let sides = crossed(drawing, band, hatched.iter().map(|h| h.0));
        let goes_on = |other: &Band| {
            let (thin, thick) = (band.thickness().min(other.thickness()), band.thickness().max(other.thickness()));
            other.dir == band.dir && !std::ptr::eq(other, band) && in_line(other.offs, band.offs) && thin >= AS_THICK * thick
        };
        let along: Vec<(f64, f64)> = hatched.iter().filter(|h| goes_on(h.0)).flat_map(|h| &h.1).copied().collect();
        // Whether something hatched lies in this stretch.
        let is_touched = |stretch: (f64, f64)| {
            let within = |v: f64, (from, to): (f64, f64)| v > from && v < to;
            let middles = drawing.solids.iter().map(|(e, _)| [0, 1].map(|k| (e.min_mm[k] + e.max_mm[k]) / 2.0));
            middles.into_iter().any(|p| within(axis.t(p), stretch) && within(axis.off(p), band.offs))
        };
        let end = |k: usize, t: f64| {
            let ends = |list: &[(f64, f64)]| list.iter().any(|s| (if k == 0 { s.1 } else { s.0 } - t).abs() <= REBATE_MM);
            let behind = BEHIND_MM.map(|far| body(drawing, band, if k == 0 { t - far } else { t + far }));
            let (is_behind, is_alike) = (behind.iter().any(Option::is_some), behind.iter().flatten().any(|thick| band.thickness() >= AS_THICK * thick));
            let far = |at: &f64| if k == 0 { at - t } else { t - at };
            let jambs = (signs.jambs)(&wall, if k == 0 { (t - NEAR_MM, t + NIB_MM) } else { (t - NIB_MM, t + NEAR_MM) });
            let near = jambs.iter().copied().filter(|at| far(at) <= NEAR_MM).min_by(|a, b| far(a).abs().total_cmp(&far(b).abs()));
            let next = || jambs.iter().copied().filter(|at| far(at) > NEAR_MM).min_by(|a, b| far(a).total_cmp(&far(b)));
            match near.filter(|_| is_alike) {
                Some(at) => End::Jamb(at),
                // Inside of a hatched body that is a place left for a text.
                None if ends(&along) && !band.hatched => End::Jamb(t),
                None if ends(&sides) || is_behind => next().filter(|at| is_touched((t.min(*at), t.max(*at)))).map_or(End::Side(t), End::Jamb),
                None => End::Nothing,
            }
        };
        let full = if band.hatched { solid(drawing, band) } else { Vec::new() };
        bare.extend(band.pieces.iter().flat_map(|p| subtract(*p, &full)).map(|t| {
            let fits = (LEAST_MM..=WIDE_GAP_MM + EPS).contains(&(t.1 - t.0));
            Bare { band: i, t, ends: if fits { [end(0, t.0), end(1, t.1)] } else { [End::Nothing; 2] } }
        }));
    }
    let thick = |b: &Bare| bands[b.band].thickness();
    // With the side of another wall at one of its ends it may be a partition as well.
    let is_partition = |one: &Bare| {
        let alike = bare.iter().filter(|b| !bands[b.band].hatched && !b.is_shut() && (thick(b) - thick(one)).abs() <= SLOP_MM);
        !bands[one.band].hatched && one.jambs() < 2 && alike.map(Bare::long).sum::<f64>() >= BARE_MM
    };
    let mut out: Vec<(usize, Aside)> = Vec::new();
    for b in bare.iter().filter(|b| b.is_shut() && !is_partition(b)) {
        let (band, axis) = (&bands[b.band], &drawing.dirs[bands[b.band].dir]);
        let [from, to] = b.ends.map(|e| if let End::Jamb(t) | End::Side(t) = e { t } else { f64::NAN });
        let taken: Vec<(f64, f64)> = crossed(drawing, band, bands.iter()).into_iter().chain(posts.iter().filter_map(|p| p.takes(axis, band.offs))).collect();
        let free: f64 = subtract((from, to), &taken).iter().map(|p| p.1 - p.0).sum();
        if free < LEAST_MM || to - from > WIDE_GAP_MM + EPS {
            continue;
        }
        let wall = Wall::of(drawing, band);
        let what = match (signs.in_break)(&wall, from, to, Proof::Inside) {
            true if band.hatched => Else::Marked,
            true => Else::Frame,
            false => Else::Opening,
        };
        // A column has a hatch of its own.
        if what != Else::Opening || !(signs.other)(axis.point((from + to) / 2.0, wall.middle())) {
            out.push((b.band, Aside { dir: band.dir, offs: band.offs, t: (from, to), what }));
        }
    }
    for (i, aside) in &out {
        let pieces = std::mem::take(&mut bands[*i].pieces);
        bands[*i].pieces = pieces.into_iter().flat_map(|p| subtract(p, &[aside.t])).collect();
    }
    bands.retain(|b| !b.pieces.is_empty());
    out.into_iter().map(|o| o.1).collect()
}

/// Whether a break of a wall is such a box, or several of them side by side.
pub fn fill(boxes: &[Aside], wall: &Wall, (from, to): (f64, f64)) -> bool {
    let own: Vec<(f64, f64)> = boxes.iter().filter(|b| b.dir == wall.dir && in_line(b.offs, wall.offs)).map(|b| b.t).collect();
    let free: f64 = subtract((from, to), &own).iter().map(|p| p.1 - p.0).sum();
    to > from && free <= (2.0 * REBATE_MM).min(0.2 * (to - from))
}
