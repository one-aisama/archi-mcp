//! What lies on the chosen layers, exactly: axes, columns, pipes, equipment and all else that is not a wall.

use std::collections::BTreeMap;

use serde::Serialize;

use crate::chains::Span;
use crate::file::Entity;
use crate::scene::{Corner, Place, corners};
use crate::{Extents, ReadError, art, hatch, round, text};

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Object {
    pub layer: String,
    #[serde(flatten)]
    pub shape: Shape,
    /// The outermost block it is a part of.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub in_block: Option<String>,
    /// What a file of a building model says about the element: its class, name, level, materials and properties.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub about: Option<serde_json::Map<String, serde_json::Value>>,
}

#[derive(Clone, Debug, PartialEq, Serialize)]
#[serde(tag = "kind", rename_all = "snake_case")]
pub enum Shape {
    Line {
        from_mm: [f64; 2],
        to_mm: [f64; 2],
    },
    /// Corners in their order.
    Polyline {
        points_mm: Vec<[f64; 2]>,
        closed: bool,
        /// Sides that are arcs.
        #[serde(skip_serializing_if = "Vec::is_empty")]
        arcs: Vec<ArcSide>,
        /// Only of a closed one.
        #[serde(skip_serializing_if = "Option::is_none")]
        area_m2: Option<f64>,
    },
    Circle {
        centre_mm: [f64; 2],
        radius_mm: f64,
    },
    /// Anticlockwise from one angle to the other.
    Arc {
        centre_mm: [f64; 2],
        radius_mm: f64,
        from_deg: f64,
        to_deg: f64,
    },
    /// An ellipse or a smooth curve by some of its points.
    Curve {
        points_mm: Vec<[f64; 2]>,
    },
    Point {
        at_mm: [f64; 2],
    },
    Text {
        at_mm: [f64; 2],
        text: String,
        height_mm: f64,
        #[serde(skip_serializing_if = "is_level")]
        turn_deg: f64,
    },
    Block {
        name: String,
        at_mm: [f64; 2],
        turn_deg: f64,
        /// Along its own axes; below zero when it is mirrored.
        #[serde(skip_serializing_if = "Option::is_none")]
        scale: Option<[f64; 2]>,
        #[serde(skip_serializing_if = "Option::is_none")]
        box_mm: Option<Extents>,
        /// Texts filled in for this insert by their tags, those that are not seen on the drawing as well.
        #[serde(skip_serializing_if = "BTreeMap::is_empty")]
        values: BTreeMap<String, String>,
        /// Objects of the chosen layers inside it, which are not listed.
        #[serde(skip_serializing_if = "crate::is_zero")]
        inside: usize,
    },
    Hatch {
        pattern: String,
        area_m2: f64,
        outlines_mm: Vec<Vec<[f64; 2]>>,
    },
    Dimension(Dimension),
    /// It is there, but its form is not read.
    Unread {
        at_mm: [f64; 2],
        what: String,
    },
}

/// The side of a polyline that begins at the corner number `side`, counted from zero, and goes through the point.
#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct ArcSide {
    pub side: usize,
    pub through_mm: [f64; 2],
}

/// A linear dimension: what is written on it and what it measures.
#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Dimension {
    pub from_mm: [f64; 2],
    pub to_mm: [f64; 2],
    /// Where the number stands.
    pub at_mm: [f64; 2],
    pub measured_mm: f64,
    /// As a person sees it.
    #[serde(skip_serializing_if = "String::is_empty")]
    pub written: String,
}

/// Points of a smooth curve or of an outline that are told.
const MOST_POINTS: usize = 40;

fn is_level(turn: &f64) -> bool {
    *turn == 0.0
}

impl Object {
    /// Whether any of it is inside the area.
    pub fn touches(&self, area: &Extents) -> bool {
        let line = |points: Vec<[f64; 2]>| !area.line(points).is_empty();
        let around = |mut points: Vec<[f64; 2]>| {
            points.extend(points.first().copied());
            line(points)
        };
        match &self.shape {
            Shape::Line { from_mm, to_mm } => line(vec![*from_mm, *to_mm]),
            Shape::Polyline { points_mm, closed: true, .. } => around(points_mm.clone()),
            Shape::Polyline { points_mm, .. } | Shape::Curve { points_mm } => line(points_mm.clone()),
            Shape::Circle { centre_mm, radius_mm } => line(turn(*centre_mm, *radius_mm, 0.0, 360.0)),
            Shape::Arc { centre_mm, radius_mm, from_deg, to_deg } => line(turn(*centre_mm, *radius_mm, *from_deg, *to_deg)),
            Shape::Point { at_mm } | Shape::Text { at_mm, .. } | Shape::Unread { at_mm, .. } => area.has(*at_mm),
            Shape::Block { at_mm, box_mm, .. } => match box_mm {
                Some(own) => (0..2).all(|k| own.min_mm[k] <= area.max_mm[k] && own.max_mm[k] >= area.min_mm[k]),
                None => area.has(*at_mm),
            },
            Shape::Hatch { outlines_mm, .. } => outlines_mm.iter().any(|l| around(l.clone())),
            Shape::Dimension(d) => line(vec![d.from_mm, d.to_mm]),
        }
    }
}

/// Points of an arc, anticlockwise.
fn turn(centre: [f64; 2], radius: f64, from: f64, to: f64) -> Vec<[f64; 2]> {
    let sweep = if to - from >= 360.0 { 360.0 } else { (to - from).rem_euclid(360.0) };
    let steps = art::steps(sweep);
    let angles = (0..=steps).map(|i| (from + sweep * i as f64 / steps as f64).to_radians());
    angles.map(|a| [centre[0] + radius * a.cos(), centre[1] + radius * a.sin()]).collect()
}

/// The form of a simple object. `world` takes the coordinates of the drawing, `own` those of the plane of the object,
/// which is seen "from below" when it is mirrored. None for what has no form of its own.
pub fn shape(e: &Entity, world: Place, own: Place) -> Result<Option<Shape>, ReadError> {
    let at = |p: [f64; 2]| world.point(p).map(round);
    Ok(Some(match e.kind.as_str() {
        "LINE" => Shape::Line { from_mm: at(e.point(10)?), to_mm: at(e.point(11)?) },
        "POINT" => Shape::Point { at_mm: at(e.point(10)?) },
        "LWPOLYLINE" | "POLYLINE" => {
            let (corners, closed) = corners(e)?;
            polyline(&corners, closed, own)
        }
        "LEADER" => Shape::Polyline { points_mm: art::vertices(e, 10).into_iter().map(at).collect(), closed: false, arcs: Vec::new(), area_m2: None },
        "SOLID" | "TRACE" | "3DFACE" => {
            let place = if e.kind == "3DFACE" { world } else { own };
            let mut corners: Vec<Corner> = art::outline(e).into_iter().map(Corner::plain).collect();
            corners.pop();
            corners.dedup_by(|a, b| a.at == b.at);
            polyline(&corners, true, place)
        }
        "CIRCLE" | "ARC" => round_one(e, own)?,
        "ELLIPSE" | "SPLINE" => match if e.kind == "ELLIPSE" { art::ellipse(e) } else { art::spline(e) } {
            Some(points) => Shape::Curve { points_mm: some(points).into_iter().map(at).collect() },
            None => return Ok(None),
        },
        "TEXT" | "ATTRIB" | "ATTDEF" | "MTEXT" => {
            let long = e.kind == "MTEXT";
            let place = if long { world } else { own };
            let text = if long { text::mtext(&e.long_text()) } else { text::plain(e.text(1).unwrap_or_default()) };
            if text.is_empty() {
                return Ok(None);
            }
            let along = match (long && e.has(11)).then(|| e.point(11)).transpose()? {
                Some(direction) => direction,
                None => {
                    let turn = e.or(50, 0.0)?.to_radians();
                    [turn.cos(), turn.sin()]
                }
            };
            Shape::Text { at_mm: place.point(e.point(10)?).map(round), text, height_mm: round(e.or(40, 0.0)? * place.growth()), turn_deg: degrees(place.vector(along)) }
        }
        "HATCH" => match hatch::read(e) {
            Ok(body) => {
                let loops: Vec<Vec<[f64; 2]>> = body.loops.into_iter().map(|l| hatch::joined(l).into_iter().map(|p| own.point(p)).collect()).collect();
                let outlines_mm = loops.iter().map(|l| some(cornered(l)).into_iter().map(|p| p.map(round)).collect()).collect();
                Shape::Hatch { pattern: e.text(2).unwrap_or_default().to_owned(), area_m2: square_metres(area(&loops)), outlines_mm }
            }
            Err(_) => return Ok(None),
        },
        _ => return Ok(None),
    }))
}

fn polyline(corners: &[Corner], closed: bool, place: Place) -> Shape {
    let mut arcs = Vec::new();
    let mut inside = 0.0;
    for (i, c) in corners.iter().enumerate() {
        let next = corners[(i + 1) % corners.len()].at;
        let (a, b) = (c.at, next);
        inside += (a[0] * b[1] - b[0] * a[1]) / 2.0;
        if c.bulge.abs() <= 1e-9 || (i + 1 == corners.len() && !closed) {
            continue;
        }
        let chord = [b[0] - a[0], b[1] - a[1]];
        // The middle of an arc stands aside from the middle of its chord, to the right of the way when it goes anticlockwise.
        let through = [(a[0] + b[0] + chord[1] * c.bulge) / 2.0, (a[1] + b[1] - chord[0] * c.bulge) / 2.0];
        arcs.push(ArcSide { side: i, through_mm: place.point(through).map(round) });
        let sweep = 4.0 * c.bulge.atan();
        let radius = chord[0].hypot(chord[1]) * (1.0 + c.bulge * c.bulge) / (4.0 * c.bulge.abs());
        inside += radius * radius * (sweep - sweep.sin()) / 2.0;
    }
    let area_m2 = (closed && corners.len() > 1).then(|| square_metres(inside.abs() * place.growth().powi(2)));
    Shape::Polyline { points_mm: corners.iter().map(|c| place.point(c.at).map(round)).collect(), closed, arcs, area_m2 }
}

/// A circle or an arc stays itself only where both axes are scaled alike.
fn round_one(e: &Entity, place: Place) -> Result<Shape, ReadError> {
    let (centre, radius) = (e.point(10)?, e.or(40, 0.0)?);
    let whole = e.kind == "CIRCLE";
    let (from, to) = if whole { (0.0, 360.0) } else { (e.or(50, 0.0)?, e.or(51, 360.0)?) };
    if !place.is_even() {
        return Ok(Shape::Curve { points_mm: some(turn(centre, radius, from, to)).into_iter().map(|p| place.point(p).map(round)).collect() });
    }
    let (centre_mm, radius_mm) = (place.point(centre).map(round), round(radius * place.growth()));
    if whole {
        return Ok(Shape::Circle { centre_mm, radius_mm });
    }
    let angle = |v: f64| degrees(place.vector([v.to_radians().cos(), v.to_radians().sin()]));
    // In a mirror the arc goes the other way.
    let (from, to) = if place.is_mirrored() { (to, from) } else { (from, to) };
    Ok(Shape::Arc { centre_mm, radius_mm, from_deg: angle(from), to_deg: angle(to) })
}

/// `unit` is what a scale of one means: millimetres in a unit of the drawing.
pub fn block(e: &Entity, name: &str, inner: Place, at: [f64; 2], unit: f64, box_mm: Option<Extents>, inside: usize) -> Shape {
    let x = inner.vector([1.0, 0.0]);
    let along = x[0].hypot(x[1]);
    let across = if along > 0.0 { inner.growth().powi(2) / along } else { 0.0 };
    let scale = [along, if inner.is_mirrored() { -across } else { across }].map(|s| (s / unit * 1e6).round() / 1e6);
    let words = |a: &Entity| if a.kind == "MTEXT" { text::mtext(&a.long_text()) } else { text::plain(a.text(1).unwrap_or_default()) };
    let filled = e.children.iter().filter_map(|a| Some((text::plain(a.text(2)?), words(a))));
    Shape::Block {
        name: name.to_owned(),
        at_mm: at.map(round),
        turn_deg: degrees(x),
        scale: Some(scale).filter(|s| *s != [1.0, 1.0]),
        box_mm,
        values: filled.filter(|(tag, value)| !tag.is_empty() && !value.is_empty()).collect(),
        inside,
    }
}

/// From 0 to 360, to a thousandth.
fn degrees(v: [f64; 2]) -> f64 {
    let turn = (v[1].atan2(v[0]).to_degrees() * 1000.0).round() / 1000.0;
    turn.rem_euclid(360.0) + 0.0
}

/// Evenly chosen points, the ends among them.
fn some(points: Vec<[f64; 2]>) -> Vec<[f64; 2]> {
    if points.len() <= MOST_POINTS {
        return points;
    }
    (0..MOST_POINTS).map(|i| points[i * (points.len() - 1) / (MOST_POINTS - 1)]).collect()
}

/// Without repeated points.
fn cornered(points: &[[f64; 2]]) -> Vec<[f64; 2]> {
    let mut out = points.to_vec();
    out.dedup_by(|a, b| (a[0] - b[0]).hypot(a[1] - b[1]) < 0.01);
    if out.len() > 1 && (0..2).all(|k| (out[0][k] - out[out.len() - 1][k]).abs() < 0.01) {
        out.pop();
    }
    out
}

fn square_metres(mm2: f64) -> f64 {
    (mm2 / 1e3).round() / 1e3
}

/// Loops inside others are holes in them.
pub fn area(loops: &[Vec<[f64; 2]>]) -> f64 {
    let sides = |l: &[[f64; 2]]| (0..l.len()).map(|i| (l[i], l[(i + 1) % l.len()])).collect::<Vec<_>>();
    let own = |l: &[[f64; 2]]| (sides(l).iter().map(|(a, b)| a[0] * b[1] - b[0] * a[1]).sum::<f64>() / 2.0).abs();
    let has = |l: &[[f64; 2]], p: [f64; 2]| sides(l).iter().filter(|(a, b)| (a[1] > p[1]) != (b[1] > p[1]) && p[0] < a[0] + (p[1] - a[1]) / (b[1] - a[1]) * (b[0] - a[0])).count() % 2 == 1;
    let depth = |i: usize| loops.iter().enumerate().filter(|(j, l)| *j != i && has(l, loops[i][0])).count();
    loops.iter().enumerate().map(|(i, l)| if depth(i) % 2 == 0 { own(l) } else { -own(l) }).sum()
}

/// The line of a linear dimension; None when the file does not keep it.
pub fn dimension_line(e: &Entity, place: Place) -> Option<Span> {
    let through = place.point(e.point(10).ok()?);
    let way = if e.flags(70) & 7 == 1 {
        let ends = [e.point(13).ok()?, e.point(14).ok()?].map(|p| place.point(p));
        [ends[1][0] - ends[0][0], ends[1][1] - ends[0][1]]
    } else {
        let turn = e.or(50, 0.0).ok()?.to_radians();
        place.vector([turn.cos(), turn.sin()])
    };
    let long = way[0].hypot(way[1]);
    (long > 0.0 && long.is_finite() && through.iter().all(|v| v.is_finite())).then(|| Span { through, along: way.map(|v| v / long) })
}

/// A linear dimension; None for angles, radii and those that keep no points.
pub fn dimension(e: &Entity, place: Place, own: Place, written: String) -> Option<Dimension> {
    let kind = e.flags(70) & 7;
    let ends = [e.point(13).ok()?, e.point(14).ok()?].map(|p| place.point(p));
    let way = [ends[1][0] - ends[0][0], ends[1][1] - ends[0][1]];
    let measured = match kind {
        0 => {
            let turn = e.or(50, 0.0).ok()?.to_radians();
            let along = place.vector([turn.cos(), turn.sin()]);
            (way[0] * along[0] + way[1] * along[1]).abs() / along[0].hypot(along[1])
        }
        1 => way[0].hypot(way[1]),
        _ => return None,
    };
    let middle = [0, 1].map(|k| (ends[0][k] + ends[1][k]) / 2.0);
    let at_mm = e.point(11).map_or(middle, |p| own.point(p)).map(round);
    measured.is_finite().then(|| Dimension { from_mm: ends[0].map(round), to_mm: ends[1].map(round), at_mm, measured_mm: round(measured), written })
}
