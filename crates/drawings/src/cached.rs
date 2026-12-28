//! The picture that a program keeps beside its own objects for those who do not know them:
//! tables, notes and marks of add-ons. It is the same in DXF and DWG.

use opendwg::Version;
use opendwg::proxy_graphics::{ProxyPrimitive as P, decode_with_codepage};

use crate::file::Entity;

/// None when the picture cannot be read or is empty.
pub fn entities(bytes: &[u8], version: Version, code_page: u16) -> Option<Vec<Entity>> {
    let mut out = Vec::new();
    let mut frames = vec![Frame::NONE];
    for primitive in decode_with_codepage(bytes, version, code_page).ok()? {
        let frame = frames.last().copied().unwrap_or(Frame::NONE);
        match primitive {
            P::PushModelTransform(m) => frames.push(frame.then(&m)),
            P::PopModelTransform => drop(frames.pop()),
            P::Circle { center, radius, normal } => out.extend(frame.arc(center, [radius, 0.0, 0.0], normal, None)),
            P::CircularArc { center, radius, normal, start_vector: s, sweep, .. } => {
                let long = s.iter().map(|v| v * v).sum::<f64>().sqrt();
                out.extend(frame.arc(center, s.map(|v| v / long * radius), normal, Some(sweep)));
            }
            P::Circle3Pt(points) => out.extend(through(points.map(|p| frame.point(p)), false)),
            P::CircularArc3Pt { points, .. } => out.extend(through(points.map(|p| frame.point(p)), true)),
            P::Polyline(points) | P::PolylineWithNormal { points, .. } => out.extend(line(points.iter().map(|&p| frame.point(p)), false)),
            P::Polygon(points) => out.extend(line(points.iter().map(|&p| frame.point(p)), true)),
            P::LwPolyline(_) => {
                if let Some(Ok(p)) = primitive.lw_polyline(version) {
                    let side = if p.extrusion[2] < 0.0 { -1.0 } else { 1.0 };
                    let mut e = Entity::new("LWPOLYLINE").with(70, f64::from(u8::from(p.flags & opendwg::object::LWPOLYLINE_CLOSED != 0)));
                    for (i, q) in p.points.iter().enumerate() {
                        e = e.at(10, &frame.point([side * q[0], q[1], p.elevation])).with(42, side * p.bulges.get(i).copied().unwrap_or(0.0));
                    }
                    out.push(e);
                }
            }
            P::Mesh { rows, cols, vertices } => {
                let (rows, cols) = (rows as usize, cols as usize);
                let at = |r: usize, c: usize| vertices.get(r * cols + c).map(|&p| frame.point(p));
                out.extend((0..rows).filter_map(|r| line((0..cols).filter_map(|c| at(r, c)), false)));
                out.extend((0..cols).filter_map(|c| line((0..rows).filter_map(|r| at(r, c)), false)));
            }
            P::Shell { vertices, faces, .. } => {
                let corner = |i: &i32| usize::try_from(*i).ok().and_then(|i| vertices.get(i)).map(|&p| frame.point(p));
                out.extend(faces.iter().filter_map(|f| line(f.iter().filter_map(corner), true)));
            }
            P::Text { position, direction, height, text, .. } => out.extend(frame.text(position, direction, height, &text)),
            P::Text2(t) => out.extend(frame.text(t.position, t.direction, t.height, &t.text)),
            _ => {}
        }
    }
    (!out.is_empty()).then_some(out)
}

fn line(points: impl Iterator<Item = [f64; 2]>, closed: bool) -> Option<Entity> {
    let points: Vec<_> = points.collect();
    let start = Entity::new("LWPOLYLINE").with(70, f64::from(u8::from(closed)));
    (points.len() > 1).then(|| points.iter().fold(start, |e, p| e.at(10, p)))
}

/// A circle by three points of it, or the part of it from the first to the last of them.
fn through([a, b, c]: [[f64; 2]; 3], part: bool) -> Option<Entity> {
    let (p, q) = ([b[0] - a[0], b[1] - a[1]], [c[0] - a[0], c[1] - a[1]]);
    let turn = 2.0 * (p[0] * q[1] - p[1] * q[0]);
    let (pp, qq) = (p[0] * p[0] + p[1] * p[1], q[0] * q[0] + q[1] * q[1]);
    if turn.abs() <= 1e-9 * (pp + qq) {
        return line([a, b, c].into_iter(), false);
    }
    let centre = [a[0] + (q[1] * pp - p[1] * qq) / turn, a[1] + (p[0] * qq - q[0] * pp) / turn];
    let radius = (a[0] - centre[0]).hypot(a[1] - centre[1]);
    let angle = |p: [f64; 2]| (p[1] - centre[1]).atan2(p[0] - centre[0]).to_degrees();
    let (from, to) = if turn > 0.0 { (angle(a), angle(c)) } else { (angle(c), angle(a)) };
    Some(arc(centre, radius, part.then_some([from, to])))
}

fn arc(centre: [f64; 2], radius: f64, part: Option<[f64; 2]>) -> Entity {
    let e = Entity::new(if part.is_some() { "ARC" } else { "CIRCLE" }).at(10, &centre).with(40, radius);
    part.map_or(e.clone(), |[from, to]| e.with(50, from).with(51, to))
}

/// Rows of a 4 by 4 matrix that takes a column of coordinates.
#[derive(Clone, Copy)]
struct Frame([f64; 16]);

impl Frame {
    const NONE: Self = Self([1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0]);

    fn then(&self, inner: &[f64; 16]) -> Self {
        Self(std::array::from_fn(|i| (0..4).map(|k| self.0[i / 4 * 4 + k] * inner[k * 4 + i % 4]).sum()))
    }

    fn vector(&self, v: [f64; 3]) -> [f64; 2] {
        [0, 1].map(|r| (0..3).map(|k| self.0[r * 4 + k] * v[k]).sum())
    }

    fn point(&self, p: [f64; 3]) -> [f64; 2] {
        let v = self.vector(p);
        [0, 1].map(|r| v[r] + self.0[r * 4 + 3])
    }

    /// Nothing for a circle that is seen from its side.
    fn arc(&self, centre: [f64; 3], start: [f64; 3], normal: [f64; 3], sweep: Option<f64>) -> Option<Entity> {
        if normal[2].abs() < 0.99 {
            return None;
        }
        let start = self.vector(start);
        let mirrored = self.0[0] * self.0[5] - self.0[1] * self.0[4] < 0.0;
        let from = start[1].atan2(start[0]).to_degrees();
        let part = sweep.map(|s| {
            let s = s.to_degrees() * if mirrored != (normal[2] < 0.0) { -1.0 } else { 1.0 };
            if s < 0.0 { [from + s, from] } else { [from, from + s] }
        });
        Some(arc(self.point(centre), start[0].hypot(start[1]), part))
    }

    fn text(&self, at: [f64; 3], along: [f64; 3], height: f64, words: &str) -> Option<Entity> {
        let long = along.iter().map(|v| v * v).sum::<f64>().sqrt();
        let across = self.vector(along.map(|v| v / long));
        let size = across[0].hypot(across[1]);
        let turn = across[1].atan2(across[0]).to_degrees();
        (!words.trim().is_empty() && size > 0.0).then(|| Entity::new("TEXT").with(1, words).at(10, &self.point(at)).with(40, height * size).with(50, turn))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A kept picture from its primitives: the number of the kind and its data.
    fn blob(primitives: &[(u32, Vec<u8>)]) -> Vec<u8> {
        let body: Vec<u8> = primitives.iter().flat_map(|(kind, data)| [(data.len() as u32 + 8).to_le_bytes().to_vec(), kind.to_le_bytes().to_vec(), data.clone()].concat()).collect();
        [(body.len() as u32 + 8).to_le_bytes().to_vec(), (primitives.len() as u32).to_le_bytes().to_vec(), body].concat()
    }

    fn numbers(v: &[f64]) -> Vec<u8> {
        v.iter().flat_map(|v| v.to_le_bytes()).collect()
    }

    fn close(e: &Entity, code: i32, want: f64) {
        let got = e.number(code).unwrap().unwrap();
        assert!((got - want).abs() < 1e-9, "{code}: {got}, expected {want} in {e:?}");
    }

    #[test]
    fn a_moved_and_turned_picture_is_put_in_its_place() {
        // A quarter turn anticlockwise and a shift by (1000, 500), written by rows.
        let turn = numbers(&[0.0, -1.0, 0.0, 1000.0, 1.0, 0.0, 0.0, 500.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0]);
        let quarter = numbers(&[10.0, 0.0, 0.0, 50.0, 0.0, 0.0, 1.0, 1.0, 0.0, 0.0, std::f64::consts::FRAC_PI_2]);
        let quarter = [quarter, 0i32.to_le_bytes().to_vec()].concat();
        let words = [numbers(&[20.0, 0.0, 0.0, 0.0, 0.0, 1.0, 1.0, 0.0, 0.0, 250.0, 1.0, 0.0]), "Floor\0".encode_utf16().flat_map(u16::to_le_bytes).collect()].concat();
        let points = [2i32.to_le_bytes().to_vec(), numbers(&[0.0, 0.0, 0.0, 100.0, 0.0, 0.0])].concat();
        let got = entities(&blob(&[(29, turn), (4, quarter), (36, words), (31, Vec::new()), (6, points)]), Version::R2018, 0).unwrap();
        assert_eq!(got.iter().map(|e| e.kind.as_str()).collect::<Vec<_>>(), ["ARC", "TEXT", "LWPOLYLINE"]);
        for (code, want) in [(10, 1000.0), (20, 510.0), (40, 50.0), (50, 90.0), (51, 180.0)] {
            close(&got[0], code, want);
        }
        for (code, want) in [(10, 1000.0), (20, 520.0), (40, 250.0), (50, 90.0)] {
            close(&got[1], code, want);
        }
        assert_eq!(got[1].text(1), Some("Floor"));
        assert_eq!(got[2].pairs.iter().filter_map(|p| p.1.number()).collect::<Vec<_>>(), [0.0, 0.0, 0.0, 100.0, 0.0], "the shift is over");
    }

    #[test]
    fn three_points_give_a_circle() {
        let circle = through([[100.0, 0.0], [0.0, 100.0], [-100.0, 0.0]], false).unwrap();
        close(&circle, 40, 100.0);
        let upper = through([[-100.0, 0.0], [0.0, 100.0], [100.0, 0.0]], true).unwrap();
        close(&upper, 50, 0.0);
        close(&upper, 51, 180.0);
        assert_eq!(through([[0.0, 0.0], [1.0, 0.0], [2.0, 0.0]], true).unwrap().kind, "LWPOLYLINE");
    }

    #[test]
    fn a_broken_picture_is_none() {
        assert!(entities(b"", Version::R2018, 0).is_none());
        assert!(entities(&[255; 40], Version::R2018, 0).is_none());
        assert!(entities(&blob(&[]), Version::R2018, 0).is_none());
    }
}
