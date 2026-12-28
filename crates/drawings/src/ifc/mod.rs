//! A building from an IFC file. Walls, openings and levels go straight into the shared model: the file says what they
//! are, so nothing is recognised from lines. The plan of everything else is drawn for the eyes and told as objects.

mod step;

use std::f64::consts::{PI, TAU};
use std::collections::{BTreeMap, BTreeSet, HashMap};

use archi_core::model::{FORMAT, Layer, Level, Model, Opening, OpeningUse, Side, Wall, WallLine};
use archi_core::source::{READER, Source, SourceKind};
use serde_json::{Map, Value, json};

use crate::assemble::role_by_name;
use crate::file::{Document, Entity};
use crate::objects::{Object, Shape};
use crate::{Axis, ReadError, Reading, Request, Unclear, round};

pub use step::is_step;
use step::{File, Val};

/// Mapped items are not nested deeper in sound files.
const MAX_MAPPED: usize = 8;
/// A site placed farther than this from the origin is where it is in the world, not a part of the building.
const FAR_SITE_MM: f64 = 1e6;
const TEXT_MM: f64 = 250.0;

type P3 = [f64; 3];

/// From the own coordinates of something to those of the file.
#[derive(Clone, Copy)]
struct Frame {
    x: P3,
    y: P3,
    z: P3,
    o: P3,
}

const WORLD: Frame = Frame { x: [1.0, 0.0, 0.0], y: [0.0, 1.0, 0.0], z: [0.0, 0.0, 1.0], o: [0.0; 3] };

impl Frame {
    fn vector(&self, v: P3) -> P3 {
        [0, 1, 2].map(|k| self.x[k] * v[0] + self.y[k] * v[1] + self.z[k] * v[2])
    }

    fn point(&self, p: P3) -> P3 {
        let v = self.vector(p);
        [0, 1, 2].map(|k| v[k] + self.o[k])
    }

    /// The way back. The frame must not stretch.
    fn inverse(&self) -> Frame {
        let back = Frame { x: [self.x[0], self.y[0], self.z[0]], y: [self.x[1], self.y[1], self.z[1]], z: [self.x[2], self.y[2], self.z[2]], o: [0.0; 3] };
        Frame { o: back.vector(self.o).map(|c| -c), ..back }
    }

    fn then(&self, inner: &Frame) -> Frame {
        Frame { x: self.vector(inner.x), y: self.vector(inner.y), z: self.vector(inner.z), o: self.point(inner.o) }
    }
}

fn unit(v: P3) -> P3 {
    let long = (v[0] * v[0] + v[1] * v[1] + v[2] * v[2]).sqrt();
    if long > 0.0 { v.map(|c| c / long) } else { v }
}

fn cross(a: P3, b: P3) -> P3 {
    [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]]
}

/// The shape of an element in the coordinates of the building, millimetres.
#[derive(Default)]
struct Body {
    points: Vec<P3>,
    /// Outlines as seen from above.
    outlines: Vec<Vec<[f64; 2]>>,
    /// Taken roughly: arcs by their chords, or a part cut off is not taken away.
    rough: BTreeSet<&'static str>,
    unknown: BTreeSet<String>,
}

impl Body {
    fn z(&self) -> Option<(f64, f64)> {
        self.points.iter().map(|p| (p[2], p[2])).reduce(|a, b| (a.0.min(b.0), a.1.max(b.1)))
    }

    /// The outlines, or the hull of all points when the solid gave none.
    fn plan(&self) -> Vec<Vec<[f64; 2]>> {
        if !self.outlines.is_empty() {
            return self.outlines.clone();
        }
        let hull = hull(self.points.iter().map(|p| [p[0], p[1]]).collect());
        if hull.len() > 2 { vec![hull] } else { Vec::new() }
    }
}

fn hull(mut points: Vec<[f64; 2]>) -> Vec<[f64; 2]> {
    points.sort_by(|a, b| a[0].total_cmp(&b[0]).then(a[1].total_cmp(&b[1])));
    points.dedup_by(|a, b| (a[0] - b[0]).abs() < 0.01 && (a[1] - b[1]).abs() < 0.01);
    if points.len() < 3 {
        return points;
    }
    let turn = |o: [f64; 2], a: [f64; 2], b: [f64; 2]| (a[0] - o[0]) * (b[1] - o[1]) - (a[1] - o[1]) * (b[0] - o[0]);
    let mut out: Vec<[f64; 2]> = Vec::new();
    for pass in 0..2 {
        let start = out.len();
        for i in 0..points.len() {
            let p = points[if pass == 0 { i } else { points.len() - 1 - i }];
            while out.len() >= start + 2 && turn(out[out.len() - 2], out[out.len() - 1], p) <= 0.0 {
                out.pop();
            }
            out.push(p);
        }
        out.pop();
    }
    out
}

struct Source3 {
    file: File,
    /// Millimetres in a unit of length of the file.
    mm: f64,
    unit: &'static str,
    /// Radians in a unit of angle of the file.
    radians: f64,
    /// What every placement starts from.
    base: Frame,
}

impl Source3 {
    fn arg(&self, id: u64, i: usize) -> &Val {
        self.file.entities.get(&id).and_then(|e| e.args.get(i)).unwrap_or(&Val::Null)
    }

    fn kind(&self, id: u64) -> &str {
        self.file.entities.get(&id).map_or("", |e| e.kind.as_str())
    }

    fn at(&self, id: u64, i: usize) -> Option<u64> {
        self.arg(id, i).id()
    }

    fn text(&self, id: u64, i: usize) -> String {
        self.arg(id, i).text().unwrap_or_default().to_owned()
    }

    fn number(&self, id: u64, i: usize) -> f64 {
        self.arg(id, i).number().unwrap_or(0.0)
    }

    fn all<'a>(&'a self, kind: &'a str) -> impl Iterator<Item = u64> + 'a {
        self.file.order.iter().copied().filter(move |id| self.kind(*id) == kind)
    }

    /// A cartesian point, in millimetres.
    fn point(&self, id: u64) -> P3 {
        let c = self.arg(id, 0).numbers();
        [0, 1, 2].map(|k| c.get(k).copied().unwrap_or(0.0) * self.mm)
    }

    fn direction(&self, id: Option<u64>, usual: P3) -> P3 {
        let Some(id) = id else { return usual };
        let c = self.arg(id, 0).numbers();
        unit([0, 1, 2].map(|k| c.get(k).copied().unwrap_or(0.0)))
    }

    /// IfcAxis2Placement3D or 2D.
    fn frame(&self, id: Option<u64>) -> Frame {
        let Some(id) = id else { return WORLD };
        let flat = self.kind(id) == "IFCAXIS2PLACEMENT2D";
        let o = self.at(id, 0).map_or([0.0; 3], |p| self.point(p));
        let z = if flat { [0.0, 0.0, 1.0] } else { self.direction(self.at(id, 1), [0.0, 0.0, 1.0]) };
        let near = self.direction(self.at(id, if flat { 1 } else { 2 }), [1.0, 0.0, 0.0]);
        let along = near[0] * z[0] + near[1] * z[1] + near[2] * z[2];
        let x = unit([0, 1, 2].map(|k| near[k] - z[k] * along));
        Frame { x, y: cross(z, x), z, o }
    }

    /// IfcLocalPlacement with all that it stands on.
    fn placement(&self, id: Option<u64>, depth: usize) -> Frame {
        match id.filter(|_| depth < 64) {
            Some(id) if self.kind(id) == "IFCLOCALPLACEMENT" => self.placement(self.at(id, 0), depth + 1).then(&self.frame(self.at(id, 1))),
            _ => self.base,
        }
    }

    /// The start, the middle and the end of a curve that is one arc of a circle.
    fn arc(&self, id: u64) -> Option<[P3; 3]> {
        match self.kind(id) {
            "IFCTRIMMEDCURVE" => {
                let circle = self.at(id, 0).filter(|&c| self.kind(c) == "IFCCIRCLE")?;
                let place = self.frame(self.at(circle, 0));
                let radius = self.number(circle, 1) * self.mm;
                let angle = |i: usize| {
                    let trim = self.arg(id, i).list();
                    match trim.iter().filter_map(Val::id).find(|p| self.kind(*p) == "IFCCARTESIANPOINT") {
                        Some(p) => {
                            let p = self.point(p);
                            let d = [0, 1, 2].map(|k| p[k] - place.o[k]);
                            let along = |axis: P3| d[0] * axis[0] + d[1] * axis[1] + d[2] * axis[2];
                            Some(along(place.y).atan2(along(place.x)))
                        }
                        None => trim.iter().find_map(Val::number).map(|v| v * self.radians),
                    }
                };
                let (from, to) = (angle(1)?, angle(2)?);
                // Against the sense of the circle the same two trims name the way round it clockwise.
                let sweep = if self.arg(id, 3).text() == Some("F") { -(from - to).rem_euclid(TAU) } else { (to - from).rem_euclid(TAU) };
                Some([0.0, 0.5, 1.0].map(|t| {
                    let a = from + sweep * t;
                    place.point([radius * a.cos(), radius * a.sin(), 0.0])
                }))
            }
            "IFCINDEXEDPOLYCURVE" => {
                let [Val::Arc(numbers)] = self.arg(id, 1).list() else { return None };
                let list = self.at(id, 0)?;
                let point = |n: &Val| {
                    let c = self.arg(list, 0).list().get((n.number()? as usize).checked_sub(1)?)?.numbers();
                    Some([0, 1, 2].map(|k| c.get(k).copied().unwrap_or(0.0) * self.mm))
                };
                let [a, b, c] = &numbers[..] else { return None };
                Some([point(a)?, point(b)?, point(c)?])
            }
            "IFCCOMPOSITECURVE" => {
                let [segment] = self.arg(id, 0).ids().collect::<Vec<_>>()[..] else { return None };
                let mut arc = self.arc(self.at(segment, 2).filter(|&c| self.kind(c) != "IFCCOMPOSITECURVE")?)?;
                if self.arg(segment, 1).text() == Some("F") {
                    arc.reverse();
                }
                Some(arc)
            }
            _ => None,
        }
    }

    /// The points of a flat curve in its own coordinates, and whether arcs were taken by chords.
    fn curve(&self, id: u64, depth: usize) -> Option<(Vec<P3>, bool)> {
        match self.kind(id) {
            "IFCPOLYLINE" => Some((self.arg(id, 0).ids().map(|p| self.point(p)).collect(), false)),
            "IFCINDEXEDPOLYCURVE" => {
                let list = self.at(id, 0)?;
                let all: Vec<P3> = self.arg(list, 0).list().iter().map(|p| {
                    let c = p.numbers();
                    [0, 1, 2].map(|k| c.get(k).copied().unwrap_or(0.0) * self.mm)
                }).collect();
                let segments = self.arg(id, 1).list();
                if segments.is_empty() {
                    return Some((all, false));
                }
                let mut out: Vec<P3> = Vec::new();
                for segment in segments {
                    let (numbers, arc) = match segment {
                        Val::Arc(n) => (n.as_slice(), true),
                        other => (other.list(), false),
                    };
                    let points = numbers.iter().map(|n| all.get((n.number()? as usize).checked_sub(1)?).copied()).collect::<Option<Vec<_>>>()?;
                    let points = match points[..] {
                        [a, b, c] if arc => chords(a, b, c),
                        _ => points,
                    };
                    for p in points {
                        if out.last().is_none_or(|q| (q[0] - p[0]).abs() > 0.01 || (q[1] - p[1]).abs() > 0.01) {
                            out.push(p);
                        }
                    }
                }
                Some((out, false))
            }
            "IFCCOMPOSITECURVE" if depth < 4 => {
                let mut out: Vec<P3> = Vec::new();
                let mut rough = false;
                for segment in self.arg(id, 0).ids() {
                    let (mut part, part_rough) = self.curve(self.at(segment, 2)?, depth + 1)?;
                    if self.arg(segment, 1).text() == Some("F") {
                        part.reverse();
                    }
                    rough |= part_rough;
                    out.extend(part);
                }
                out.dedup_by(|a, b| (a[0] - b[0]).abs() < 0.01 && (a[1] - b[1]).abs() < 0.01);
                Some((out, rough))
            }
            "IFCTRIMMEDCURVE" => {
                let basis = self.at(id, 0)?;
                if self.kind(basis) == "IFCCIRCLE" {
                    let [a, b, c] = self.arc(id)?;
                    return Some((chords(a, b, c), false));
                }
                let end = |i: usize| self.arg(id, i).list().iter().filter_map(Val::id).find(|p| self.kind(*p) == "IFCCARTESIANPOINT").map(|p| self.point(p));
                let (mut a, mut b) = (end(1)?, end(2)?);
                if self.arg(id, 3).text() == Some("F") {
                    std::mem::swap(&mut a, &mut b);
                }
                Some((vec![a, b], self.kind(basis) != "IFCLINE"))
            }
            _ => None,
        }
    }

    /// The outline of a profile in its own plane.
    fn profile(&self, id: u64, body: &mut Body) -> Option<Vec<P3>> {
        match self.kind(id) {
            "IFCRECTANGLEPROFILEDEF" => {
                let place = self.frame(self.at(id, 2));
                let (x, y) = (self.number(id, 3) * self.mm / 2.0, self.number(id, 4) * self.mm / 2.0);
                Some([[-x, -y], [x, -y], [x, y], [-x, y]].map(|p| place.point([p[0], p[1], 0.0])).to_vec())
            }
            "IFCCIRCLEPROFILEDEF" => {
                let place = self.frame(self.at(id, 2));
                let r = self.number(id, 3) * self.mm;
                Some((0..32).map(|i| f64::from(i) / 32.0 * std::f64::consts::TAU).map(|a| place.point([r * a.cos(), r * a.sin(), 0.0])).collect())
            }
            "IFCARBITRARYCLOSEDPROFILEDEF" | "IFCARBITRARYPROFILEDEFWITHVOIDS" => {
                let (mut points, rough) = self.curve(self.at(id, 2)?, 0)?;
                if rough {
                    body.rough.insert("arcs of the outline are taken as chords");
                }
                if points.len() > 1 && points.first() == points.last() {
                    points.pop();
                }
                Some(points)
            }
            other => {
                body.unknown.insert(other.to_owned());
                None
            }
        }
    }

    fn item(&self, id: u64, frame: &Frame, body: &mut Body, depth: usize) {
        match self.kind(id) {
            "IFCEXTRUDEDAREASOLID" => {
                let Some(outline) = self.at(id, 0).and_then(|p| self.profile(p, body)) else { return };
                let place = frame.then(&self.frame(self.at(id, 1)));
                let way = place.vector(self.direction(self.at(id, 2), [0.0, 0.0, 1.0]));
                let deep = self.number(id, 3) * self.mm;
                let base: Vec<P3> = outline.iter().map(|&p| place.point(p)).collect();
                // Seen from above the outline is that of the solid only when it goes straight up or down.
                if way[2].abs() > 0.999 {
                    body.outlines.push(base.iter().map(|p| [p[0], p[1]]).collect());
                }
                body.points.extend(base.iter().map(|p| [0, 1, 2].map(|k| p[k] + way[k] * deep)));
                body.points.extend(base);
            }
            "IFCBOOLEANCLIPPINGRESULT" | "IFCBOOLEANRESULT" => {
                body.rough.insert("cuts and trims of the body are not counted (the body before them is taken)");
                if let Some(first) = self.at(id, 1).filter(|_| depth < 32) {
                    self.item(first, frame, body, depth + 1);
                }
            }
            "IFCMAPPEDITEM" if depth < MAX_MAPPED => {
                let (Some(map), Some(to)) = (self.at(id, 0), self.at(id, 1)) else { return };
                let origin = self.frame(self.at(map, 0));
                let scale = self.arg(to, 3).number().unwrap_or(1.0);
                let x = self.direction(self.at(to, 0), [1.0, 0.0, 0.0]);
                let z = self.direction(self.at(to, 4), [0.0, 0.0, 1.0]);
                let y = self.direction(self.at(to, 1), cross(z, x));
                let o = self.at(to, 2).map_or([0.0; 3], |p| self.point(p));
                let target = Frame { x: x.map(|c| c * scale), y: y.map(|c| c * scale), z: z.map(|c| c * scale), o };
                let inner = frame.then(&target).then(&origin);
                for part in self.at(map, 1).map(|r| self.arg(r, 3).ids().collect::<Vec<_>>()).unwrap_or_default() {
                    self.item(part, &inner, body, depth + 1);
                }
            }
            "IFCFACETEDBREP" => {
                let faces = self.at(id, 0).map(|shell| self.arg(shell, 0).ids().collect::<Vec<_>>()).unwrap_or_default();
                let mut loops = Vec::new();
                for face in &faces {
                    for (i, bound) in self.arg(*face, 0).ids().enumerate() {
                        if let Some(lp) = self.at(bound, 0) {
                            let points: Vec<P3> = self.arg(lp, 0).ids().map(|p| frame.point(self.point(p))).collect();
                            body.points.extend(&points);
                            // The other bounds of a face are its holes.
                            if i == 0 {
                                loops.push(points);
                            }
                        }
                    }
                }
                self.floor_faces(&loops, body);
            }
            "IFCPOLYGONALFACESET" | "IFCTRIANGULATEDFACESET" => {
                if let Some(list) = self.at(id, 0) {
                    let points: Vec<P3> = self.arg(list, 0).list().iter().map(|p| {
                        let c = p.numbers();
                        frame.point([0, 1, 2].map(|k| c.get(k).copied().unwrap_or(0.0) * self.mm))
                    }).collect();
                    if self.kind(id) == "IFCPOLYGONALFACESET" {
                        let faces: Vec<Vec<P3>> = self.arg(id, 2).ids().filter_map(|f| {
                            self.arg(f, 0).numbers().iter().map(|&n| points.get((n as usize).checked_sub(1)?).copied()).collect()
                        }).collect();
                        self.floor_faces(&faces, body);
                    }
                    body.points.extend(points);
                }
            }
            other => {
                body.unknown.insert(other.to_owned());
            }
        }
    }

    /// The outlines of the lowest faces of a body made of faces: its shape seen from above.
    fn floor_faces(&self, faces: &[Vec<P3>], body: &mut Body) {
        let low = faces.iter().flatten().map(|p| p[2]).fold(f64::MAX, f64::min);
        let flat = faces.iter().filter(|f| f.len() > 2 && f.iter().all(|p| p[2] - low < 1.0));
        body.outlines.extend(flat.map(|f| f.iter().map(|p| [p[0], p[1]]).collect::<Vec<_>>()));
    }

    /// The items of the representation of a product with this name.
    fn representation(&self, id: u64, name: &str) -> Vec<u64> {
        let all = self.at(id, 6).map(|shape| self.arg(shape, 2).ids().collect::<Vec<_>>()).unwrap_or_default();
        all.into_iter().filter(|r| self.arg(*r, 1).text() == Some(name)).flat_map(|r| self.arg(r, 3).ids()).collect()
    }

    fn body(&self, id: u64) -> Body {
        let mut body = Body::default();
        let frame = self.placement(self.at(id, 5), 0);
        for item in self.representation(id, "Body") {
            self.item(item, &frame, &mut body, 0);
        }
        body
    }
}

/// Radians in a unit of angle: a radian unless the file says degrees or the like.
fn angle_unit(file: &File) -> f64 {
    let get = |id: u64| file.entities.get(&id);
    let assigned = file.order.iter().filter_map(|id| get(*id)).find(|e| e.kind == "IFCUNITASSIGNMENT");
    let angle = assigned.and_then(|a| a.args.first()?.ids().filter_map(get).find(|u| u.args.get(1).and_then(Val::text) == Some("PLANEANGLEUNIT")));
    let measure = angle.filter(|a| a.kind == "IFCCONVERSIONBASEDUNIT").and_then(|a| get(a.args.get(3)?.id()?));
    measure.and_then(|m| m.args.first()?.number()).unwrap_or(1.0)
}

/// An arc through three points of the plan: its centre, radius, the angle of the first and how far it turns, counterclockwise plus.
#[derive(Clone, Copy)]
struct Round {
    center: [f64; 2],
    radius: f64,
    start: f64,
    sweep: f64,
}

impl Round {
    fn through(a: [f64; 2], b: [f64; 2], c: [f64; 2]) -> Option<Self> {
        let (u, v) = ([b[0] - a[0], b[1] - a[1]], [c[0] - a[0], c[1] - a[1]]);
        let turn = 2.0 * (u[0] * v[1] - u[1] * v[0]);
        // Three points on a line have no circle.
        if turn.abs() < 1e-6 * (u[0].hypot(u[1]) * v[0].hypot(v[1])).max(1.0) {
            return None;
        }
        let (uu, vv) = (u[0] * u[0] + u[1] * u[1], v[0] * v[0] + v[1] * v[1]);
        let center = [a[0] + (v[1] * uu - u[1] * vv) / turn, a[1] + (u[0] * vv - v[0] * uu) / turn];
        let radius = (a[0] - center[0]).hypot(a[1] - center[1]);
        let angle = |p: [f64; 2]| (p[1] - center[1]).atan2(p[0] - center[0]);
        let start = angle(a);
        let ccw = |to: f64| (to - start).rem_euclid(TAU);
        let (mid, end) = (ccw(angle(b)), ccw(angle(c)));
        Some(Self { center, radius, start, sweep: if mid < end { end } else { end - TAU } })
    }

    /// The angle of a point, told from the start the way the arc goes.
    fn turned(&self, p: [f64; 2]) -> f64 {
        let way = ((p[1] - self.center[1]).atan2(p[0] - self.center[0]) - self.start) * self.sweep.signum();
        // A point a little before the start is behind it, not a whole circle ahead.
        let half = self.sweep.abs() / 2.0;
        (way - half + PI).rem_euclid(TAU) - PI + half
    }

    fn at(&self, turned: f64, radius: f64) -> [f64; 2] {
        let angle = self.start + turned * self.sweep.signum();
        [self.center[0] + radius * angle.cos(), self.center[1] + radius * angle.sin()]
    }
}

/// An arc told by its start, a point on it and its end, taken by short chords with every point exact.
fn chords(a: P3, b: P3, c: P3) -> Vec<P3> {
    let Some(round) = Round::through([a[0], a[1]], [b[0], b[1]], [c[0], c[1]]) else { return vec![a, b, c] };
    let steps = (round.sweep.abs().to_degrees() / 5.0).ceil().max(2.0) as usize;
    (0..=steps)
        .map(|i| {
            let p = round.at(round.sweep.abs() * i as f64 / steps as f64, round.radius);
            [p[0], p[1], a[2]]
        })
        .collect()
}

/// Millimetres in a unit of length, from the assignment of units.
fn length_unit(file: &File) -> Option<(f64, &'static str)> {
    let get = |id: u64| file.entities.get(&id);
    let prefix = |e: &step::Entity| match e.args.get(2).and_then(Val::text) {
        Some("MILLI") => Some((1.0, "millimetres")),
        Some("CENTI") => Some((10.0, "centimetres")),
        Some("DECI") => Some((100.0, "decimetres")),
        None => Some((1000.0, "metres")),
        _ => None,
    };
    let assigned = file.order.iter().filter_map(|id| get(*id)).find(|e| e.kind == "IFCUNITASSIGNMENT")?;
    let length = assigned.args.first()?.ids().filter_map(get).find(|u| u.args.get(1).and_then(Val::text) == Some("LENGTHUNIT"))?;
    match length.kind.as_str() {
        "IFCSIUNIT" => prefix(length),
        "IFCCONVERSIONBASEDUNIT" => {
            let measure = get(length.args.get(3)?.id()?)?;
            let value = measure.args.first()?.number()?;
            let base = prefix(get(measure.args.get(1)?.id()?)?)?;
            let name = if (value * base.0 - 304.8).abs() < 0.1 { "feet" } else if (value * base.0 - 25.4).abs() < 0.01 { "inches" } else { "special units" };
            Some((value * base.0, name))
        }
        _ => None,
    }
}

/// What the plan shows elements as, by their class.
fn group(kind: &str) -> Option<&'static str> {
    Some(match kind {
        "IFCWALL" | "IFCWALLSTANDARDCASE" | "IFCWALLELEMENTEDCASE" => "Walls",
        "IFCSLAB" | "IFCSLABSTANDARDCASE" => "Slabs",
        "IFCROOF" => "Roofs",
        "IFCDOOR" | "IFCDOORSTANDARDCASE" => "Doors",
        "IFCWINDOW" | "IFCWINDOWSTANDARDCASE" => "Windows",
        "IFCOPENINGELEMENT" => "Openings",
        "IFCSPACE" => "Rooms",
        "IFCCOLUMN" | "IFCCOLUMNSTANDARDCASE" => "Columns",
        "IFCBEAM" | "IFCBEAMSTANDARDCASE" => "Beams",
        "IFCSTAIR" | "IFCSTAIRFLIGHT" | "IFCRAMP" | "IFCRAMPFLIGHT" => "Stairs",
        _ => return None,
    })
}

const AXES: &str = "Axes";
const NO_LEVEL: &str = "No storey";

struct Item {
    group: &'static str,
    storey: usize,
    plan: Vec<Vec<[f64; 2]>>,
    about: Map<String, Value>,
}

struct Storey {
    name: String,
    elevation_mm: f64,
}

#[derive(Default)]
struct Filling {
    usage: Option<OpeningUse>,
    name: String,
}

struct Hole {
    body: Body,
    filling: Filling,
}

struct RawWall {
    id: u64,
    /// The walls each end meets, for the start and for the end.
    joins: [Vec<u64>; 2],
    /// Millimetres from the axis to the middle of the layers, plus to the left.
    offset: Option<f64>,
    /// The arc the axis goes by.
    arc: Option<Round>,
    storey: usize,
    name: String,
    body: Body,
    /// The line of the wall as the file gives it, or none when it is curved or not given.
    axis: Option<([f64; 2], [f64; 2])>,
    curved: bool,
    /// Along the own X of the wall, when it has no axis.
    own_x: [f64; 2],
    /// Name and millimetres of each layer, and whether they go to the left of the axis.
    layers: Vec<(String, f64)>,
    leftward: bool,
    external: Option<bool>,
    holes: Vec<Hole>,
}

/// What an IFC file holds, ready to be told.
pub struct Building {
    storeys: Vec<Storey>,
    items: Vec<Item>,
    walls: Vec<RawWall>,
    pub axes: Vec<Axis>,
    notes: Vec<String>,
}

pub fn read(bytes: &[u8]) -> Result<Document, ReadError> {
    let file = step::read(bytes).map_err(|line| ReadError::new(format!("The IFC is damaged: line {line} cannot be parsed.")))?;
    let (mm, unit) = length_unit(&file).ok_or_else(|| ReadError::new("The IFC does not name its units of length, there is nothing to read the numbers in."))?;
    let radians = angle_unit(&file);
    let mut source = Source3 { file, mm, unit, radians, base: WORLD };
    let mut moved = None;
    let site = source.all("IFCSITE").next().and_then(|id| source.at(id, 5));
    if let Some(site) = site {
        let frame = source.placement(Some(site), 0);
        // Told from the site the model is where it was drawn, and Revit can build it there.
        if frame.o[0].hypot(frame.o[1]) > FAR_SITE_MM && frame.z[2] > 0.999 {
            source.base = frame.inverse();
            let turn = frame.x[1].atan2(frame.x[0]).to_degrees();
            moved = Some(format!(
                "the site in the file stands {} km away from the origin, so the coordinates are given from the origin of the site: in the file it is at ({}; {}; {}) mm and turned by {}°",
                round(frame.o[0].hypot(frame.o[1]) / 1e6), round(frame.o[0]), round(frame.o[1]), round(frame.o[2]), round(turn)
            ));
        }
    }
    let mut building = building(&source);
    building.notes.extend(moved);
    let mut document = Document { unit: 4, printed: true, notes: building.notes.clone(), ..Document::default() };
    for item in &building.items {
        let layer = building.layer(item.storey, item.group);
        for outline in &item.plan {
            let mut line = Entity::new("LWPOLYLINE").with(8, layer.as_str()).with(70, 1.0);
            for p in outline {
                line = line.at(10, p);
            }
            document.entities.push(line);
        }
        if item.group == "Rooms"
            && let Some(outline) = item.plan.first()
        {
            let count = outline.len() as f64;
            let middle = [0, 1].map(|k| outline.iter().map(|p| p[k]).sum::<f64>() / count);
            let words: Vec<&str> = ["name", "long_name"].iter().filter_map(|k| item.about.get(*k).and_then(Value::as_str)).collect();
            document.entities.push(Entity::new("TEXT").with(8, layer.as_str()).with(1, words.join(" ").as_str()).at(10, &middle).with(40, TEXT_MM));
        }
    }
    for axis in &building.axes {
        document.entities.push(Entity::new("LINE").with(8, AXES).at(10, &axis.from_mm).at(11, &axis.to_mm));
        document.entities.push(Entity::new("TEXT").with(8, AXES).with(1, axis.name.as_str()).at(10, &axis.from_mm).with(40, TEXT_MM));
    }
    document.ifc = Some(Box::new(building));
    Ok(document)
}

/// Property sets of one object or type by their names.
fn properties(s: &Source3, set: u64, out: &mut Map<String, Value>) {
    let (kind, list) = (s.kind(set), match s.kind(set) {
        "IFCPROPERTYSET" => 4,
        "IFCELEMENTQUANTITY" => 5,
        _ => return,
    });
    let mut values = Map::new();
    for p in s.arg(set, list).ids() {
        let value = match s.kind(p) {
            "IFCPROPERTYSINGLEVALUE" => s.arg(p, 2),
            k if k.starts_with("IFCQUANTITY") => s.arg(p, 3),
            _ => continue,
        };
        let value = match value {
            Val::Number(v) => json!(v),
            Val::Name(n) if n == "T" => json!(true),
            Val::Name(n) if n == "F" => json!(false),
            Val::Text(t) | Val::Name(t) => json!(t),
            _ => continue,
        };
        values.insert(s.text(p, 0), value);
    }
    let name = s.text(set, 2);
    if !values.is_empty() {
        // Quantities keep the units of the file.
        let name = if kind == "IFCELEMENTQUANTITY" { format!("{name} (in file units)") } else { name };
        out.entry(name).or_insert(Value::Object(values));
    }
}

fn layer_set(s: &Source3, material: u64) -> (Vec<(String, f64)>, bool) {
    let (set, leftward) = match s.kind(material) {
        "IFCMATERIALLAYERSETUSAGE" => (s.at(material, 0), s.arg(material, 2).text() != Some("NEGATIVE")),
        "IFCMATERIALLAYERSET" => (Some(material), true),
        _ => (None, true),
    };
    let layers = set.map(|set| {
        s.arg(set, 0).ids().map(|l| (s.at(l, 0).map_or_else(String::new, |m| s.text(m, 0)), s.number(l, 1) * s.mm)).collect()
    });
    (layers.unwrap_or_default(), leftward)
}

fn material_names(s: &Source3, material: u64) -> Vec<String> {
    match s.kind(material) {
        "IFCMATERIAL" => vec![s.text(material, 0)],
        "IFCMATERIALLIST" => s.arg(material, 0).ids().map(|m| s.text(m, 0)).collect(),
        _ => layer_set(s, material).0.into_iter().map(|(name, mm)| format!("{name} {}", round(mm))).collect(),
    }
}

fn building(s: &Source3) -> Building {
    let mut storeys: Vec<(u64, Storey)> = s
        .all("IFCBUILDINGSTOREY")
        .map(|id| {
            let elevation = if s.at(id, 5).is_some() { s.placement(s.at(id, 5), 0).o[2] } else { s.number(id, 9) * s.mm };
            (id, Storey { name: s.text(id, 2), elevation_mm: round(elevation) })
        })
        .collect();
    storeys.sort_by(|a, b| a.1.elevation_mm.total_cmp(&b.1.elevation_mm));
    let storey_of: HashMap<u64, usize> = storeys.iter().enumerate().map(|(i, (id, _))| (*id, i)).collect();
    let mut storeys: Vec<Storey> = storeys.into_iter().map(|(_, x)| x).collect();
    for i in 0..storeys.len() {
        if storeys[i].name.is_empty() || storeys[..i].iter().any(|o| o.name == storeys[i].name) {
            storeys[i].name = format!("{} {}", storeys[i].name, i + 1).trim().to_owned();
        }
    }

    // Where every element stands, and what it is told to have.
    let mut stands: HashMap<u64, usize> = HashMap::new();
    let mut materials: HashMap<u64, u64> = HashMap::new();
    let mut sets: HashMap<u64, Vec<u64>> = HashMap::new();
    let mut type_of: HashMap<u64, u64> = HashMap::new();
    let mut parts: HashMap<u64, Vec<u64>> = HashMap::new();
    let mut voids: HashMap<u64, Vec<u64>> = HashMap::new();
    let mut fills: HashMap<u64, u64> = HashMap::new();
    let mut joins: HashMap<u64, [Vec<u64>; 2]> = HashMap::new();
    for &id in &s.file.order {
        match s.kind(id) {
            "IFCRELCONTAINEDINSPATIALSTRUCTURE" => {
                if let Some(&storey) = s.at(id, 5).and_then(|x| storey_of.get(&x)) {
                    stands.extend(s.arg(id, 4).ids().map(|e| (e, storey)));
                }
            }
            "IFCRELAGGREGATES" => {
                if let Some(whole) = s.at(id, 4) {
                    parts.entry(whole).or_default().extend(s.arg(id, 5).ids());
                }
            }
            "IFCRELASSOCIATESMATERIAL" => {
                if let Some(m) = s.at(id, 5) {
                    materials.extend(s.arg(id, 4).ids().map(|e| (e, m)));
                }
            }
            "IFCRELDEFINESBYPROPERTIES" => {
                if let Some(set) = s.at(id, 5) {
                    s.arg(id, 4).ids().for_each(|e| sets.entry(e).or_default().push(set));
                }
            }
            "IFCRELDEFINESBYTYPE" => {
                if let Some(t) = s.at(id, 5) {
                    type_of.extend(s.arg(id, 4).ids().map(|e| (e, t)));
                }
            }
            "IFCRELVOIDSELEMENT" => {
                if let (Some(host), Some(hole)) = (s.at(id, 4), s.at(id, 5)) {
                    voids.entry(host).or_default().push(hole);
                }
            }
            "IFCRELCONNECTSPATHELEMENTS" => {
                if let (Some(relating), Some(related)) = (s.at(id, 5), s.at(id, 6)) {
                    for (wall, other, how) in [(related, relating, 9), (relating, related, 10)] {
                        let end = match s.arg(id, how).text() {
                            Some("ATSTART") => 0,
                            Some("ATEND") => 1,
                            _ => continue,
                        };
                        joins.entry(wall).or_default()[end].push(other);
                    }
                }
            }
            "IFCRELFILLSELEMENT" => {
                if let (Some(hole), Some(filling)) = (s.at(id, 4), s.at(id, 5)) {
                    fills.insert(hole, filling);
                }
            }
            _ => {}
        }
    }
    // What is a part of something on a storey, or a room of it, stands there too.
    let mut queue: Vec<u64> = storey_of.keys().chain(stands.keys()).copied().collect();
    queue.sort_unstable();
    while let Some(whole) = queue.pop() {
        let Some(storey) = storey_of.get(&whole).or_else(|| stands.get(&whole)).copied() else { continue };
        for &part in parts.get(&whole).into_iter().flatten() {
            if stands.insert(part, storey).is_none() {
                queue.push(part);
            }
        }
    }
    for (host, holes) in &voids {
        for hole in holes {
            if let Some(&storey) = stands.get(host) {
                stands.entry(*hole).or_insert(storey);
                if let Some(&filling) = fills.get(hole) {
                    stands.entry(filling).or_insert(storey);
                }
            }
        }
    }

    let mut out = Building { storeys, items: Vec::new(), walls: Vec::new(), axes: Vec::new(), notes: Vec::new() };
    let mut without: usize = 0;
    let mut skipped: BTreeMap<String, usize> = BTreeMap::new();
    let mut rough: BTreeMap<&str, usize> = BTreeMap::new();
    let mut unknown: BTreeMap<String, usize> = BTreeMap::new();
    for &id in &s.file.order {
        let kind = s.kind(id);
        let Some(group) = group(kind) else {
            // A product has a placement and a shape; grids and storeys are told apart.
            let product = s.at(id, 5).is_some_and(|p| s.kind(p) == "IFCLOCALPLACEMENT") && s.at(id, 6).is_some_and(|r| s.kind(r) == "IFCPRODUCTDEFINITIONSHAPE");
            if product && !matches!(kind, "IFCGRID" | "IFCBUILDINGSTOREY" | "IFCSITE" | "IFCBUILDING") {
                *skipped.entry(kind.to_owned()).or_default() += 1;
            }
            continue;
        };
        let storey = stands.get(&id).copied().unwrap_or_else(|| {
            without += 1;
            if out.storeys.is_empty() {
                out.storeys.push(Storey { name: NO_LEVEL.to_owned(), elevation_mm: 0.0 });
            }
            0
        });
        let body = s.body(id);
        for r in &body.rough {
            *rough.entry(r).or_default() += 1;
        }
        for u in &body.unknown {
            *unknown.entry(u.clone()).or_default() += 1;
        }
        let kin = type_of.get(&id).copied();
        let material = materials.get(&id).or_else(|| kin.and_then(|t| materials.get(&t))).copied();
        let mut about = Map::new();
        about.insert("class".into(), json!(kind));
        about.insert("name".into(), json!(s.text(id, 2)));
        if group == "Rooms" {
            about.insert("long_name".into(), json!(s.text(id, 7)));
        }
        if let Some(t) = kin {
            about.insert("type".into(), json!(s.text(t, 2)));
        }
        about.insert("level".into(), json!(out.storeys[storey].name));
        if let Some((low, high)) = body.z() {
            about.insert("z_mm".into(), json!([round(low), round(high)]));
        }
        if let Some(m) = material {
            about.insert("materials".into(), json!(material_names(s, m)));
        }
        let mut told = Map::new();
        for &set in sets.get(&id).into_iter().flatten() {
            properties(s, set, &mut told);
        }
        for set in kin.map(|t| s.arg(t, 5).ids().collect::<Vec<_>>()).unwrap_or_default() {
            properties(s, set, &mut told);
        }
        let external = told.values().find_map(|v| v.get("IsExternal").and_then(Value::as_bool));
        if !told.is_empty() {
            about.insert("properties".into(), Value::Object(told));
        }
        if group == "Walls" {
            let frame = s.placement(s.at(id, 5), 0);
            let line = s.representation(id, "Axis").first().and_then(|&c| s.curve(c, 0));
            let flat = |p: P3| {
                let p = frame.point(p);
                [p[0], p[1]]
            };
            let arc = s.representation(id, "Axis").first().and_then(|&c| s.arc(c)).map(|a| a.map(flat));
            let (axis, curved) = match (&arc, line) {
                (Some([a, _, c]), _) => (Some((*a, *c)), false),
                (None, Some((points, false))) if points.len() == 2 => (Some((flat(points[0]), flat(points[1]))), false),
                (None, Some(_)) => (None, true),
                (None, None) => (None, false),
            };
            let arc = arc.and_then(|[a, b, c]| Round::through(a, b, c));
            let (layers, leftward) = material.map_or_else(|| (Vec::new(), true), |m| layer_set(s, m));
            let holes = voids.get(&id).into_iter().flatten().map(|&hole| {
                let filling = fills.get(&hole).map_or_else(Filling::default, |&f| Filling {
                    usage: match self::group(s.kind(f)) {
                        Some("Doors") => Some(OpeningUse::Door),
                        Some("Windows") => Some(OpeningUse::Window),
                        _ => None,
                    },
                    name: s.text(f, 2),
                });
                Hole { body: s.body(hole), filling }
            });
            let offset = material.filter(|&m| s.kind(m) == "IFCMATERIALLAYERSETUSAGE" && s.arg(m, 1).text() == Some("AXIS2")).and_then(|m| {
                let total: f64 = layers.iter().map(|l| l.1).sum();
                let way = if s.arg(m, 2).text() == Some("NEGATIVE") { -1.0 } else { 1.0 };
                (total > 0.0).then(|| s.arg(m, 3).number().unwrap_or(0.0) * s.mm + way * total / 2.0)
            });
            let joins = joins.remove(&id).unwrap_or_default();
            out.walls.push(RawWall { id, joins, offset, storey, name: s.text(id, 2), body: s.body(id), axis, arc, curved, own_x: [frame.x[0], frame.x[1]], layers, leftward, external, holes: holes.collect() });
        }
        out.items.push(Item { group, storey, plan: body.plan(), about });
    }
    for id in s.all("IFCGRID") {
        let frame = s.placement(s.at(id, 5), 0);
        for axis in (7..10).flat_map(|i| s.arg(id, i).ids()) {
            if let Some((points, false)) = s.at(axis, 1).and_then(|c| s.curve(c, 0))
                && let (Some(&a), Some(&b)) = (points.first(), points.last())
            {
                let [a, b] = [frame.point(a), frame.point(b)];
                out.axes.push(Axis { name: s.text(axis, 0), from_mm: [round(a[0]), round(a[1])], to_mm: [round(b[0]), round(b[1])] });
            } else {
                *unknown.entry("curved axis".to_owned()).or_default() += 1;
            }
        }
    }

    // A grid of the file may repeat its axes on every storey.
    let mut told = BTreeSet::new();
    out.axes.retain(|a| told.insert(format!("{} {:?} {:?}", a.name, a.from_mm, a.to_mm)));

    let counted = |map: &BTreeMap<String, usize>| map.iter().map(|(k, n)| format!("{k} — {n}")).collect::<Vec<_>>().join(", ");
    let levels: Vec<String> = out.storeys.iter().map(|l| format!("'{}' {} mm", l.name, l.elevation_mm)).collect();
    out.notes.push(format!("IFC {}, the file units are {}, everything is converted to millimetres; storeys: {}", s.file.schema, s.unit, levels.join(", ")));
    if without > 0 {
        out.notes.push(format!("elements outside storeys: {without}, they are put on the first one"));
    }
    if !skipped.is_empty() {
        out.notes.push(format!("elements of these classes are not read: {}", counted(&skipped)));
    }
    if !unknown.is_empty() {
        out.notes.push(format!("shape not understood: {}", counted(&unknown)));
    }
    for (what, count) in rough {
        out.notes.push(format!("elements ({count}): {what}"));
    }
    out
}

/// What makes a wall of the model, or why it cannot be one.
#[derive(Clone, Copy)]
struct Made {
    start: [f64; 2],
    end: [f64; 2],
    /// The arc of the middle of the wall, and how far it bulges from its chord.
    round: Option<(Round, f64)>,
    thickness: f64,
    bottom: f64,
    height: f64,
}

impl RawWall {
    /// Where the middle of the layers goes and how thick they are, when the file says both.
    fn layered(&self) -> Option<(f64, f64)> {
        Some((self.offset?, self.layers.iter().map(|l| l.1).sum()))
    }
}

/// The line or the circle along which the middle of a wall goes.
fn crossings(a: &Made, b: &Made) -> Vec<[f64; 2]> {
    let way = |m: &Made| [m.end[0] - m.start[0], m.end[1] - m.start[1]];
    let line_circle = |line: &Made, r: &Round| {
        let d = way(line);
        let long = d[0].hypot(d[1]);
        let u = [d[0] / long, d[1] / long];
        let to = [r.center[0] - line.start[0], r.center[1] - line.start[1]];
        let along = to[0] * u[0] + to[1] * u[1];
        let aside = to[0] * u[1] - to[1] * u[0];
        let half = r.radius * r.radius - aside * aside;
        if half < 0.0 {
            return Vec::new();
        }
        [-1.0, 1.0].map(|s| [0, 1].map(|k| line.start[k] + u[k] * (along + s * half.sqrt()))).to_vec()
    };
    match (a.round, b.round) {
        (None, None) => {
            let (u, v) = (way(a), way(b));
            let turn = u[0] * v[1] - u[1] * v[0];
            // Walls that go on one another have no corner.
            if turn.abs() < 0.05 * u[0].hypot(u[1]) * v[0].hypot(v[1]) {
                return Vec::new();
            }
            let t = ((b.start[0] - a.start[0]) * v[1] - (b.start[1] - a.start[1]) * v[0]) / turn;
            vec![[a.start[0] + u[0] * t, a.start[1] + u[1] * t]]
        }
        (Some((r, _)), None) => line_circle(b, &r),
        (None, Some((r, _))) => line_circle(a, &r),
        (Some((a, _)), Some((b, _))) => {
            let d = [b.center[0] - a.center[0], b.center[1] - a.center[1]];
            let far = d[0].hypot(d[1]);
            let along = (a.radius * a.radius - b.radius * b.radius + far * far) / (2.0 * far);
            let half = a.radius * a.radius - along * along;
            // Circles about one centre have no corner; neither have those that do not reach each other.
            if far < 1.0 || half < 0.0 {
                return Vec::new();
            }
            let u = [d[0] / far, d[1] / far];
            [-1.0, 1.0].map(|s| [a.center[0] + u[0] * along - u[1] * s * half.sqrt(), a.center[1] + u[1] * along + u[0] * s * half.sqrt()]).to_vec()
        }
    }
}

/// Moves the ends of a wall to where its line meets the lines of the walls it is joined with. A file gives the axis as
/// far as the body goes, which at a corner is past the meeting point or short of it.
fn join(made: &mut Made, ends: [Vec<&Made>; 2]) {
    let mut moved = [made.start, made.end];
    for (end, others) in ends.into_iter().enumerate() {
        let from = moved[end];
        let gap = |p: &[f64; 2]| (p[0] - from[0]).hypot(p[1] - from[1]);
        // Of several walls at one end some go on in line with this one and give no corner.
        let corners = others.into_iter().flat_map(|o| crossings(made, o).into_iter().filter(|p| gap(p) <= made.thickness + o.thickness).collect::<Vec<_>>());
        if let Some(p) = corners.min_by(|a, b| gap(a).total_cmp(&gap(b))) {
            moved[end] = p;
        }
    }
    if let Some((r, _)) = made.round {
        let (from, to) = (r.turned(moved[0]), r.turned(moved[1]));
        if to - from <= 0.0 {
            return;
        }
        let start = r.start + from * r.sweep.signum();
        let turned = Round { start, sweep: (to - from) * r.sweep.signum(), ..r };
        let bulge = -turned.sweep.signum() * r.radius * (1.0 - ((to - from) / 2.0).cos());
        made.round = Some((turned, bulge));
    } else if (moved[1][0] - moved[0][0]).hypot(moved[1][1] - moved[0][1]) <= 1.0 {
        return;
    }
    (made.start, made.end) = (moved[0].map(round), moved[1].map(round));
}

fn measured(w: &RawWall, floor: f64) -> Result<Made, &'static str> {
    if w.curved {
        return Err("straight walls and walls along one circular arc are read, and this one has another shape");
    }
    let (low, high) = w.body.z().ok_or("the wall has no body that the program understands")?;
    let points = &w.body.points;
    if let (Some(axis), Some((_, b))) = (w.arc, w.axis) {
        let from_center = points.iter().map(|p| (p[0] - axis.center[0]).hypot(p[1] - axis.center[1]));
        let (inner, outer) = from_center.fold((f64::MAX, f64::MIN), |r, v| (r.0.min(v), r.1.max(v)));
        let (mut radius, mut thickness) = ((inner + outer) / 2.0, outer - inner);
        if let Some((off, total)) = w.layered().filter(|l| (l.1 - thickness).abs() > 1.0) {
            (radius, thickness) = (axis.radius - off * axis.sweep.signum(), total);
        }
        let sweep = axis.turned(b);
        if !(sweep > 0.0 && thickness > 0.1 && inner > 0.0) {
            return Err("the arc of the wall does not agree with its body");
        }
        let round_ = Round { radius, sweep: sweep * axis.sweep.signum(), ..axis };
        let (start, end) = (round_.at(0.0, radius), round_.at(sweep, radius));
        // Plus to the left of the way from the start to the end: a wall that bulges so goes clockwise.
        let bulge = -round_.sweep.signum() * radius * (1.0 - (sweep / 2.0).cos());
        return Ok(Made { start: start.map(round), end: end.map(round), round: Some((round_, bulge)), thickness: round(thickness), bottom: round(low - floor), height: round(high - low) });
    }
    let dot = |a: [f64; 2], b: [f64; 2]| a[0] * b[0] + a[1] * b[1];
    let (from, way, axis_long) = match w.axis {
        Some((a, b)) => {
            let long = (b[0] - a[0]).hypot(b[1] - a[1]);
            (a, [(b[0] - a[0]) / long, (b[1] - a[1]) / long], Some(long))
        }
        None => {
            let long = w.own_x[0].hypot(w.own_x[1]);
            ([points[0][0], points[0][1]], [w.own_x[0] / long, w.own_x[1] / long], None)
        }
    };
    let normal = [-way[1], way[0]];
    let range = |of: [f64; 2]| points.iter().map(|p| dot([p[0] - from[0], p[1] - from[1]], of)).fold((f64::MAX, f64::MIN), |r, v| (r.0.min(v), r.1.max(v)));
    let (across, along) = (range(normal), range(way));
    let (first, last) = axis_long.map_or(along, |long| (0.0, long));
    let (mut middle, mut thickness) = ((across.0 + across.1) / 2.0, across.1 - across.0);
    if let Some((off, total)) = w.layered().filter(|l| axis_long.is_some() && (l.1 - thickness).abs() > 1.0) {
        (middle, thickness) = (off, total);
    }
    let at = |t: f64| [0, 1].map(|k| round(from[k] + way[k] * t + normal[k] * middle));
    if !(last - first > 1.0 && thickness > 0.1) {
        return Err("the wall has zero length or thickness");
    }
    Ok(Made { start: at(first), end: at(last), round: None, thickness: round(thickness), bottom: round(low - floor), height: round(high - low) })
}

impl Building {
    /// About how many bytes of memory it takes.
    pub fn weight(&self) -> usize {
        // What is said about an object takes more than its outlines.
        const SAID: usize = 1_500;
        let outlines = self.items.iter().flat_map(|i| &i.plan).map(|o| o.capacity() * size_of::<[f64; 2]>()).sum::<usize>();
        outlines + (self.items.len() + self.walls.len()) * SAID
    }

    fn layer(&self, storey: usize, group: &str) -> String {
        format!("{} | {group}", self.storeys[storey].name)
    }

    /// A layer is asked for by its whole name or by its group on every storey.
    fn chosen(&self, asked: &[String], storey: usize, group: &str) -> bool {
        let full = self.layer(storey, group).to_lowercase();
        asked.iter().any(|a| a.to_lowercase() == full || a.to_lowercase() == group.to_lowercase())
    }

    fn check_layers(&self, asked: &[String]) -> Result<(), ReadError> {
        let known = |a: &String| self.items.iter().any(|i| self.chosen(std::slice::from_ref(a), i.storey, i.group)) || a == AXES;
        match asked.iter().find(|a| !known(a)) {
            Some(a) => Err(ReadError::new(format!("The file has no layer '{a}'."))),
            None => Ok(()),
        }
    }

    /// Everything on these layers with what the file says about it.
    pub fn objects(&self, layers: &[String]) -> Result<Vec<Object>, ReadError> {
        self.check_layers(layers)?;
        let chosen = self.items.iter().filter(|i| self.chosen(layers, i.storey, i.group));
        let one = |i: &Item| {
            let outline = i.plan.first().cloned().unwrap_or_default();
            let points: Vec<[f64; 2]> = outline.iter().map(|p| p.map(round)).collect();
            let twice: f64 = (0..points.len()).map(|k| {
                let (a, b) = (points[k], points[(k + 1) % points.len()]);
                a[0] * b[1] - a[1] * b[0]
            }).sum();
            let shape = if points.is_empty() {
                Shape::Unread { at_mm: [0.0; 2], what: "shape not understood".to_owned() }
            } else {
                Shape::Polyline { points_mm: points, closed: true, arcs: Vec::new(), area_m2: Some((twice.abs() / 2e4).round() / 100.0) }
            };
            Object { layer: self.layer(i.storey, i.group), shape, in_block: None, about: Some(i.about.clone()) }
        };
        Ok(chosen.map(one).collect())
    }

    /// The walls of the chosen layers with their openings, in the shared model.
    pub fn reading(&self, request: &Request, file_name: &str, texts: Vec<crate::TextItem>) -> Result<Reading, ReadError> {
        self.check_layers(&request.wall_layers)?;
        let mut doubts: BTreeMap<(String, String), Vec<[f64; 2]>> = BTreeMap::new();
        let mut doubt = |layer: &str, at: [f64; 2], what: String| doubts.entry((what, layer.to_owned())).or_default().push(at.map(round));
        let mut walls: Vec<Wall> = Vec::new();
        let mut levels: BTreeSet<usize> = BTreeSet::new();
        let mut openings = 0;
        let mut by_axis = 0;
        // Every wall is measured first: a corner is found from both walls, chosen or not.
        let mut measures: HashMap<u64, Result<Made, &str>> = self.walls.iter().map(|w| (w.id, measured(w, self.storeys[w.storey].elevation_mm))).collect();
        let joined: Vec<(u64, Made)> = self.walls.iter().filter_map(|w| {
            let mut made = *measures.get(&w.id)?.as_ref().ok()?;
            join(&mut made, std::array::from_fn(|end| w.joins[end].iter().filter_map(|o| measures.get(o)?.as_ref().ok()).collect()));
            Some((w.id, made))
        }).collect();
        measures.extend(joined.into_iter().map(|(id, made)| (id, Ok(made))));
        for w in self.walls.iter().filter(|w| self.chosen(&request.wall_layers, w.storey, "Walls")) {
            let layer = self.layer(w.storey, "Walls");
            let floor = self.storeys[w.storey].elevation_mm;
            let near = w.body.points.first().map_or([0.0; 2], |p| [p[0], p[1]]);
            let made = match measures[&w.id] {
                Ok(made) => made,
                Err(why) => {
                    doubt(&layer, near, format!("{why}: '{}'", w.name));
                    continue;
                }
            };
            if request.area_mm.is_some_and(|a| a.segment(made.start, made.end).is_none()) {
                continue;
            }
            by_axis += usize::from(w.axis.is_none());
            let chord = (made.end[0] - made.start[0]).hypot(made.end[1] - made.start[1]);
            let way = [(made.end[0] - made.start[0]) / chord, (made.end[1] - made.start[1]) / chord];
            let long = made.round.map_or(chord, |(r, _)| r.radius * r.sweep.abs());
            // How far along the wall a hole begins and ends.
            let span = |points: &[P3]| {
                let range = |values: &mut dyn Iterator<Item = f64>| values.fold((f64::MAX, f64::MIN), |r, v| (r.0.min(v), r.1.max(v)));
                match made.round {
                    // Across an arc its sides are told at the middle of the wall, square to the way at the middle of the hole.
                    Some((r, _)) => {
                        let middle = points.iter().map(|p| r.turned([p[0], p[1]])).sum::<f64>() / points.len() as f64;
                        let angle = r.start + middle * r.sweep.signum();
                        let tangent = [-angle.sin() * r.sweep.signum(), angle.cos() * r.sweep.signum()];
                        let (from, to) = range(&mut points.iter().map(|p| (p[0] - r.center[0]) * tangent[0] + (p[1] - r.center[1]) * tangent[1]));
                        let at = |off: f64| (middle + (off / r.radius).clamp(-1.0, 1.0).asin()) * r.radius;
                        (at(from), at(to))
                    }
                    None => range(&mut points.iter().map(|p| (p[0] - made.start[0]) * way[0] + (p[1] - made.start[1]) * way[1])),
                }
            };
            let mut holes: Vec<Opening> = Vec::new();
            for hole in &w.holes {
                let what = &hole.filling.name;
                let (Some((low, high)), false) = (hole.body.z(), hole.body.points.is_empty()) else {
                    doubt(&layer, near, format!("the shape of the opening is not understood: '{what}'"));
                    continue;
                };
                let (from, to) = span(&hole.body.points);
                let (left, right) = (from.max(0.0), to.min(long));
                let (bottom, top) = ((low - floor).max(made.bottom), (high - floor).min(made.bottom + made.height));
                if right - left < 1.0 || top - bottom < 1.0 {
                    doubt(&layer, near, format!("the opening lies outside the wall: '{what}'"));
                    continue;
                }
                if (from - left).abs() + (right - to).abs() > 1.0 {
                    doubt(&layer, near, format!("the opening went past the end of the wall and was cut there: '{what}'"));
                }
                holes.push(Opening {
                    id: String::new(),
                    usage: hole.filling.usage.or(Some(OpeningUse::Void)),
                    left_mm: round(left),
                    width_mm: round(right - left),
                    bottom_mm: Some(round(bottom)),
                    height_mm: Some(round(top - bottom)),
                    from: from_ifc(),
                });
            }
            holes.sort_by(|a, b| a.left_mm.total_cmp(&b.left_mm));
            let mut kept: Vec<Opening> = Vec::new();
            for mut o in holes {
                let cross = |a: f64, x: f64, b: f64, y: f64| a < b + y - 0.1 && b < a + x - 0.1;
                if kept.iter().any(|p| cross(o.left_mm, o.width_mm, p.left_mm, p.width_mm) && cross(o.bottom_mm.unwrap_or(0.0), o.height_mm.unwrap_or(0.0), p.bottom_mm.unwrap_or(0.0), p.height_mm.unwrap_or(0.0))) {
                    doubt(&layer, near, "two openings overlap, one of them is kept".to_owned());
                    continue;
                }
                openings += 1;
                o.id = format!("O{openings}");
                kept.push(o);
            }
            let total: f64 = w.layers.iter().map(|l| l.1).sum();
            if !w.layers.is_empty() && (total - made.thickness).abs() > 1.0 {
                doubt(&layer, made.start, format!("the layers give {} mm and the body of the wall {} mm: '{}'", round(total), made.thickness, w.name));
            }
            let mut layers: Vec<Layer> = w.layers.iter().filter(|l| l.1 >= 0.0).map(|(name, mm)| {
                let role = if *mm == 0.0 { archi_core::model::LayerRole::Membrane } else { role_by_name(name) };
                Layer { material: None, role, thickness_mm: Some(round(*mm)), from: from_ifc() }
            }).collect();
            if layers.is_empty() {
                layers.push(Layer { material: None, role: archi_core::model::LayerRole::Bearing, thickness_mm: Some(made.thickness), from: from_ifc() });
            } else if layers.iter().all(|l| l.role != archi_core::model::LayerRole::Bearing) {
                let thickest = layers.iter_mut().max_by(|a, b| a.thickness_mm.unwrap_or(0.0).total_cmp(&b.thickness_mm.unwrap_or(0.0)));
                thickest.into_iter().for_each(|l| l.role = archi_core::model::LayerRole::Bearing);
            }
            let outside = (layers.len() > 1 || w.external == Some(true)).then_some(if w.leftward { Side::Right } else { Side::Left });
            levels.insert(w.storey);
            walls.push(Wall {
                id: format!("W{}", walls.len() + 1),
                level: format!("L{}", w.storey + 1),
                external: w.external,
                start_mm: made.start,
                end_mm: made.end,
                bulge_mm: made.round.map(|(_, b)| round(b)),
                line: if layers.len() > 1 { WallLine::Center } else { WallLine::CoreCenter },
                outside,
                bottom_mm: Some(made.bottom),
                height_mm: Some(made.height),
                drawn_mm: Some(made.thickness),
                layers,
                openings: kept,
                from: from_ifc(),
            });
        }
        let mut note = format!("wall layers: {}", request.wall_layers.join(", "));
        if by_axis > 0 {
            note += &format!("; the ends of the walls that have no axis in the file ({by_axis}) are taken from the body");
        }
        let mut sources = BTreeMap::from([("ifc".to_owned(), Source::new(SourceKind::Drawing, file_name, note))]);
        let level = |i: &usize| Level { id: format!("L{}", i + 1), name: self.storeys[*i].name.clone(), elevation_mm: self.storeys[*i].elevation_mm, from: from_ifc() };
        let mut used: Vec<Level> = levels.iter().map(level).collect();
        if used.is_empty() {
            sources.insert("level".to_owned(), Source::new(SourceKind::Assumption, READER, "there are no walls, the level is taken as 0"));
            used.push(Level { id: "L1".to_owned(), name: "Level 1".to_owned(), elevation_mm: 0.0, from: BTreeMap::from([("*".to_owned(), "level".to_owned())]) });
        }
        let model = Model { format: FORMAT.to_owned(), sources, levels: used, walls };
        if let Some(problem) = model.problems().first() {
            return Err(ReadError::new(format!("The IFC gave a model that contradicts itself ({problem}). This is an error of the reader, please report it.")));
        }
        let mut unclear: Vec<Unclear> = self.notes.iter().map(|n| Unclear { what: n.clone(), layer: String::new(), at_mm: Vec::new() }).collect();
        unclear.extend(doubts.into_iter().map(|((what, layer), at_mm)| Unclear { what, layer, at_mm }));
        Ok(Reading { model, unclear, axes: self.axes.clone(), texts, rooms: Vec::new(), doors: Vec::new(), columns: Vec::new() })
    }
}

fn from_ifc() -> BTreeMap<String, String> {
    BTreeMap::from([("*".to_owned(), "ifc".to_owned())])
}
