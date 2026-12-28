//! DWG of AutoCAD 2000 and later: read by the `opendwg` library, put into the group codes of DXF.

use std::collections::HashMap;

use opendwg::object::{
    DimKind, Entity as E, EntityCommon, EntityList, Hatch, HatchEdge, Insert, LWPOLYLINE_CLOSED, MLeaderContent, MLine, MText, MultiLeader, NonGraphical, Object, PathEdges, Spline, SplineForm, Text, XDataItem,
};
use opendwg::{Drawing, Error, Handle};

use crate::ReadError;
use crate::dxf::{FROZEN_HERE, words_of_leader};
use crate::file::{Block, Document, Entity, Layer, ORIGINAL, Printing, Sheet};
use crate::{cached, text};

pub fn read(bytes: &[u8]) -> Result<Document, ReadError> {
    let drawing = Drawing::from_bytes(bytes).map_err(|e| {
        ReadError::new(match e {
            Error::UnsupportedVersion(version) if version.as_str() < "AC1015" => "The drawing is saved in the format of AutoCAD R14 or older. Save it in the format of AutoCAD 2000 or newer.".to_owned(),
            Error::UnsupportedVersion(version) => format!("The drawing format {version} cannot be read. Save the drawing in the format of AutoCAD 2018 or as DXF."),
            Error::Encrypted(_) => "The drawing is protected by a password: remove the password and save it again.".to_owned(),
            other => format!("The drawing is damaged: {other}."),
        })
    })?;
    Ok(convert(&drawing))
}

fn convert(drawing: &Drawing) -> Document {
    // Nameless blocks all have the same name in a DWG; a DXF numbers them.
    let mut same: HashMap<String, usize> = HashMap::new();
    for (_, b) in drawing.block_records() {
        *same.entry(b.entry.name.to_lowercase()).or_default() += 1;
    }
    let name = |(h, b): (Handle, &opendwg::object::BlockRecord)| {
        let name = &b.entry.name;
        (h, if same[&name.to_lowercase()] > 1 { format!("{name}{h}") } else { name.clone() })
    };
    let blocks: HashMap<Handle, String> = drawing.block_records().map(name).collect();
    let styles = drawing.objects().filter_map(|(h, o)| match o {
        Object::Other { object: NonGraphical::MLineStyle(s), .. } => Some((h, s)),
        _ => None,
    });
    let styles: HashMap<Handle, _> = styles.collect();
    let mut from = Source { drawing, blocks: &blocks, styles: styles.iter().map(|(h, s)| (*h, s.name.as_str())).collect(), lost: 0 };

    let mut out = Document {
        unit: i64::from(drawing.header.insunits),
        layers: drawing.layers().map(|(_, l)| Layer { name: text::plain(&l.entry.name), off: l.off, frozen: l.frozen }).collect(),
        caps: styles.values().map(|s| (text::plain(&s.name).to_lowercase(), [16, 256].map(|bit| s.flags & bit != 0))).collect(),
        entities: from.entities(drawing.model_space()),
        ..Document::default()
    };
    let tag = drawing.objects().find(|(_, o)| matches!(o, Object::Other { object: NonGraphical::AppId(a), .. } if a.entry.name == ORIGINAL)).map(|(h, _)| h);
    for (h, b) in drawing.block_records() {
        let kept = drawing.get(h).into_iter().flat_map(|o| &o.object_common().xdata).filter(|x| Some(x.app) == tag).flat_map(|x| &x.items);
        let original = kept.filter_map(|i| if let XDataItem::Handle(h) = i { blocks.get(h) } else { None }).next();
        if let Some(original) = original {
            out.known_as.insert(text::plain(&blocks[&h]).to_lowercase(), text::plain(original));
        }
        // The sheets are not blocks, though they are kept in the same way.
        if b.layout.0 == 0 && h != drawing.model_space() {
            let block = Block { base: [b.base_point[0], b.base_point[1]], external: b.is_xref || b.xref_overlaid, entities: from.entities(h) };
            out.blocks.insert(text::plain(&blocks[&h]).to_lowercase(), block);
        }
    }
    for (_, l) in drawing.layouts().into_iter().filter(|(_, l)| l.block_record != drawing.model_space()) {
        let mut entities = from.entities(l.block_record);
        // The first window of a sheet is the sheet itself.
        if let Some(i) = entities.iter().position(|e| e.kind == "VIEWPORT") {
            entities.remove(i);
        }
        if !entities.is_empty() {
            let p = &l.plot;
            let printing = Printing {
                margins: p.margins,
                size: [p.paper_width, p.paper_height],
                origin: p.plot_origin,
                turned: p.rotation.into(),
                inches: p.paper_units == 0,
                scale: p.custom_scale,
                whole: p.plot_type == 5,
            };
            out.sheets.push(Sheet::new(text::plain(&l.name), &printing, entities));
        }
    }
    out.lost = from.lost;
    out
}

struct Source<'a> {
    drawing: &'a Drawing,
    blocks: &'a HashMap<Handle, String>,
    styles: HashMap<Handle, &'a str>,
    /// Objects that are listed in a block but could not be decoded.
    lost: usize,
}

/// A direction seen from above is not written, as in DXF.
fn normal(e: Entity, n: [f64; 3]) -> Entity {
    if n == [0.0, 0.0, 1.0] { e } else { e.with(210, n[0]).with(220, n[1]).with(230, n[2]) }
}

fn yes(flag: bool) -> f64 {
    f64::from(u8::from(flag))
}

impl Source<'_> {
    fn entities(&mut self, block: Handle) -> Vec<Entity> {
        let drawing = self.drawing;
        drawing.entities_in(block).filter_map(|h| self.at(h)).collect()
    }

    fn at(&mut self, h: Handle) -> Option<Entity> {
        let read = self.drawing.entity(h).and_then(|(common, entity)| Some((common, self.entity(h, common, entity)?)));
        let Some((common, mut e)) = read else {
            self.lost += 1;
            return None;
        };
        if let Some(layer) = self.drawing.layer(common.layer) {
            e.pairs.insert(0, (8, layer.entry.name.as_str().into()));
        }
        if common.invisible {
            e.pairs.push((60, 1.0.into()));
        }
        Some(e)
    }

    fn list(&mut self, list: &EntityList) -> Vec<Entity> {
        match list {
            EntityList::Owned(handles) => handles.iter().filter_map(|&h| self.at(h)).collect(),
            EntityList::Linked { .. } => {
                self.lost += 1;
                Vec::new()
            }
        }
    }

    /// None for what the library could not decode.
    fn entity(&mut self, h: Handle, common: &EntityCommon, entity: &E) -> Option<Entity> {
        let new = Entity::new;
        Some(match entity {
            E::Line(l) => normal(new("LINE").at(10, &l.start).at(11, &l.end), l.extrusion),
            E::Point(p) => new("POINT").at(10, &p.position),
            E::Circle(c) => normal(new("CIRCLE").at(10, &c.center).with(40, c.radius), c.extrusion),
            E::Arc(a) => {
                let c = &a.circle;
                normal(new("ARC").at(10, &c.center).with(40, c.radius).with(50, a.start_angle.to_degrees()).with(51, a.end_angle.to_degrees()), c.extrusion)
            }
            E::Ellipse(x) => {
                let e = new("ELLIPSE").at(10, &x.center).at(11, &x.major_axis).with(40, x.axis_ratio);
                normal(e.with(41, x.start_angle).with(42, x.end_angle), x.extrusion)
            }
            E::Ray(r) => new("RAY").at(10, &r.point).at(11, &r.vector),
            E::Xline(r) => new("XLINE").at(10, &r.point).at(11, &r.vector),
            E::Solid(s) => normal(corners(new("SOLID"), &s.corners), s.extrusion),
            E::Trace(s) => normal(corners(new("TRACE"), &s.corners), s.extrusion),
            E::Face3d(f) => corners(new("3DFACE"), &f.corners),
            E::Shape(s) => normal(new("SHAPE").at(10, &s.insertion), s.extrusion),
            E::Insert(i) => self.insert(i),
            E::MInsert(m) => self.insert(&m.insert).with(70, f64::from(m.columns)).with(71, f64::from(m.rows)).with(44, m.column_spacing).with(45, m.row_spacing),
            E::Text(t) => line_of_text(new("TEXT"), t, 73),
            E::Attrib(a) => match &a.mtext {
                Some(long) if a.flags & 1 == 0 => many_lines(&long.mtext).with(2, a.tag.as_str()),
                _ => line_of_text(new("ATTRIB"), &a.text, 74).with(70, f64::from(a.flags)).with(2, a.tag.as_str()),
            },
            E::AttDef(a) => line_of_text(new("ATTDEF"), &a.attrib.text, 74).with(70, f64::from(a.attrib.flags)),
            E::MText(t) => many_lines(t),
            E::LwPolyline(p) => {
                let mut e = new("LWPOLYLINE").with(70, yes(p.flags & LWPOLYLINE_CLOSED != 0)).with(43, p.const_width);
                for (i, q) in p.points.iter().enumerate() {
                    e = e.at(10, q);
                    if let Some(w) = p.widths.get(i) {
                        e = e.with(40, w[0]).with(41, w[1]);
                    }
                    if let Some(&bulge) = p.bulges.get(i).filter(|b| **b != 0.0) {
                        e = e.with(42, bulge);
                    }
                }
                normal(e, p.extrusion)
            }
            E::Polyline2d(p) => {
                let mut e = normal(new("POLYLINE").with(70, f64::from(p.flags)).with(40, p.start_width).with(41, p.end_width), p.extrusion);
                e.children = self.list(&p.vertices);
                e
            }
            E::Polyline3d(p) => {
                let mut e = new("POLYLINE").with(70, 8.0 + yes(p.closed_flags & 1 != 0));
                e.children = self.list(&p.vertices);
                e
            }
            E::Vertex2d(v) => new("VERTEX").at(10, &v.point).with(40, v.start_width).with(41, v.end_width).with(42, v.bulge).with(70, f64::from(v.flags)),
            E::Vertex3d(v) => new("VERTEX").at(10, &v.point).with(70, f64::from(v.flags)),
            E::PolygonMesh(_) => new("POLYLINE").with(70, 16.0),
            E::PolyfaceMesh(_) => new("POLYLINE").with(70, 64.0),
            E::Spline(s) => spline(s),
            E::MLine(m) => self.mline(m),
            E::Dimension(d) => {
                let e = new("DIMENSION").with(1, d.common.user_text.as_str()).at(11, &d.common.text_midpoint);
                let e = match &d.kind {
                    DimKind::Linear { ext1, ext2, rotation, def_point, .. } => e.with(70, 0.0).at(10, def_point).at(13, ext1).at(14, ext2).with(50, rotation.to_degrees()),
                    DimKind::Aligned { ext1, ext2, def_point, .. } => e.with(70, 1.0).at(10, def_point).at(13, ext1).at(14, ext2),
                    _ => e.with(70, 2.0),
                };
                match self.blocks.get(&d.common.block) {
                    Some(name) => e.with(2, name.as_str()),
                    None => e,
                }
            }
            E::Leader(l) => l.points.iter().fold(new("LEADER"), |e, p| e.at(10, p)),
            E::Tolerance(t) => new("TOLERANCE").at(10, &t.insertion).with(1, t.text.as_str()),
            E::MultiLeader(m) => self.leader(m),
            E::Hatch(x) => hatch(x),
            E::Viewport(v) => {
                let e = new("VIEWPORT").at(10, &v.center).with(40, v.width).with(41, v.height).at(12, &v.view_center).at(17, &v.view_target);
                let e = e.at(16, &v.view_direction).with(36, v.view_direction[2]).with(45, v.view_height).with(51, v.twist_angle.to_degrees()).with(90, f64::from(v.status_flags));
                let frozen = v.frozen_layers.iter().filter_map(|h| self.drawing.layer(*h));
                frozen.fold(e, |e, l| e.with(FROZEN_HERE, l.entry.name.as_str()))
            }
            E::Image(i) => new("IMAGE").at(10, &i.insertion).at(11, &i.u_vector).at(12, &i.v_vector).at(13, &i.size),
            E::Wipeout(_) => new("WIPEOUT"),
            E::Block(_) | E::EndBlk | E::SeqEnd => return None,
            // A simple object of a fixed type is raw only when it is broken.
            E::Unknown(raw) if raw.class_name.is_none() => return None,
            _ => {
                let kind = self.drawing.get(h).map(|o| o.type_name().into_owned()).unwrap_or_default();
                let mut e = new(&kind);
                let page = self.drawing.header.dwgcodepage;
                let kept = common.proxy_graphics.as_deref().zip(self.drawing.source_version());
                e.children = kept.and_then(|(bytes, version)| cached::entities(bytes, version, page)).unwrap_or_default();
                e
            }
        })
    }

    fn insert(&mut self, i: &Insert) -> Entity {
        let name = self.blocks.get(&i.block).map_or("", String::as_str);
        let e = Entity::new("INSERT").with(2, name).at(10, &i.insertion).with(41, i.scale[0]).with(42, i.scale[1]).with(50, i.rotation.to_degrees());
        let mut e = normal(e, i.extrusion);
        e.children = self.list(&i.attribs);
        e
    }

    fn mline(&self, m: &MLine) -> Entity {
        let style = self.styles.get(&m.style).copied().unwrap_or_default();
        let mut e = Entity::new("MLINE").with(2, style).at(10, &m.base_point).with(71, f64::from(m.flags)).with(73, f64::from(m.lines_in_style));
        for v in &m.vertices {
            e = e.at(11, &v.point).at(12, &v.direction).at(13, &v.miter);
            for line in &v.lines {
                e = e.with(74, line.segment_params.len() as f64);
                e.pairs.extend(line.segment_params.iter().map(|&p| (41, p.into())));
            }
        }
        e
    }

    fn leader(&self, m: &MultiLeader) -> Entity {
        let mut e = Entity::new("MULTILEADER");
        for root in &m.context.roots {
            let end = root.connection;
            for line in &root.lines {
                e.children.push(line.points.iter().chain([&end]).fold(Entity::new("LEADER"), |e, p| e.at(10, p)));
            }
            if m.dogleg_enabled && root.landing_distance != 0.0 {
                let shelf = [0, 1].map(|k| end[k] + root.direction[k] * root.landing_distance);
                e.children.push(Entity::new("LEADER").at(10, &end).at(10, &shelf));
            }
        }
        match &m.context.content {
            MLeaderContent::Text(t) => {
                let ([x, y, _], [dx, dy, _]) = (t.location, t.direction);
                e.children.push(words_of_leader(&t.label, [x, y], [dx, dy], m.context.text_height, f64::from(t.alignment)));
            }
            MLeaderContent::Block(b) => {
                if let Some(name) = self.blocks.get(&b.block) {
                    let insert = Entity::new("INSERT").with(2, name.as_str()).at(10, &b.location);
                    e.children.push(insert.with(41, b.scale[0]).with(42, b.scale[1]).with(50, b.rotation.to_degrees()));
                }
            }
            MLeaderContent::None => {}
        }
        e
    }
}

fn corners<const N: usize>(e: Entity, corners: &[[f64; N]; 4]) -> Entity {
    corners.iter().zip(10..).fold(e, |e, (c, code)| e.at(code, c))
}

/// `vertical` is the code of the vertical alignment, which TEXT and ATTRIB keep in different places.
fn line_of_text(e: Entity, t: &Text, vertical: i32) -> Entity {
    let mut e = e.with(1, t.value.as_str()).at(10, &t.insertion).with(40, t.height).with(41, t.width_factor).with(50, t.rotation.to_degrees());
    if let Some(p) = t.alignment {
        e = e.at(11, &p);
    }
    normal(e.with(72, f64::from(t.horizontal_alignment)).with(vertical, f64::from(t.vertical_alignment)), t.extrusion)
}

fn many_lines(t: &MText) -> Entity {
    let e = Entity::new("MTEXT").with(1, t.contents.as_str()).at(10, &t.insertion).at(11, &t.x_axis_dir);
    let e = e.with(40, t.text_height).with(41, t.rect_width).with(42, t.extents_width).with(71, f64::from(t.attachment));
    normal(e, t.extrusion)
}

fn spline(s: &Spline) -> Entity {
    let e = Entity::new("SPLINE").with(71, f64::from(s.degree));
    match &s.form {
        SplineForm::Control(c) => {
            let mut e = e.with(70, yes(c.closed));
            e.pairs.extend(c.knots.iter().map(|&k| (40, k.into())));
            for (i, p) in c.points.iter().enumerate() {
                e = e.at(10, p);
                if let Some(w) = c.weights.as_ref().and_then(|w| w.get(i)) {
                    e = e.with(41, *w);
                }
            }
            e
        }
        SplineForm::Fit(f) => {
            let e = e.with(70, yes(s.flags1 & opendwg::object::SPLINE_FLAGS1_CLOSED != 0)).at(12, &f.begin_tangent).at(13, &f.end_tangent);
            f.points.iter().fold(e, |e, p| e.at(11, p))
        }
    }
}

/// In the order of a DXF, where the meaning of a code depends on what stands before it.
fn hatch(h: &Hatch) -> Entity {
    let mut e = Entity::new("HATCH").with(2, h.pattern_name.as_str()).with(70, yes(h.pattern.is_none())).with(91, h.paths.len() as f64);
    for path in &h.paths {
        match &path.edges {
            PathEdges::Polyline(p) => {
                e = e.with(92, f64::from(path.flags | 2)).with(72, 1.0).with(73, yes(p.closed)).with(93, p.vertices.len() as f64);
                for v in &p.vertices {
                    e = e.at(10, &v.point).with(42, v.bulge);
                }
            }
            PathEdges::Edges(edges) => {
                e = e.with(92, f64::from(path.flags & !2)).with(93, edges.len() as f64);
                for edge in edges {
                    e = match edge {
                        HatchEdge::Line { start, end } => e.with(72, 1.0).at(10, start).at(11, end),
                        HatchEdge::CircularArc { center, radius, start_angle, end_angle, ccw } => {
                            e.with(72, 2.0).at(10, center).with(40, *radius).with(50, start_angle.to_degrees()).with(51, end_angle.to_degrees()).with(73, yes(*ccw))
                        }
                        HatchEdge::EllipticArc { center, major_end, ratio, start_angle, end_angle, ccw } => {
                            let e = e.with(72, 3.0).at(10, center).at(11, major_end).with(40, *ratio);
                            e.with(50, start_angle.to_degrees()).with(51, end_angle.to_degrees()).with(73, yes(*ccw))
                        }
                        HatchEdge::Spline(s) => {
                            let mut e = e.with(72, 4.0).with(94, f64::from(s.degree)).with(95, s.knots.len() as f64).with(96, s.control_points.len() as f64);
                            e.pairs.extend(s.knots.iter().map(|&k| (40, k.into())));
                            for (p, w) in &s.control_points {
                                e = e.at(10, p).with(42, *w);
                            }
                            e
                        }
                    };
                }
            }
        }
    }
    e = e.with(75, f64::from(h.style));
    if let Some(p) = &h.pattern {
        e = e.with(78, p.lines.len() as f64);
        for line in &p.lines {
            e = e.with(53, line.angle.to_degrees()).with(43, line.base[0]).with(44, line.base[1]).with(45, line.offset[0]).with(46, line.offset[1]).with(79, line.dashes.len() as f64);
            e.pairs.extend(line.dashes.iter().map(|&d| (49, d.into())));
        }
    }
    normal(e, h.extrusion)
}

#[cfg(test)]
mod tests {
    use std::path::{Path, PathBuf};
    use std::sync::atomic::{AtomicUsize, Ordering};

    use opendwg::object::{Attrib, Circle, DimCommon, Dimension, HatchPattern, Layer as Row, Line, LwPolyline, MInsert, MLineElement, MLineVertex, PatternLine, Polyline2d, SplineFit, Vertex2d, Viewport, XDataApp};

    use super::*;
    use crate::{Request, Scope, overview, read_walls};

    fn sample(name: &str) -> PathBuf {
        Path::new(env!("CARGO_MANIFEST_DIR")).join("../../testbed/drawings").join(name)
    }

    fn point(e: &Entity, code: i32) -> [f64; 3] {
        let [x, y] = e.point(code).unwrap();
        [x, y, 0.0]
    }

    fn simple(e: &Entity, block: impl Fn(&str) -> Handle) -> Option<E> {
        let angle = |code: i32| e.or(code, 0.0).unwrap().to_radians();
        let circle = || Circle::new(point(e, 10), e.or(40, 0.0).unwrap());
        Some(match e.kind.as_str() {
            "LINE" => Line::new(point(e, 10), point(e, 11)).into(),
            "CIRCLE" => circle().into(),
            "ARC" => E::Arc(opendwg::object::Arc { circle: circle(), start_angle: angle(50), end_angle: angle(51) }),
            "TEXT" => {
                let mut t = Text::new(point(e, 10), e.or(40, 1.0).unwrap(), e.text(1).unwrap());
                (t.rotation, t.horizontal_alignment, t.vertical_alignment) = (angle(50), e.flags(72) as i16, e.flags(73) as i16);
                t.alignment = e.has(11).then(|| e.point(11).unwrap());
                t.into()
            }
            "MTEXT" => MText::new(point(e, 10), e.or(40, 1.0).unwrap(), 0.0, e.text(1).unwrap()).into(),
            "LWPOLYLINE" => {
                let all = |code: i32| e.pairs.iter().filter(|p| p.0 == code).map(|p| p.1.number().unwrap()).collect::<Vec<_>>();
                let (corners, _) = crate::scene::corners(e).unwrap();
                E::LwPolyline(Box::new(LwPolyline {
                    flags: if e.flags(70) & 1 == 1 { LWPOLYLINE_CLOSED } else { 0 },
                    const_width: 0.0,
                    elevation: 0.0,
                    thickness: 0.0,
                    extrusion: UP,
                    points: all(10).into_iter().zip(all(20)).map(|(x, y)| [x, y]).collect(),
                    bulges: if all(42).is_empty() { Vec::new() } else { corners.iter().map(|c| c.bulge).collect() },
                    vertex_ids: Vec::new(),
                    widths: Vec::new(),
                    read_points: Default::default(),
                }))
            }
            "INSERT" => {
                let mut i = Insert::new(block(e.text(2).unwrap()), point(e, 10));
                (i.scale, i.rotation) = ([e.or(41, 1.0).unwrap(), e.or(42, 1.0).unwrap(), 1.0], angle(50));
                i.into()
            }
            "DIMENSION" if e.has(13) => {
                let [def_point, ext1, ext2] = [10, 13, 14].map(|code| point(e, code));
                let kind = match e.flags(70) {
                    0 => DimKind::Linear { ext1, ext2, def_point, ext_line_rotation: 0.0, rotation: angle(50) },
                    _ => DimKind::Aligned { ext1, ext2, def_point, ext_line_rotation: 0.0 },
                };
                let common = DimCommon {
                    class_version: 0,
                    extrusion: UP,
                    text_midpoint: e.point(11).unwrap(),
                    elevation: 0.0,
                    flags: 0,
                    user_text: e.text(1).unwrap().to_owned(),
                    text_rotation: 0.0,
                    horiz_dir: 0.0,
                    ins_scale: [1.0; 3],
                    ins_rotation: 0.0,
                    attachment: 5,
                    line_spacing_style: 1,
                    line_spacing_factor: 1.0,
                    measurement: 0.0,
                    unknown_73: false,
                    flip_arrows: [false; 2],
                    clone_point: [0.0; 2],
                    dimstyle: Handle(0),
                    block: e.text(2).map_or(Handle(0), block),
                };
                E::Dimension(Box::new(Dimension { common, kind, read: Default::default() }))
            }
            _ => return None,
        })
    }

    const UP: [f64; 3] = [0.0, 0.0, 1.0];

    /// The model of a DXF as the library would keep it.
    fn drawn(from: &Document) -> Drawing {
        let mut d = Drawing::new();
        d.header.insunits = from.unit as i16;
        let mut layers: HashMap<String, Handle> = d.layers().map(|(h, l)| (l.entry.name.to_lowercase(), h)).collect();
        for (name, block) in &from.blocks {
            // Only CAD itself may name a block with an asterisk.
            let h = d.add_block(&name.replace('*', "_")).unwrap();
            let record = d.block_record_mut(h).unwrap();
            (record.entry.name, record.base_point) = (name.clone(), [block.base[0], block.base[1], 0.0]);
        }
        let named = |d: &Drawing| d.block_records().map(|(h, b)| (b.entry.name.to_lowercase(), h)).collect::<HashMap<_, _>>();
        let blocks = named(&d);
        if !from.known_as.is_empty() {
            // Another application cannot be added, but one that nothing refers to can be renamed.
            let app = d.objects().find(|(_, o)| matches!(o, Object::Other { object: NonGraphical::AppId(a), .. } if a.entry.name == "AcadAnnoPO")).unwrap().0;
            if let Some(Object::Other { object: NonGraphical::AppId(a), .. }) = d.get_mut(app) {
                a.entry.name = ORIGINAL.into();
            }
            for (name, original) in &from.known_as {
                let items = vec![XDataItem::Short(1), XDataItem::Handle(blocks[&original.to_lowercase()])];
                d.get_mut(blocks[name]).unwrap().object_common_mut().xdata.push(XDataApp { app, items });
            }
        }
        let model = d.model_space();
        for (owner, entities) in from.blocks.iter().map(|(name, b)| (blocks[name], &b.entities)).chain([(model, &from.entities)]) {
            for e in entities {
                let layer = e.text(8).unwrap_or("0");
                let layer = *layers.entry(layer.to_lowercase()).or_insert_with(|| {
                    let mut row = Row::new(layer);
                    row.off = from.layers.iter().any(|l| l.name == layer && l.off);
                    d.add_layer(row).unwrap()
                });
                let common = EntityCommon::new(layer);
                if e.kind == "POLYLINE" {
                    let line = Polyline2d { flags: e.flags(70) as i16, curve_type: 0, start_width: 0.0, end_width: 0.0, thickness: 0.0, elevation: 0.0, extrusion: UP, vertices: EntityList::Owned(Vec::new()), seqend: Handle(0) };
                    let corner = |v: &Entity| Vertex2d { flags: 0, point: point(v, 10), start_width: 0.0, end_width: 0.0, bulge: 0.0, id: 0, tangent_dir: 0.0 };
                    let corners = e.children.iter().map(|v| (common.clone(), E::Vertex2d(corner(v)))).collect();
                    d.add_polyline(owner, (common, E::Polyline2d(line)), corners).unwrap();
                } else if let Some(entity) = simple(e, |name| blocks[&name.to_lowercase()]) {
                    let value = |a: &Entity| {
                        let text = Text::new(point(a, 10), a.or(40, 1.0).unwrap(), a.text(1).unwrap());
                        Attrib { text, version: 0, attribute_type: 1, mtext: None, tag: a.text(2).unwrap().to_owned(), field_length: 0, flags: a.flags(70) as u8, lock_position: false }
                    };
                    let values: Vec<_> = e.children.iter().map(|a| (common.clone(), value(a))).collect();
                    if values.is_empty() { d.add_entity(owner, common, entity).map(drop) } else { d.add_insert_with_attribs(owner, (common, entity), values).map(drop) }.unwrap();
                }
            }
        }
        d
    }

    /// What `read` says of the same bytes saved as a DWG.
    fn saved<T>(d: &Drawing, read: impl Fn(&Path) -> T) -> T {
        static COUNT: AtomicUsize = AtomicUsize::new(0);
        let file = std::env::temp_dir().join(format!("archi_saved_{}_{}.dwg", std::process::id(), COUNT.fetch_add(1, Ordering::Relaxed)));
        std::fs::write(&file, d.to_bytes().unwrap()).unwrap();
        let out = read(&file);
        std::fs::remove_file(&file).unwrap();
        out
    }

    /// Numbers of a reading without the noise of the last digits.
    fn told(value: &(impl serde::Serialize + ?Sized)) -> String {
        fn round(v: serde_json::Value) -> serde_json::Value {
            use serde_json::Value as V;
            match v {
                V::Number(n) => V::from(((n.as_f64().unwrap() * 1e4).round() + 0.0) / 1e4),
                V::Array(list) => list.into_iter().map(round).collect(),
                V::Object(map) => map.into_iter().map(|(k, v)| (k, round(v))).collect(),
                other => other,
            }
        }
        serde_json::to_string_pretty(&round(serde_json::to_value(value).unwrap())).unwrap()
    }

    #[test]
    fn the_same_drawing_reads_alike_from_both_formats() {
        for name in ["wall", "wall_turned", "wall_metres", "wall_cp1251", "plan", "piers", "triangle", "wings", "three_lines", "arc_wall", "no_jambs"] {
            let dxf = sample(&format!("{name}.dxf"));
            // In the old drawing with a code page of its own the layer of the walls is named in Russian.
            let walls = overview(&dxf, &Scope::default()).unwrap().layers.iter().map(|l| l.name.clone()).filter(|l| l == "Walls" || l.starts_with('\u{421}')).collect();
            let request = Request { wall_layers: walls, ..Request::default() };
            let dwg = drawn(&crate::file::load(&dxf).unwrap());
            let (mut seen, read) = saved(&dwg, |file| (overview(file, &Scope::default()).unwrap(), read_walls(file, &request).unwrap()));
            // Every DWG has the layer 0, used or not.
            seen.layers.retain(|l| l.name != "0" || l.lines + l.texts + l.blocks > 0);
            assert_eq!(told(&seen), told(&overview(&dxf, &Scope::default()).unwrap()), "{name}");
            let other = read_walls(&dxf, &request).unwrap();
            assert_eq!((told(&read.model.walls), told(&read.unclear), told(&read.texts)), (told(&other.model.walls), told(&other.unclear), told(&other.texts)), "{name}");
        }
    }

    #[test]
    fn objects_are_told_alike_from_both_formats() {
        let dxf = sample("objects.dxf");
        let mut from = crate::file::load(&dxf).unwrap();
        // Hatches are compared elsewhere.
        from.entities.retain(|e| e.kind != "HATCH");
        let layers = ["Axes", "Columns", "Equipment", "Doors", "Dimensions", "Boards"].map(str::to_owned);
        let read = |file: &Path| (crate::objects(file, &layers, &[], &Scope::default()).unwrap().objects, overview(file, &Scope::default()).unwrap());
        let ((told_dwg, seen), (told_dxf, other)) = (saved(&drawn(&from), read), read(&dxf));
        assert_eq!(told_dwg.len(), told_dxf.len());
        for (dwg, dxf) in told_dwg.iter().zip(&told_dxf) {
            // The names of the blocks of a drawing are kept in lower case.
            assert_eq!(told(dwg).to_lowercase(), told(dxf).to_lowercase());
        }
        assert_eq!((told(&seen.axes), told(&seen.dimensions)), (told(&other.axes), told(&other.dimensions)));
    }

    fn window(e: &Entity, frozen: Vec<Handle>) -> E {
        let number = |code: i32| e.or(code, 0.0).unwrap();
        let none = Handle(0);
        E::Viewport(Box::new(Viewport {
            center: point(e, 10),
            width: number(40),
            height: number(41),
            view_target: point(e, 17),
            view_direction: UP,
            twist_angle: number(51).to_radians(),
            view_height: number(45),
            lens_length: 50.0,
            front_clip: 0.0,
            back_clip: 0.0,
            snap_angle: 0.0,
            view_center: e.point(12).unwrap(),
            snap_base: [0.0; 2],
            snap_spacing: [10.0; 2],
            grid_spacing: [10.0; 2],
            circle_zoom: 100,
            grid_major: 5,
            status_flags: number(90) as i32,
            style_sheet: String::new(),
            render_mode: 0,
            ucs_at_origin: false,
            ucs_per_viewport: false,
            ucs_origin: [0.0; 3],
            ucs_x_axis: [1.0, 0.0, 0.0],
            ucs_y_axis: [0.0, 1.0, 0.0],
            ucs_elevation: 0.0,
            ucs_ortho_type: 0,
            shade_plot_mode: 0,
            use_default_lights: true,
            default_lighting_type: 1,
            brightness: 0.0,
            contrast: 0.0,
            ambient_color: opendwg::Color::ByLayer,
            frozen_layers: frozen,
            clip_boundary: none,
            vp_ent_header: None,
            named_ucs: none,
            base_ucs: none,
            background: none,
            visual_style: none,
            shade_plot: none,
            sun: none,
        }))
    }

    #[test]
    fn a_sheet_with_windows_reads_alike_from_both_formats() {
        let dxf = sample("sheets.dxf");
        let from = crate::file::load(&dxf).unwrap();
        let mut d = drawn(&from);
        let (tab, sheet) = d.layouts().into_iter().map(|(h, l)| (h, l.block_record)).find(|(_, b)| *b != d.model_space()).unwrap();
        let Some(Object::Other { object: NonGraphical::Layout(l), .. }) = d.get_mut(tab) else { panic!("no layout") };
        l.name = "A-1".into();
        let p = &mut l.plot;
        (p.margins, p.paper_width, p.paper_height, p.rotation, p.paper_units, p.plot_type, p.custom_scale) = ([5.0; 4], 297.0, 420.0, 1, 1, 5, [1.0, 1.0]);
        let layer = |d: &Drawing, name: &str| d.layer_by_name(name).unwrap();
        let common = EntityCommon::new(layer(&d, "0"));
        // The sheet itself comes first.
        let whole = Entity::new("VIEWPORT").at(10, &[150.0, 150.0]).with(40, 300.0).with(41, 200.0).with(45, 1.0).at(12, &[0.0; 2]).at(17, &[0.0; 2]);
        d.add_entity(sheet, common.clone(), window(&whole, Vec::new())).unwrap();
        for e in &from.sheets[0].entities {
            let entity = match e.kind.as_str() {
                "VIEWPORT" => window(e, e.pairs.iter().filter(|p| p.0 == FROZEN_HERE).map(|p| layer(&d, &p.1.to_string())).collect()),
                _ => simple(e, |_| Handle(0)).unwrap(),
            };
            d.add_entity(sheet, EntityCommon::new(layer(&d, e.text(8).unwrap())), entity).unwrap();
        }
        let scope = Scope { sheet: Some("A-1".into()), ..Scope::default() };
        let (seen, on_sheet) = saved(&d, |file| (overview(file, &Scope::default()).unwrap(), overview(file, &scope).unwrap()));
        let other = overview(&dxf, &Scope::default()).unwrap();
        assert_eq!((told(&seen.parts), told(&seen.sheets)), (told(&other.parts), told(&other.sheets[..1])));
        assert_eq!(told(&on_sheet), told(&overview(&dxf, &scope).unwrap()));
    }

    fn numbers(e: &Entity, code: i32) -> Vec<f64> {
        e.pairs.iter().filter(|p| p.0 == code).map(|p| (p.1.number().unwrap() * 1e9).round() / 1e9).collect()
    }

    #[test]
    fn angles_are_in_degrees_and_lists_keep_their_order() {
        let mut d = Drawing::new();
        let (model, common) = (d.model_space(), EntityCommon::new(d.header.clayer));
        let half = std::f64::consts::PI;
        let mut add = |entity: E| {
            let h = d.add_entity(model, common.clone(), entity).unwrap();
            let entities = convert(&d).entities;
            let _ = h;
            entities.into_iter().next_back().unwrap()
        };
        let mut t = Text::new([1.0, 2.0, 0.0], 250.0, "A-1");
        (t.rotation, t.alignment, t.horizontal_alignment, t.vertical_alignment) = (half / 2.0, Some([5.0, 6.0]), 1, 2);
        let got = add(t.clone().into());
        assert_eq!((got.text(1), numbers(&got, 50), numbers(&got, 11), numbers(&got, 21), got.flags(72), got.flags(73)), (Some("A-1"), vec![90.0], vec![5.0], vec![6.0], 1, 2));

        let fit = SplineFit { fit_tol: 0.0, begin_tangent: [1.0, 0.0, 0.0], end_tangent: [0.0; 3], points: vec![[0.0; 3], [100.0, 50.0, 0.0], [200.0, 0.0, 0.0]] };
        let got = add(E::Spline(Box::new(Spline { degree: 3, flags1: 9, knot_parameter: 0, form: SplineForm::Fit(fit), read: Default::default() })));
        assert_eq!((numbers(&got, 11), numbers(&got, 12), numbers(&got, 13), got.has(10)), (vec![0.0, 100.0, 200.0], vec![1.0], vec![0.0], false));

        let arc = HatchEdge::CircularArc { center: [0.0; 2], radius: 100.0, start_angle: 0.0, end_angle: half, ccw: true };
        let line = HatchEdge::Line { start: [-100.0, 0.0], end: [100.0, 0.0] };
        let pattern = PatternLine { angle: half / 4.0, base: [1.0, 2.0], offset: [-3.0, 3.0], dashes: vec![4.0, -5.0] };
        let hatched = Hatch {
            gradient: Default::default(),
            elevation: 0.0,
            extrusion: UP,
            pattern_name: "ANSI31".into(),
            associative: false,
            paths: vec![opendwg::object::BoundaryPath { flags: 1, edges: PathEdges::Edges(vec![arc, line]), boundary_objects: Vec::new() }],
            style: 0,
            pattern_type: 1,
            pattern: Some(HatchPattern { angle: 0.0, scale: 1.0, double: false, lines: vec![pattern] }),
            pixel_size: 0.0,
            seed_points: Vec::new(),
            read_pattern: Default::default(),
        };
        let crate::hatch::Body { loops, families, .. } = crate::hatch::read(&add(E::Hatch(Box::new(hatched)))).unwrap();
        assert!(loops[0].iter().flatten().any(|p| p[0].abs() < 1e-6 && (p[1] - 100.0).abs() < 1e-6), "the top of the arc");
        let f = &families[0];
        assert_eq!((f.from, f.step, f.dashes.as_slice()), ([1.0, 2.0], [-3.0, 3.0], &[4.0, -5.0][..]));
        assert!((f.along[0] - 0.5f64.sqrt()).abs() < 1e-9 && (f.along[1] - 0.5f64.sqrt()).abs() < 1e-9);
    }

    #[test]
    fn a_wall_drawn_as_a_multiline_is_read() {
        let mut d = Drawing::new();
        d.header.insunits = 4;
        let walls = d.add_layer(Row::new("Walls")).unwrap();
        let style = d.objects().find_map(|(h, o)| matches!(o, Object::Other { object: NonGraphical::MLineStyle(_), .. }).then_some(h)).unwrap();
        if let Some(Object::Other { object: NonGraphical::MLineStyle(s), .. }) = d.get_mut(style) {
            s.flags |= 16 | 256;
        }
        let corner = |x: f64| MLineVertex {
            point: [x, 0.0, 0.0],
            direction: [1.0, 0.0, 0.0],
            miter: [0.0, 1.0, 0.0],
            lines: [100.0, -100.0].map(|p| MLineElement { segment_params: vec![p, 0.0], fill_params: Vec::new() }).to_vec(),
        };
        let mline = MLine { scale: 200.0, justification: 1, base_point: [0.0; 3], extrusion: UP, flags: 1, lines_in_style: 2, vertices: vec![corner(0.0), corner(6000.0)], style };
        let model = d.model_space();
        d.add_entity(model, EntityCommon::new(walls), E::MLine(Box::new(mline))).unwrap();
        let read = saved(&d, |file| read_walls(file, &Request { wall_layers: vec!["Walls".into()], ..Request::default() }).unwrap());
        assert!(read.unclear.is_empty(), "{:?}", read.unclear);
        let wall = &read.model.walls[0];
        assert_eq!((wall.start_mm, wall.end_mm, wall.thickness_mm()), ([0.0, 0.0], [6000.0, 0.0], Some(200.0)));
    }

    #[test]
    fn nameless_blocks_do_not_get_mixed_up_and_what_is_off_is_not_read() {
        let mut d = Drawing::new();
        d.header.insunits = 4;
        let layer = d.header.clayer;
        let (model, common) = (d.model_space(), EntityCommon::new(layer));
        let line = |x: f64| -> E { Line::new([x, 0.0, 0.0], [x, 100.0, 0.0]).into() };
        let two = ["a", "b"].map(|name| d.add_block(name).unwrap());
        for (block, x) in two.into_iter().zip([10.0, 20.0]) {
            d.add_entity(block, common.clone(), line(x)).unwrap();
            let off = EntityCommon { invisible: true, ..common.clone() };
            d.add_entity(block, off, line(x + 1.0)).unwrap();
            d.block_record_mut(block).unwrap().entry.name = "*U".into();
        }
        let mut row = Row::new("Furniture");
        row.frozen = true;
        let frozen = d.add_layer(row).unwrap();
        d.add_entity(model, common.clone(), Insert::new(two[0], [0.0; 3]).into()).unwrap();
        d.add_entity(model, common.clone(), E::MInsert(MInsert { insert: Insert::new(two[1], [1000.0, 0.0, 0.0]), columns: 3, rows: 1, column_spacing: 500.0, row_spacing: 0.0, read_attrib_code: Default::default() })).unwrap();
        d.add_entity(model, EntityCommon::new(frozen), Insert::new(two[1], [9000.0, 0.0, 0.0]).into()).unwrap();
        d.add_entity(model, EntityCommon::new(frozen), line(7000.0)).unwrap();
        let scene = crate::scene::build(&convert(&d), &crate::Look { mm: 1.0, ..Default::default() }).unwrap().0;
        let mut x: Vec<f64> = scene.segments.iter().map(|s| s.a[0]).collect();
        x.sort_by(f64::total_cmp);
        assert_eq!(x, [10.0, 1020.0, 1520.0, 2020.0, 7000.0], "the insides of a block on a frozen layer are not seen");
        assert_eq!(scene.extents().unwrap().max_mm, [2020.0, 100.0]);
        let hidden: Vec<_> = scene.layers(["Furniture"]).into_iter().filter(|l| l.hidden).map(|l| (l.name, l.lines, l.blocks)).collect();
        assert_eq!(hidden, [("Furniture".to_owned(), 1, 1)]);
    }

    #[test]
    fn attributes_of_an_insert_are_texts() {
        let mut d = Drawing::new();
        let (model, common) = (d.model_space(), EntityCommon::new(d.header.clayer));
        let block = d.add_block("Door").unwrap();
        let mark = |value: &str, flags: u8| Attrib { text: Text::new([1.0, 2.0, 0.0], 100.0, value), version: 0, attribute_type: 1, mtext: None, tag: "MARK".into(), field_length: 0, flags, lock_position: false };
        d.add_insert_with_attribs(model, (common.clone(), Insert::new(block, [0.0; 3]).into()), vec![(common.clone(), mark("D-1", 0)), (common, mark("hidden", 1))]).unwrap();
        let read = convert(&Drawing::from_bytes(&d.to_bytes().unwrap()).unwrap());
        let texts: Vec<String> = crate::scene::build(&read, &crate::Look { mm: 1.0, ..Default::default() }).unwrap().0.texts().into_iter().map(|t| t.text).collect();
        assert_eq!(texts, ["D-1"]);
    }

    #[test]
    fn files_that_cannot_be_read_are_told_apart() {
        let why = |name: &str, bytes: &[u8]| {
            let file = std::env::temp_dir().join(format!("archi_bad_{}_{name}", std::process::id()));
            std::fs::write(&file, bytes).unwrap();
            let e = overview(&file, &Scope::default()).unwrap_err().message;
            std::fs::remove_file(&file).unwrap();
            e
        };
        assert!(why("empty.dwg", &[255; 5000]).contains("spoilt"));
        assert!(why("old.dwg", b"AC1014\0\0\0").contains("R14"));
        assert!(why("new.dwg", b"AC1099\0\0\0").contains("AC1099"));
        let whole = drawn(&crate::file::load(&sample("wall.dxf")).unwrap()).to_bytes().unwrap();
        assert!(why("cut.dwg", &whole[..whole.len() / 2]).contains("damaged"));
    }
}
