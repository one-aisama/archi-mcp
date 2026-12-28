//! An IFC file that is written here line by line: a room with a window and a door, in metres.

use std::path::PathBuf;

use archi_core::model::{OpeningUse, Side};
use archi_drawings::{PictureRequest, Request, Scope, Shape, objects, overview, picture, read_walls};

struct Temp(PathBuf);

impl Drop for Temp {
    fn drop(&mut self) {
        let _ = std::fs::remove_file(&self.0);
    }
}

fn saved(name: &str, text: &str) -> Temp {
    let file = std::env::temp_dir().join(format!("archi-ifc-{}-{name}", std::process::id()));
    std::fs::write(&file, text).unwrap();
    Temp(file)
}

#[derive(Default)]
struct Ifc {
    lines: Vec<String>,
}

impl Ifc {
    fn add(&mut self, entity: impl AsRef<str>) -> String {
        self.lines.push(format!("#{}={};", self.lines.len() + 1, entity.as_ref()));
        format!("#{}", self.lines.len())
    }

    fn point(&mut self, p: &[f64]) -> String {
        let p: Vec<String> = p.iter().map(|v| format!("{v:.6}")).collect();
        self.add(format!("IFCCARTESIANPOINT(({}))", p.join(",")))
    }

    fn axes(&mut self, at: [f64; 3], x: [f64; 2]) -> String {
        let o = self.point(&at);
        let z = self.add("IFCDIRECTION((0.,0.,1.))");
        let x = self.add(format!("IFCDIRECTION(({:.9},{:.9},0.))", x[0], x[1]));
        self.add(format!("IFCAXIS2PLACEMENT3D({o},{z},{x})"))
    }

    fn placed(&mut self, on: &str, at: [f64; 3], x: [f64; 2]) -> String {
        let axes = self.axes(at, x);
        self.add(format!("IFCLOCALPLACEMENT({on},{axes})"))
    }

    /// A box from x0..x1, y0..y1 of the own coordinates, extruded up by `high`.
    fn prism(&mut self, from: [f64; 2], to: [f64; 2], high: f64) -> String {
        let corners = [[from[0], from[1]], [to[0], from[1]], [to[0], to[1]], [from[0], to[1]], [from[0], from[1]]];
        let points: Vec<String> = corners.iter().map(|p| self.point(p)).collect();
        let line = self.add(format!("IFCPOLYLINE(({}))", points.join(",")));
        let profile = self.add(format!("IFCARBITRARYCLOSEDPROFILEDEF(.AREA.,$,{line})"));
        let axes = self.axes([0.0; 3], [1.0, 0.0]);
        let up = self.add("IFCDIRECTION((0.,0.,1.))");
        self.add(format!("IFCEXTRUDEDAREASOLID({profile},{axes},{up},{high:.6})"))
    }

    fn shape(&mut self, body: &str, axis: Option<f64>) -> String {
        let mut shapes = vec![self.add(format!("IFCSHAPEREPRESENTATION($,'Body','SweptSolid',({body}))"))];
        if let Some(long) = axis {
            let (a, b) = (self.point(&[0.0, 0.0]), self.point(&[long, 0.0]));
            let line = self.add(format!("IFCPOLYLINE(({a},{b}))"));
            shapes.push(self.add(format!("IFCSHAPEREPRESENTATION($,'Axis','Curve2D',({line}))")));
        }
        self.add(format!("IFCPRODUCTDEFINITIONSHAPE($,$,({}))", shapes.join(",")))
    }

    fn text(&self) -> String {
        format!("ISO-10303-21;\nHEADER;FILE_SCHEMA(('IFC4'));ENDSEC;\nDATA;\n{}\nENDSEC;\nEND-ISO-10303-21;\n", self.lines.join("\n"))
    }
}

/// Four walls around 6 x 4 m between their axes, 0.3 thick (0.2 of blocks inside and 0.1 of insulation outside),
/// turned by `degrees`, on a floor at 3 m. The lower wall holds a window and a door.
fn room(degrees: f64) -> String {
    let mut f = Ifc::default();
    let metre = f.add("IFCSIUNIT(*,.LENGTHUNIT.,$,.METRE.)");
    f.add(format!("IFCUNITASSIGNMENT(({metre}))"));
    let storey_place = f.placed("$", [0.0, 0.0, 3.0], [1.0, 0.0]);
    let storey = f.add(format!("IFCBUILDINGSTOREY('s',$,'Level\\X2\\0020\\X0\\2',$,$,{storey_place},$,$,.ELEMENT.,3.)"));
    let brick = f.add("IFCMATERIAL('M\\X2\\00FC\\X0\\ll')");
    let wool = f.add("IFCMATERIAL('Insulation')");
    // The wall runs along its axis in the middle of the blocks; the insulation is on its right, outside the room.
    let inner = f.add(format!("IFCMATERIALLAYER({brick},0.2,.F.)"));
    let outer = f.add(format!("IFCMATERIALLAYER({wool},0.1,.F.)"));
    let set = f.add(format!("IFCMATERIALLAYERSET(({outer},{inner}),'w')"));
    let usage = f.add(format!("IFCMATERIALLAYERSETUSAGE({set},.AXIS2.,.POSITIVE.,-0.2)"));
    let yes = f.add("IFCPROPERTYSINGLEVALUE('IsExternal',$,IFCBOOLEAN(.T.),$)");
    let common = f.add(format!("IFCPROPERTYSET('p',$,'Pset_WallCommon',$,({yes}))"));
    let (cos, sin) = (degrees.to_radians().cos(), degrees.to_radians().sin());
    let turn = |p: [f64; 2]| [p[0] * cos - p[1] * sin, p[0] * sin + p[1] * cos];
    let mut walls = Vec::new();
    for (start, way, long) in [([0.0, 0.0], [1.0, 0.0], 6.0), ([6.0, 0.0], [0.0, 1.0], 4.0), ([6.0, 4.0], [-1.0, 0.0], 6.0), ([0.0, 4.0], [0.0, -1.0], 4.0)] {
        let at = turn(start);
        let place = f.placed(&storey_place, [at[0], at[1], 0.0], turn(way));
        let body = f.prism([0.0, -0.2], [long, 0.1], 2.8);
        let shape = f.shape(&body, Some(long));
        walls.push((f.add(format!("IFCWALL('w{}',$,'W',$,$,{place},{shape},$)", walls.len())), place));
    }
    let all: Vec<&str> = walls.iter().map(|w| w.0.as_str()).collect();
    let all = all.join(",");
    f.add(format!("IFCRELASSOCIATESMATERIAL('m',$,$,$,({all}),{usage})"));
    f.add(format!("IFCRELDEFINESBYPROPERTIES('d',$,$,$,({all}),{common})"));
    let mut held = vec![all];
    for (kind, left, wide, bottom, high) in [("IFCWINDOW", 1.0, 1.5, 0.9, 1.4), ("IFCDOOR", 4.0, 0.9, 0.0, 2.1)] {
        let place = f.placed(&walls[0].1, [left, 0.0, bottom], [1.0, 0.0]);
        let body = f.prism([0.0, -0.3], [wide, 0.2], high);
        let shape = f.shape(&body, None);
        let hole = f.add(format!("IFCOPENINGELEMENT('o{left}',$,'hole',$,$,{place},{shape},$)"));
        let filling = f.add(format!("{kind}('f{left}',$,'{kind}',$,$,{place},$,$,$,$)"));
        f.add(format!("IFCRELVOIDSELEMENT('v{left}',$,$,$,{},{hole})", walls[0].0));
        f.add(format!("IFCRELFILLSELEMENT('r{left}',$,$,$,{hole},{filling})"));
        held.push(filling);
    }
    let body = f.prism([0.0, 0.1], [5.8, 3.9], 2.8);
    let shape = f.shape(&body, None);
    let place = f.placed(&storey_place, [0.1, 0.0, 0.0], [1.0, 0.0]);
    let space = f.add(format!("IFCSPACE('r',$,'101',$,$,{place},{shape},'Room',.ELEMENT.,$,$)"));
    f.add(format!("IFCRELAGGREGATES('a',$,$,$,{storey},({space}))"));
    f.add(format!("IFCRELCONTAINEDINSPATIALSTRUCTURE('c',$,$,$,({}),{storey})", held.join(",")));
    let (a, b) = (f.point(&[-1.0, 0.0]), f.point(&[7.0, 0.0]));
    let line = f.add(format!("IFCPOLYLINE(({a},{b}))"));
    let axis = f.add(format!("IFCGRIDAXIS('A',{line},.T.)"));
    let place = f.placed("$", [0.0; 3], [1.0, 0.0]);
    f.add(format!("IFCGRID('g',$,'g',$,$,{place},$,({axis}),({axis}),$)"));
    f.text()
}

fn near(a: f64, b: f64) -> bool {
    (a - b).abs() <= 1.0
}

fn request() -> Request {
    Request { wall_layers: vec!["Walls".into()], ..Request::default() }
}

fn check(degrees: f64) {
    // The name says nothing: the file is known by how it begins.
    let file = saved(&format!("room{degrees}.txt"), &room(degrees));
    let reading = read_walls(&file.0, &request()).unwrap();
    let model = &reading.model;
    assert_eq!(model.levels.len(), 1);
    assert_eq!((model.levels[0].name.as_str(), model.levels[0].elevation_mm), ("Level 2", 3000.0));
    assert_eq!(model.walls.len(), 4, "{:#?}", reading.unclear);
    let (cos, sin) = (degrees.to_radians().cos(), degrees.to_radians().sin());
    let turn = |p: [f64; 2]| [p[0] * cos - p[1] * sin, p[0] * sin + p[1] * cos];
    let w = &model.walls[0];
    // The middle of the body is 50 mm to the right of the axis of the file.
    for (got, want) in [(w.start_mm, turn([0.0, -50.0])), (w.end_mm, turn([6000.0, -50.0]))] {
        assert!(near(got[0], want[0]) && near(got[1], want[1]), "{got:?} {want:?}");
    }
    assert!(near(w.drawn_mm.unwrap(), 300.0) && near(w.height_mm.unwrap(), 2800.0) && near(w.bottom_mm.unwrap(), 0.0), "{w:?}");
    assert_eq!((w.external, w.outside), (Some(true), Some(Side::Right)));
    assert_eq!(w.layers.iter().map(|l| l.thickness_mm.unwrap()).collect::<Vec<_>>(), [100.0, 200.0]);
    let holes: Vec<_> = w.openings.iter().map(|o| (o.usage.unwrap(), o.left_mm.round(), o.width_mm.round(), o.bottom_mm.unwrap().round(), o.height_mm.unwrap().round())).collect();
    assert_eq!(holes, [(OpeningUse::Window, 1000.0, 1500.0, 900.0, 1400.0), (OpeningUse::Door, 4000.0, 900.0, 0.0, 2100.0)]);
}

#[test]
fn walls_and_openings_are_taken_as_the_file_says() {
    check(0.0);
}

#[test]
fn a_turned_room_reads_the_same() {
    check(37.0);
}

#[test]
fn rooms_axes_and_properties_are_told() {
    let file = saved("told.ifc", &room(0.0));
    let seen = overview(&file.0, &Scope::default()).unwrap();
    assert!(seen.layers.iter().any(|l| l.name == "Level 2 | Rooms"), "{:?}", seen.layers);
    assert_eq!(seen.axes.iter().map(|a| (a.name.as_str(), a.from_mm, a.to_mm)).collect::<Vec<_>>()[0], ("A", [-1000.0, 0.0], [7000.0, 0.0]));
    assert!(seen.texts.iter().any(|t| t.text == "101 Room"));
    let rooms = objects(&file.0, &["Rooms".into()], &[], &Scope::default()).unwrap();
    let [room] = rooms.objects.as_slice() else { panic!("{rooms:?}") };
    let Shape::Polyline { area_m2, .. } = &room.shape else { panic!("{room:?}") };
    assert_eq!(*area_m2, Some(22.04));
    let walls = objects(&file.0, &["Level 2 | Walls".into()], &[], &Scope::default()).unwrap();
    let about = walls.objects[0].about.as_ref().unwrap();
    assert_eq!(about["properties"]["Pset_WallCommon"]["IsExternal"], true);
    assert_eq!(about["materials"][0], "Insulation 100");
    assert!(objects(&file.0, &["Roofs".into()], &[], &Scope::default()).is_err());
    let drawn = picture(&file.0, &PictureRequest { walls: Some(request()), ..PictureRequest::default() }).unwrap();
    assert_eq!(drawn.walls, 4);
}

#[test]
fn a_broken_file_is_refused_with_its_line() {
    let file = saved("broken.ifc", "ISO-10303-21;\nDATA;\n#1=IFCWALL(\n");
    let error = overview(&file.0, &Scope::default()).unwrap_err();
    assert!(error.message.contains("line"), "{error}");
}

/// A quarter of a circle of 5 m, the body from 4.8 to 5.1 m from the centre, with a hole of 1 m in the middle of it.
fn curved() -> String {
    let mut f = Ifc::default();
    let metre = f.add("IFCSIUNIT(*,.LENGTHUNIT.,$,.METRE.)");
    f.add(format!("IFCUNITASSIGNMENT(({metre}))"));
    let storey_place = f.placed("$", [0.0; 3], [1.0, 0.0]);
    let storey = f.add(format!("IFCBUILDINGSTOREY('s',$,'1',$,$,{storey_place},$,$,.ELEMENT.,0.)"));
    let place = f.placed(&storey_place, [0.0; 3], [1.0, 0.0]);
    let half = std::f64::consts::FRAC_1_SQRT_2;
    let points = [[5.1, 0.0], [5.1 * half, 5.1 * half], [0.0, 5.1], [0.0, 4.8], [4.8 * half, 4.8 * half], [4.8, 0.0]];
    let list = points.map(|p| format!("({:.9},{:.9})", p[0], p[1])).join(",");
    let list = f.add(format!("IFCCARTESIANPOINTLIST2D(({list}))"));
    let ring = f.add(format!("IFCINDEXEDPOLYCURVE({list},(IFCARCINDEX((1,2,3)),IFCLINEINDEX((3,4)),IFCARCINDEX((4,5,6)),IFCLINEINDEX((6,1))),$)"));
    let profile = f.add(format!("IFCARBITRARYCLOSEDPROFILEDEF(.AREA.,$,{ring})"));
    let axes = f.axes([0.0; 3], [1.0, 0.0]);
    let up = f.add("IFCDIRECTION((0.,0.,1.))");
    let body = f.add(format!("IFCEXTRUDEDAREASOLID({profile},{axes},{up},2.8)"));
    let circle = {
        let axes = f.axes([0.0; 3], [1.0, 0.0]);
        f.add(format!("IFCCIRCLE({axes},5.)"))
    };
    let axis = f.add(format!("IFCTRIMMEDCURVE({circle},(IFCPARAMETERVALUE(0.)),(IFCPARAMETERVALUE(1.5707963268)),.T.,.PARAMETER.)"));
    let solid = f.add(format!("IFCSHAPEREPRESENTATION($,'Body','SweptSolid',({body}))"));
    let line = f.add(format!("IFCSHAPEREPRESENTATION($,'Axis','Curve2D',({axis}))"));
    let shape = f.add(format!("IFCPRODUCTDEFINITIONSHAPE($,$,({solid},{line}))"));
    let wall = f.add(format!("IFCWALL('w',$,'W',$,$,{place},{shape},$)"));
    // The hole goes straight through along the radius at 45 degrees.
    let hole_place = f.placed(&place, [0.0; 3], [half, half]);
    let cut = f.prism([4.5, -0.5], [5.4, 0.5], 2.1);
    let hole_shape = f.shape(&cut, None);
    let hole = f.add(format!("IFCOPENINGELEMENT('o',$,'hole',$,$,{hole_place},{hole_shape},$)"));
    f.add(format!("IFCRELVOIDSELEMENT('v',$,$,$,{wall},{hole})"));
    f.add(format!("IFCRELCONTAINEDINSPATIALSTRUCTURE('c',$,$,$,({wall}),{storey})"));
    f.text()
}

#[test]
fn a_wall_along_an_arc_is_read_with_its_hole() {
    let file = saved("curved.ifc", &curved());
    let reading = read_walls(&file.0, &request()).unwrap();
    let [w] = reading.model.walls.as_slice() else { panic!("{:#?}", reading.unclear) };
    for (got, want) in [(w.start_mm, [4950.0, 0.0]), (w.end_mm, [0.0, 4950.0])] {
        assert!(near(got[0], want[0]) && near(got[1], want[1]), "{got:?} {want:?}");
    }
    // Counterclockwise, so the middle stands off to the right.
    assert!(near(w.bulge_mm.unwrap(), -1449.8) && near(w.drawn_mm.unwrap(), 300.0) && near(w.length_mm(), 7775.4), "{w:?}");
    let [hole] = w.openings.as_slice() else { panic!("{:#?}", reading.unclear) };
    assert!(near(hole.width_mm, 1001.7) && near(hole.left_mm, 7775.4 / 2.0 - 500.9), "{hole:?}");
    let drawn = picture(&file.0, &PictureRequest { walls: Some(request()), ..PictureRequest::default() }).unwrap();
    assert_eq!(drawn.walls, 1);
}
