//! Axes of a building: lines with a number or a letter in a circle at the end.

use serde::Serialize;

use crate::round;
use crate::scene::{Scene, Segment};
use crate::walls::{cross, dot, sub};

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Axis {
    pub name: String,
    pub from_mm: [f64; 2],
    pub to_mm: [f64; 2],
}

/// Shares of the radius: how far from the circle its line may end and how far aside from the middle it may point.
const TOUCH: f64 = 0.15;
const ASIDE: f64 = 0.1;
/// Breaks of one axis are not longer.
const BREAK_MM: f64 = 5000.0;
/// Pieces of one line lie so exactly on it.
const STRAIGHT_MM: f64 = 1.0;
/// The line of an axis is so many radii long at least when other axes are drawn in larger circles: a mark of a door in its
/// small circle has a short line too.
const LONG: f64 = 12.0;
const SMALLER: f64 = 0.8;

/// A circle with a name in it.
struct Bubble<'a> {
    at: [f64; 2],
    radius: f64,
    name: &'a str,
}

/// `1`, `12*`, `A`, `B/1`, but not words, marks and sizes.
fn is_name(text: &str) -> bool {
    let head: String = text.chars().take_while(|c| c.is_alphanumeric()).collect();
    let tail = &text[head.len()..];
    let digits = head.chars().filter(char::is_ascii_digit).count();
    let letters = head.chars().count() - digits;
    let named = matches!((digits, letters), (1..=2, 0..=1) | (0, 1..=2));
    named && tail.chars().count() <= 3 && (tail.is_empty() || tail.starts_with(['*', '\'', '/', '.', '`', '’', '"']))
}

fn bubbles(scene: &Scene) -> Vec<Bubble<'_>> {
    let mut names: Vec<_> = scene.notes.iter().filter(|n| n.height_mm > 0.0 && !scene.is_hidden(&n.item.layer)).collect();
    names.sort_by(|a, b| a.item.at_mm[0].total_cmp(&b.item.at_mm[0]));
    let mut out: Vec<Bubble> = Vec::new();
    for (at, radius, layer) in &scene.circles {
        if scene.is_hidden(layer) || out.iter().any(|b| b.at == *at) {
            continue;
        }
        let from = names.partition_point(|n| n.item.at_mm[0] < at[0] - radius);
        let near = names[from..].iter().take_while(|n| n.item.at_mm[0] <= at[0] + radius);
        let mut inside = near.filter(|n| (n.item.at_mm[0] - at[0]).hypot(n.item.at_mm[1] - at[1]) <= *radius);
        // Two texts in a circle point to a detail on another sheet.
        let (Some(only), None) = (inside.next(), inside.next()) else { continue };
        let fits = (0.5..=4.0).contains(&(radius / only.height_mm));
        if fits && is_name(&only.item.text) {
            out.push(Bubble { at: *at, radius: *radius, name: &only.item.text });
        }
    }
    out
}

pub fn find(scene: &Scene) -> Vec<Axis> {
    let bubbles = bubbles(scene);
    if bubbles.is_empty() {
        return Vec::new();
    }
    let lines: Vec<&Segment> = scene.segments.iter().filter(|s| !s.hatch && !scene.is_hidden(&s.layer)).collect();
    let mut ends: Vec<([f64; 2], [f64; 2], &str)> = lines.iter().flat_map(|s| [(s.a, s.b, s.layer.as_str()), (s.b, s.a, s.layer.as_str())]).collect();
    ends.sort_by(|a, b| a.0[0].total_cmp(&b.0[0]));

    let mut out: Vec<Axis> = Vec::new();
    let mut radii: Vec<f64> = Vec::new();
    for b in &bubbles {
        let reach = b.radius * (1.0 + TOUCH);
        let from = ends.partition_point(|e| e.0[0] < b.at[0] - reach);
        let touching = ends[from..].iter().take_while(|e| e.0[0] <= b.at[0] + reach).filter_map(|&(near, far, layer)| {
            let (way, to_near) = (sub(far, near), sub(near, b.at));
            let long = way[0].hypot(way[1]);
            if long < 1.0 || ((to_near[0].hypot(to_near[1]) / b.radius) - 1.0).abs() > TOUCH || dot(way, to_near) <= 0.0 {
                return None;
            }
            let u = way.map(|v| v / long);
            (cross(u, sub(b.at, near)).abs() <= b.radius * ASIDE).then_some((near, u, long, layer))
        });
        let Some((start, u, long, layer)) = touching.max_by(|a, b| a.2.total_cmp(&b.2)) else { continue };
        // The other pieces of the same line, up to the next circle.
        let along = |p: [f64; 2]| dot(sub(p, start), u);
        let aside = |p: [f64; 2]| cross(u, sub(p, start)).abs();
        let stop = bubbles.iter().filter(|o| aside(o.at) <= o.radius * ASIDE).map(|o| along(o.at)).filter(|t| *t > 1.0).fold(f64::MAX, f64::min);
        let same = lines.iter().filter(|s| s.layer == layer && aside(s.a) <= STRAIGHT_MM && aside(s.b) <= STRAIGHT_MM);
        let mut pieces: Vec<(f64, f64)> = same.map(|s| (along(s.a), along(s.b))).map(|(a, b)| (a.min(b), a.max(b))).filter(|p| p.0 < stop).collect();
        pieces.sort_by(|a, b| a.0.total_cmp(&b.0));
        let end = pieces.into_iter().fold(long, |end, (a, b)| if a <= end + BREAK_MM { end.max(b) } else { end });
        let to = [0, 1].map(|k| start[k] + u[k] * end);
        // The same axis with a circle at its other end; one that lies behind this circle belongs to another plan.
        let known = out.iter().any(|a| {
            let ends = [a.from_mm, a.to_mm];
            let (low, high) = (along(ends[0]).min(along(ends[1])), along(ends[0]).max(along(ends[1])));
            a.name == b.name && ends.iter().all(|&p| aside(p) <= b.radius * ASIDE * 2.0) && low <= end + BREAK_MM && high > -b.radius
        });
        if !known {
            out.push(Axis { name: b.name.to_owned(), from_mm: start.map(round), to_mm: to.map(round) });
            radii.push(b.radius);
        }
    }
    let long = |a: &Axis, radius: f64| (a.to_mm[0] - a.from_mm[0]).hypot(a.to_mm[1] - a.from_mm[1]) >= radius * LONG;
    let usual = out.iter().zip(&radii).filter(|(a, r)| long(a, **r)).map(|(_, r)| *r).fold(0.0, f64::max);
    let mut radii = radii.into_iter();
    out.retain(|a| radii.next().is_some_and(|r| r >= usual * SMALLER || long(a, r)));
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn names_of_axes_are_short() {
        for name in ["1", "12", "A", "B/1", "3*", "AA", "1a", "2'"] {
            assert!(is_name(name), "{name}");
        }
        for other in ["", "123", "W-1", "Kitchen", "±0", "/2", "1:50", "A1A", "3600"] {
            assert!(!is_name(other), "{other}");
        }
    }
}
