//! Readings of the sample drawings against their hand-derived truth files.

use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicUsize, Ordering};

use archi_core::model::{LayerRole, OpeningUse, Side, TOLERANCE_MM, Wall, WallLine};
use archi_drawings::{Extents, HatchKind, Reading, Request, Scope, Shape, find, objects, overview, read_walls};
use serde_json::{Value, json};

fn path(name: &str) -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../testbed/drawings").join(name)
}

fn request() -> Request {
    Request { wall_layers: vec!["walls".into()], ..Request::default() }
}

fn with_openings(layers: &[&str]) -> Request {
    Request { opening_layers: layers.iter().map(|&l| l.to_owned()).collect(), ..request() }
}

fn close(a: f64, b: f64) -> bool {
    (a - b).abs() <= TOLERANCE_MM
}

fn point(value: &Value) -> [f64; 2] {
    [value[0].as_f64().unwrap(), value[1].as_f64().unwrap()]
}

fn check(name: &str, request: &Request) -> Reading {
    let reading = read_walls(path(&format!("{name}.dxf")), request).unwrap_or_else(|e| panic!("{name}: {e}"));
    let truth: Value = serde_json::from_str(&std::fs::read_to_string(path(&format!("{name}.truth.json"))).unwrap()).unwrap();
    let model = &reading.model;
    assert!(model.problems().is_empty(), "{name}: {:?}", model.problems());

    let walls = truth["walls"].as_array().unwrap();
    assert_eq!(model.walls.len(), walls.len(), "{name}: {:#?}\n{:#?}", model.walls, reading.unclear);
    let mut openings = 0;
    for (i, (got, want)) in model.walls.iter().zip(walls).enumerate() {
        let what = format!("{name}, wall {i}: {got:?}");
        assert_eq!((got.id.clone(), got.line), (format!("W{}", i + 1), WallLine::CoreCenter), "{what}");
        for (p, q) in [(got.start_mm, point(&want["start"])), (got.end_mm, point(&want["end"]))] {
            assert!(close(p[0], q[0]) && close(p[1], q[1]), "{what}: expected {q:?}");
        }
        assert_eq!(got.layers.len(), 1, "{what}");
        assert_eq!((got.layers[0].role, got.layers[0].material.as_deref()), (LayerRole::Bearing, None), "{what}");
        assert!([got.layers[0].thickness_mm, got.drawn_mm].iter().all(|v| close(v.unwrap(), want["thickness"].as_f64().unwrap())), "{what}");
        let stands = match want["stands"].as_str() {
            Some("left") => (Some(true), Some(Side::Left)),
            Some("right") => (Some(true), Some(Side::Right)),
            Some("inner") => (Some(false), None),
            _ => (None, None),
        };
        assert_eq!((got.external, got.outside), stands, "{what}");
        for (field, _) in [("external", got.external.is_some()), ("outside", got.outside.is_some())].iter().filter(|f| f.1) {
            assert!(model.source_of(&got.from, field).unwrap().is_assumption(), "{what}: the drawing does not say it itself");
        }
        assert_eq!((got.height_mm, got.bottom_mm), (None, None), "{what}");

        let expected = want["openings"].as_array().unwrap();
        assert_eq!(got.openings.len(), expected.len(), "{what}\n{:#?}", reading.unclear);
        for (o, e) in got.openings.iter().zip(expected) {
            openings += 1;
            assert_eq!(o.id, format!("O{openings}"), "{what}");
            assert!(close(o.left_mm, e["left"].as_f64().unwrap()) && close(o.width_mm, e["width"].as_f64().unwrap()), "{what}: {e}");
            let usage = match e["use"].as_str() {
                Some("window") => Some(OpeningUse::Window),
                Some("door") => Some(OpeningUse::Door),
                _ => None,
            };
            assert_eq!(o.usage, usage, "{what}");
            assert_eq!((o.bottom_mm, o.height_mm), (None, None), "{what}");
        }
    }

    let places: Vec<usize> = reading.unclear.iter().map(|u| u.at_mm.len()).filter(|&n| n > 0).collect();
    assert!(places.is_sorted_by(|a, b| a >= b), "{name}: those with more places come first: {:#?}", reading.unclear);
    let unclear = truth["unclear"].as_array().unwrap();
    assert_eq!(reading.unclear.iter().map(|u| u.at_mm.len()).sum::<usize>(), unclear.len(), "{name}: {:#?}", reading.unclear);
    for want in unclear {
        let (at, words) = (point(&want["at"]), want["contains"].as_str().unwrap());
        let found = reading.unclear.iter().any(|u| u.at_mm.iter().any(|p| close(p[0], at[0]) && close(p[1], at[1])) && u.what.contains(words));
        assert!(found, "{name}: no '{words}' at {at:?} in {:#?}", reading.unclear);
    }
    reading
}

#[test]
fn the_example_wall() {
    let reading = check("wall", &with_openings(&["Windows"]));
    let source = &reading.model.sources["plan"];
    assert_eq!(source.reference, "wall.dxf");
    assert!(source.note.as_deref().unwrap().contains("walls") && source.note.as_deref().unwrap().contains("Windows"));
    assert_eq!(reading.texts.len(), 1);
}

#[test]
fn the_mark_alone_names_the_window() {
    check("wall", &request());
}

#[test]
fn turned_and_far_from_the_origin() {
    check("wall_turned", &with_openings(&["Windows"]));
}

#[test]
fn drawn_in_metres() {
    check("wall_metres", &with_openings(&["Windows"]));
}

#[test]
fn without_units_the_caller_must_give_them() {
    let error = read_walls(path("wall_no_units.dxf"), &request()).unwrap_err();
    assert!(error.message.contains("does not name the drawing units"), "{error}");
    let seen = overview(path("wall_no_units.dxf"), &Scope::default()).unwrap();
    assert!(!seen.units.declared);
    let reading = check("wall_no_units", &Request { mm_per_unit: Some(1.0), ..with_openings(&["Windows"]) });
    assert!(reading.model.sources["plan"].note.as_deref().unwrap().contains("given for the reading"));
}

#[test]
fn two_rooms_with_doors_windows_blocks_and_clutter() {
    let request = with_openings(&["Windows", "Doors", "Openings"]);
    let first = check("plan", &request);
    assert_eq!(first, read_walls(path("plan.dxf"), &request).unwrap(), "the same file gives the same reading");
}

#[test]
fn the_outline_tells_outer_walls_and_the_side_of_the_street() {
    let house = check("house", &request());
    let of = |r: &Reading| r.model.sources.keys().cloned().collect::<Vec<_>>();
    assert_eq!(of(&house), ["inner", "level", "outer", "plan"]);
    // With the upper part cut off, the fence and the short part of the house are left.
    let part = Request { area_mm: Some(Extents { min_mm: [500.0, -500.0], max_mm: [12500.0, 3000.0] }), ..request() };
    let read = read_walls(path("house.dxf"), &part).unwrap();
    assert!(read.model.walls.iter().all(|w| w.external.is_none()), "the walls do not close: {:#?}", read.model.walls);
    assert_eq!(of(&read), ["level", "plan"]);
}

#[test]
fn overview_counts_and_extents() {
    let seen = overview(path("plan.dxf"), &Scope::default()).unwrap();
    assert_eq!((seen.units.name.as_str(), seen.units.mm_per_unit, seen.units.declared), ("millimetres", 1.0, true));
    let layer = |name: &str| seen.layers.iter().find(|l| l.name == name).unwrap_or_else(|| panic!("no layer {name}"));
    // 6 + 5 + 4 + 6 polyline sides and 6 lines of the partition blocks.
    assert_eq!((layer("Walls").lines, layer("Walls").blocks), (27, 2));
    assert_eq!(layer("Door marks").texts, 1);
    assert_eq!(layer("Furniture").blocks, 1);
    let extents = seen.extents.unwrap();
    assert_eq!((extents.min_mm, extents.max_mm), ([0.0, -300.0], [8000.0, 5500.0]));
    assert!(seen.texts.iter().any(|t| t.text == "D-2" && t.at_mm == [5300.0, 1450.0]));
}

#[test]
fn a_single_line_is_not_a_wall() {
    check("single_line", &request());
}

#[test]
fn a_break_without_jambs_is_not_an_opening() {
    check("no_jambs", &request());
}

#[test]
fn an_arc_wall_is_reported() {
    check("arc_wall", &request());
}

#[test]
fn three_equally_spaced_lines_are_ambiguous() {
    check("three_lines", &request());
}

#[test]
fn unsupported_objects_are_reported() {
    check("unsupported", &with_openings(&["Windows"]));
}

#[test]
fn a_pier_shorter_than_the_wall_is_thick() {
    check("piers", &request());
}

#[test]
fn corners_that_are_not_square() {
    check("triangle", &request());
}

#[test]
fn a_courtyard_is_not_an_opening() {
    check("wings", &request());
}

#[test]
fn wide_windows_and_windows_drawn_over_a_wall() {
    check("breaks", &with_openings(&["Windows"]));
}

#[test]
fn only_what_touches_the_area_is_read() {
    let near = |y: f64| Some(Extents { min_mm: [-500.0, y - 500.0], max_mm: [9000.0, y + 500.0] });
    let of = |y: f64| read_walls(path("breaks.dxf"), &Request { area_mm: near(y), ..with_openings(&["Windows"]) }).unwrap();
    let walls = |r: &Reading| r.model.walls.iter().map(|w| (w.start_mm, w.end_mm, w.openings.len())).collect::<Vec<_>>();
    assert_eq!(walls(&of(0.0)), [([0.0, -100.0], [8000.0, -100.0], 1)]);
    assert_eq!(walls(&of(3000.0)), [([0.0, 2900.0], [2000.0, 2900.0], 0), ([6000.0, 2900.0], [8000.0, 2900.0], 0)]);
    let seen = overview(path("breaks.dxf"), &Scope { area_mm: near(3000.0), ..Scope::default() }).unwrap();
    assert_eq!(seen.layers.iter().map(|l| (l.name.as_str(), l.lines)).collect::<Vec<_>>(), [("Walls", 8), ("Windows", 0)]);
}

#[test]
fn hatches_tell_the_layers_of_a_wall_from_frames_stairs_and_slabs() {
    let reading = read_walls(path("hatched.dxf"), &Request { wall_layers: vec!["Walls".into(), "Insulation".into()], ..with_openings(&["Windows", "Doors"]) }).unwrap();
    let said: Vec<&str> = reading.unclear.iter().map(|u| u.what.as_str()).collect();
    let [porch, outer, inner] = reading.model.walls.as_slice() else { panic!("{:#?}\n{said:#?}", reading.model.walls) };
    assert_eq!((outer.start_mm, outer.end_mm, outer.line, outer.outside), ([0.0, -150.0], [6000.0, -150.0], WallLine::Center, Some(Side::Right)));
    assert_eq!(layers(outer), [(LayerRole::Insulation, Some(100.0)), (LayerRole::Bearing, Some(200.0))], "from the street");
    let openings: Vec<_> = outer.openings.iter().map(|o| (o.left_mm, o.width_mm, o.usage)).collect();
    assert_eq!(openings, [(2000.0, 1500.0, None)], "nothing says what the opening is for");
    assert_eq!((inner.start_mm, inner.end_mm, layers(inner)), ([4060.0, -150.0], [4060.0, 3000.0], vec![(LayerRole::Bearing, Some(120.0))]));
    assert_eq!((porch.start_mm, porch.end_mm), ([0.0, -1600.0], [1500.0, -1600.0]));
    let expected = [
        "layered walls W2: 100 mm (hatch 'ANSI37', layer 'Insulation') + 200 mm (hatch 'ANSI33', layer 'Walls')",
        "other walls of the drawing are hatched and W1 are not",
        "parallel lines every 300 mm, 6 of them",
        "frames, sills or reveals of windows and doors are drawn on the wall layer: 2",
        // Once for the windows and once for the doors.
        "a window or a door is marked here, but no opening was found in the wall",
        "a window or a door is marked here, but no opening was found in the wall",
    ];
    told(&said, &expected);
}

fn layers(wall: &Wall) -> Vec<(LayerRole, Option<f64>)> {
    wall.layers.iter().map(|l| (l.role, l.thickness_mm)).collect()
}

/// These remarks and no others.
fn told(said: &[&str], expected: &[&str]) {
    assert_eq!(said.len(), expected.len(), "{said:#?}");
    for words in expected {
        assert!(said.iter().any(|s| s.contains(words)), "no '{words}' in {said:#?}");
    }
}

#[test]
fn joints_of_hatched_bodies_are_not_walls() {
    use LayerRole::{Bearing, Insulation};
    let reading = read_walls(path("joints.dxf"), &Request { wall_layers: vec!["Walls".into(), "Insulation".into()], ..request() }).unwrap();
    let walls = &reading.model.walls;
    let lines: Vec<_> = walls.iter().map(|w| (w.start_mm, w.end_mm, w.outside)).collect();
    let expected = [
        ([50.0, 50.0], [50.0, 5000.0], Some(Side::Left)),
        ([50.0, 50.0], [6000.0, 50.0], Some(Side::Right)),
        ([10000.0, -150.0], [15000.0, -150.0], None),
        ([12500.0, -3000.0], [12500.0, -150.0], None),
        ([20200.0, 0.0], [20200.0, 6000.0], None),
        ([20200.0, 4650.0], [20900.0, 4650.0], None),
        ([30000.0, 200.0], [33000.0, 200.0], Some(Side::Left)),
    ];
    assert_eq!(lines, expected, "{:#?}", reading.unclear);
    let two = vec![(Insulation, Some(100.0)), (Bearing, Some(200.0))];
    let one = |mm: f64| vec![(Bearing, Some(mm))];
    assert_eq!(walls.iter().map(layers).collect::<Vec<_>>(), [two.clone(), two, one(300.0), one(200.0), one(400.0), one(300.0), vec![(Bearing, Some(100.0)); 4]]);
    let openings: Vec<Vec<_>> = walls.iter().map(|w| w.openings.iter().map(|o| (o.left_mm, o.width_mm)).collect()).collect();
    assert_eq!(openings, [vec![], vec![], vec![(1000.0, 1000.0), (2600.0, 1000.0)], vec![], vec![(1000.0, 900.0)], vec![], vec![]]);
    let said: Vec<&str> = reading.unclear.iter().map(|u| u.what.as_str()).collect();
    let pilaster = "hatched like a wall, but read neither as a wall nor as a column";
    told(&said, &["layered walls W1, W2", "layered walls W7", "for the layered walls W7 it is not visible on which side the outside is", pilaster]);
}

/// The ends of a wall, its thickness and its openings: where they begin, how wide they are and what they are for.
type Line = (Vec<f64>, f64, Vec<(f64, f64, Option<OpeningUse>)>);

fn lines(reading: &Reading) -> Vec<Line> {
    let openings = |w: &Wall| w.openings.iter().map(|o| (o.left_mm, o.width_mm, o.usage)).collect();
    reading.model.walls.iter().map(|w| ([w.start_mm, w.end_mm].concat(), w.drawn_mm.unwrap(), openings(w))).collect()
}

#[test]
fn walls_run_through_columns_and_samples_of_a_legend_are_no_walls() {
    let reading = read_walls(path("frame.dxf"), &with_openings(&["Windows"])).unwrap();
    let window = Some(OpeningUse::Window);
    let expected = [
        (vec![-50.0, -50.0, -50.0, 6050.0], 300.0, vec![]),
        (vec![-50.0, -50.0, 12050.0, -50.0], 300.0, vec![(2050.0, 1500.0, window)]),
        (vec![-50.0, 6050.0, 12050.0, 6050.0], 300.0, vec![(8050.0, 1500.0, window)]),
        (vec![6000.0, -50.0, 6000.0, 6050.0], 120.0, vec![(2550.0, 900.0, None)]),
        (vec![12050.0, -50.0, 12050.0, 6050.0], 300.0, vec![]),
    ];
    assert_eq!(lines(&reading), expected, "{:#?}", reading.unclear);
    assert!(reading.model.problems().is_empty(), "{:?}", reading.model.problems());

    let columns = serde_json::to_value(&reading.columns).unwrap();
    let square = |id: &str, x: f64, y: f64| json!({ "id": id, "at_mm": [x, y], "size_mm": [400.0, 400.0], "layer": "Walls" });
    let expected = json!([
        square("C1", 0.0, 0.0),
        square("C2", 0.0, 6000.0),
        { "id": "C3", "at_mm": [3000.0, 3000.0], "size_mm": [500.0, 500.0], "turned_deg": 45.0, "layer": "Columns" },
        square("C4", 6000.0, 0.0),
        square("C5", 6000.0, 6000.0),
        { "id": "C6", "at_mm": [9000.0, 3000.0], "size_mm": [400.0, 400.0], "round": true, "layer": "Columns" },
        square("C7", 12000.0, 0.0),
        square("C8", 12000.0, 6000.0),
    ]);
    assert_eq!(columns, expected);

    // The columns take their part of the rooms: a square of 0,25 and a circle of 0,126 besides the corners.
    let areas: Vec<_> = reading.rooms.iter().map(|r| (r.id.as_str(), r.area_m2.unwrap())).collect();
    assert_eq!(areas, [("R1", 33.57), ("R2", 33.7)]);

    // What the samples say comes to the walls that are hatched like them.
    let model = &reading.model;
    let said: Vec<_> = model.walls.iter().map(|w| model.source_of(&w.layers[0].from, "material").unwrap().note.unwrap()).collect();
    let (block, brick) = ("legend: the sample 'Aerated block wall, δ=300' is drawn the same way", "legend: the sample 'Brick partition 120 mm' is drawn the same way");
    assert_eq!(said, [block, block, block, brick, block]);
    assert!(model.walls.iter().all(|w| w.layers[0].material.is_none()), "the words are no card of the base");
    let doubts: Vec<&str> = reading.unclear.iter().map(|u| u.what.as_str()).collect();
    told(&doubts, &["the pieces of the walls W2 are drawn up to 10 mm out of line", "wall samples in the legend: 3"]);
}

#[test]
fn edges_railings_and_shafts_beside_walls_are_no_walls() {
    let window = Some(OpeningUse::Window);
    let part = |a: [f64; 2], b: [f64; 2], layers: &[&str]| {
        let wall_layers = layers.iter().map(|&l| l.to_owned()).collect();
        read_walls(path("edges.dxf"), &Request { wall_layers, area_mm: Some(Extents { min_mm: a, max_mm: b }), ..with_openings(&["Windows"]) }).unwrap()
    };
    let glazed = vec![(500.0, 4000.0, window), (5000.0, 4500.0, window)];
    // Of three lines the two with the windows between them are the wall.
    let first = part([-1000.0, -3500.0], [11000.0, 1000.0], &["Walls"]);
    assert_eq!(lines(&first), [(vec![0.0, 100.0, 10000.0, 100.0], 200.0, glazed.clone())], "{:#?}", first.unclear);
    told(&first.unclear.iter().map(|u| u.what.as_str()).collect::<Vec<_>>(), &["a line on the wall layer has no pair, from 300 to 10000 mm long", "wall samples in the legend: 2"]);
    // Bare samples are about walls of the same thickness only.
    let said: Vec<_> = first.model.sources.iter().filter(|(key, _)| key.starts_with("legend")).map(|(_, s)| s.note.as_deref().unwrap()).collect();
    assert_eq!(said, ["legend: the sample 'Wall with a ribbon window' is drawn the same way"]);

    // Without its inner face the edge of the slab is taken for a wall, and the windows beside it say so.
    let (low, high) = ([-1000.0, 9000.0], [11000.0, 11000.0]);
    let alone = part(low, high, &["Walls"]);
    assert_eq!(lines(&alone), [(vec![0.0, 9850.0, 10000.0, 9850.0], 300.0, vec![])]);
    let hint = |r: &Reading| r.unclear.iter().any(|u| u.what.starts_with("windows are drawn along W1"));
    assert!(hint(&alone), "{:#?}", alone.unclear);
    let both = part(low, high, &["Walls", "Inner walls"]);
    assert_eq!(lines(&both), [(vec![0.0, 10100.0, 10000.0, 10100.0], 200.0, glazed)]);
    assert!(!hint(&both), "{:#?}", both.unclear);

    let aside = part([14000.0, -1000.0], [19000.0, 5000.0], &["Walls"]);
    assert_eq!((aside.model.walls.len(), aside.columns.len()), (0, 0), "{:#?}", aside.model.walls);
    let doubts: Vec<&str> = aside.unclear.iter().map(|u| u.what.as_str()).collect();
    told(&doubts, &["railings of two lines with posts are drawn on the wall layer: 1;", "the piece is not longer than its thickness", "a line on the wall layer has no pair, from 566 to 3000 mm long"]);
}

#[test]
fn a_lining_is_a_wall_and_a_window_box_is_not() {
    let window = Some(OpeningUse::Window);
    let reading = read_walls(path("lining.dxf"), &with_openings(&["Windows"])).unwrap();
    let expected = [
        (vec![0.0, 150.0, 10000.0, 150.0], 300.0, vec![(4000.0, 1500.0, window)]),
        (vec![0.0, 10150.0, 7000.0, 10150.0], 300.0, vec![(3000.0, 1000.0, window)]),
        (vec![3050.0, 150.0, 3050.0, 4300.0], 100.0, vec![]),
        (vec![5500.0, -75.0, 9000.0, -75.0], 150.0, vec![]),
    ];
    assert_eq!(lines(&reading), expected, "{:#?}", reading.unclear);
    let doubts: Vec<&str> = reading.unclear.iter().map(|u| u.what.as_str()).collect();
    let expected = ["the pieces of the walls W1 are drawn up to 10 mm out of line", "frames, sills or reveals of windows and doors are drawn on the wall layer: 1", "short pieces of wall in one line with nothing drawn between them", "hatched like a wall, but read neither as a wall nor as a column"];
    told(&doubts, &expected);
    assert_eq!(reading.unclear[0].at_mm, [[12075.0, 100.0], [12075.0, 2700.0], [12075.0, 5300.0]], "those with more places come first");
}

#[test]
fn openings_filled_up_by_other_walls_are_told() {
    let reading = read_walls(path("filled.dxf"), &with_openings(&["Doors"])).unwrap();
    let walls: Vec<_> = reading.model.walls.iter().map(|w| (w.start_mm, w.end_mm, w.drawn_mm.unwrap(), w.openings.iter().map(|o| (o.left_mm, o.width_mm, o.usage)).collect::<Vec<_>>())).collect();
    let expected = [
        ([0.0, 200.0], [10000.0, 200.0], 400.0, vec![(2000.0, 1000.0, None), (4000.0, 1000.0, None), (6000.0, 2300.0, None)]),
        // The bricks are walls of their own, the concrete between them is no part of them. The door hangs in them.
        ([2000.0, 100.0], [3000.0, 100.0], 200.0, vec![]),
        ([4000.0, 100.0], [5000.0, 100.0], 200.0, vec![]),
        ([6000.0, 100.0], [8300.0, 100.0], 200.0, vec![(0.0, 900.0, Some(OpeningUse::Door))]),
        // It comes up to the bricks and does not part the opening of the concrete.
        ([7050.0, 100.0], [7050.0, 3000.0], 100.0, vec![]),
        // The wall is thinner at the niche.
        ([10000.0, 125.0], [11500.0, 125.0], 250.0, vec![]),
        ([11500.0, 200.0], [12000.0, 200.0], 400.0, vec![]),
    ];
    assert_eq!(walls, expected, "{:#?}", reading.unclear);
    let said: Vec<_> = reading.unclear.iter().map(|u| u.what.as_str()).collect();
    told(&said, &["filled openings with no way through: O1, O2; W2, W3 stand in them", "the opening O3 is 2300 mm wide and partly filled, W4 stands in it: the way through is O4"]);
}

#[test]
fn axes_do_not_part_what_is_hatched_and_short_piers_hold_a_door() {
    let (window, door) = (Some(OpeningUse::Window), Some(OpeningUse::Door));
    let reading = read_walls(path("parted.dxf"), &with_openings(&["Windows", "Doors"])).unwrap();
    let expected = [
        (vec![200.0, 200.0, 200.0, 6800.0], 400.0, vec![]),
        // Both come to the thicker corner and meet in it.
        (vec![200.0, 200.0, 8800.0, 200.0], 400.0, vec![(6300.0, 1500.0, window)]),
        (vec![200.0, 6800.0, 8800.0, 6800.0], 400.0, vec![]),
        // Neither the stub nor the pier is as long as the wall is thick.
        (vec![4150.0, 200.0, 4150.0, 1650.0], 300.0, vec![(400.0, 800.0, door)]),
        (vec![4250.0, 2950.0, 4250.0, 6800.0], 100.0, vec![]),
        (vec![4300.0, 1650.0, 4300.0, 2950.0], 800.0, vec![]),
        // The face askew is taken by its middle.
        (vec![8800.0, 200.0, 8800.0, 6800.0], 400.0, vec![]),
    ];
    assert_eq!(lines(&reading), expected, "{:#?}", reading.unclear);
    // 3600 × 1250, 3500 × 1300 and 3800 × 3650; 4300 × 1250 less the corner 300 × 400, 3900 × 1300 and 4300 × 3650.
    let rooms: Vec<_> = reading.rooms.iter().map(|r| (r.area_m2.unwrap(), r.openings.join(" "))).collect();
    assert_eq!(rooms, [(22.92, "O2".to_owned()), (26.02, "O1 O2".to_owned())]);
    told(&reading.unclear.iter().map(|u| u.what.as_str()).collect::<Vec<_>>(), &["hatched like a wall, but read neither as a wall nor as a column"]);
}

#[test]
fn bodies_of_any_form_make_walls_and_close_rooms() {
    let (window, door) = (Some(OpeningUse::Window), Some(OpeningUse::Door));
    let reading = read_walls(path("bodies.dxf"), &with_openings(&["Windows", "Doors"])).unwrap();
    let expected = [
        (vec![200.0, 200.0, 200.0, 6800.0], 400.0, vec![]),
        // The niche filled up is a part of the wall, and the pilaster is another one beside it.
        (vec![200.0, 200.0, 9800.0, 200.0], 400.0, vec![]),
        // As thick as the piers on both sides of the window, not as the window itself.
        (vec![200.0, 6800.0, 3800.0, 6800.0], 400.0, vec![(400.0, 2800.0, window)]),
        (vec![3800.0, 200.0, 3800.0, 6800.0], 200.0, vec![(800.0, 900.0, door)]),
        (vec![3800.0, 3050.0, 7050.0, 3050.0], 100.0, vec![]),
        (vec![3800.0, 5800.0, 9800.0, 5800.0], 400.0, vec![]),
        (vec![6000.0, 525.0, 7000.0, 525.0], 250.0, vec![]),
        (vec![7000.0, 2050.0, 9800.0, 2050.0], 100.0, vec![]),
        // The door beyond the corner.
        (vec![7050.0, 2050.0, 7050.0, 5800.0], 100.0, vec![(50.0, 900.0, door)]),
        (vec![9800.0, 200.0, 9800.0, 5800.0], 400.0, vec![]),
    ];
    assert_eq!(lines(&reading), expected, "{:#?}", reading.unclear);
    // 3300 × 6200; 5700 × 1600 less 1000 × 250 and 3100 × 1000; 3100 × 2500; 2500 × 3500 less what the slanted body takes, 600 × 1200.
    let rooms: Vec<_> = reading.rooms.iter().map(|r| (r.id.as_str(), r.area_m2.unwrap(), r.openings.join(" "))).collect();
    let two = |a: &str, b: &str| format!("{a} {b}");
    assert_eq!(rooms, [("R1", 20.46, two("O1", "O2")), ("R2", 11.97, two("O2", "O3")), ("R3", 7.75, String::new()), ("R4", 8.03, "O3".to_owned())]);
    let doubts: Vec<&str> = reading.unclear.iter().map(|u| u.what.as_str()).collect();
    let body = "hatched like a wall, but read neither as a wall nor as a column: the body has a complex shape or is shorter than its thickness";
    told(&doubts, &[body, "frames, sills or reveals of windows and doors are drawn on the wall layer: 1"]);
    let place = &reading.unclear.iter().find(|u| u.what == body).unwrap().at_mm;
    assert!(place.len() == 1 && place[0][0] > 8000.0 && place[0][0] < 9600.0 && place[0][1] > 5000.0 && place[0][1] < 5600.0, "{place:?}");
}

#[test]
fn a_hatch_tells_walls_on_a_common_layer() {
    let seen = overview(path("edges.dxf"), &Scope::default()).unwrap();
    let common = seen.layers.iter().find(|l| l.name == "0").unwrap();
    assert_eq!(serde_json::to_value(&common.patterns).unwrap(), json!({ "ANSI31": 1, "ANSI34": 3 }));
    let kinds = vec![HatchKind { layer: "0".into(), pattern: "ANSI34".into() }];
    let reading = read_walls(path("edges.dxf"), &Request { wall_layers: Vec::new(), wall_hatches: kinds, ..request() }).unwrap();
    let expected = [(vec![20000.0, 50.0, 24000.0, 50.0], 100.0, vec![]), (vec![22050.0, 50.0, 22050.0, 4000.0], 100.0, vec![(1450.0, 900.0, None)])];
    assert_eq!(lines(&reading), expected, "{:#?}", reading.unclear);
    assert!(reading.unclear.is_empty(), "{:#?}", reading.unclear);
    assert_eq!(reading.model.sources["plan"].note.as_deref(), Some("the walls were recognised by their hatch: 'ANSI34' on the layer '0'"));
    let error = read_walls(path("edges.dxf"), &Request { wall_layers: Vec::new(), ..request() }).unwrap_err();
    assert_eq!(error.message, "The wall layers are not named.");
}

#[test]
fn parts_of_the_model_and_sheets_are_listed() {
    let seen = overview(path("sheets.dxf"), &Scope::default()).unwrap();
    let area = |a: [f64; 2], b: [f64; 2]| Extents { min_mm: a, max_mm: b };
    let parts: Vec<_> = seen.parts.iter().map(|p| (p.titles.clone(), p.area_mm.min_mm[0], p.lines)).collect();
    assert_eq!(parts, [(vec!["Level 1 plan".to_owned()], 0.0, 21), (vec!["Elevation 1-2".to_owned()], 50000.0, 13)]);
    let [first, second] = seen.sheets.as_slice() else { panic!("{:?}", seen.sheets) };
    assert_eq!((first.name.as_str(), first.paper_mm), ("A-1", Some(area([-5.0, -5.0], [415.0, 292.0]))));
    let windows: Vec<_> = first.windows.iter().map(|w| (w.scale, w.area_mm)).collect();
    assert_eq!(windows, [(50.0, area([-1000.0, -1000.0], [7000.0, 4000.0])), (100.0, area([49000.0, -3500.0], [57000.0, 6500.0]))]);
    assert_eq!((second.name.as_str(), second.paper_mm, second.windows.len()), ("A-2", None, 0));

    let on = |sheet: &str| overview(path("sheets.dxf"), &Scope { sheet: Some(sheet.into()), ..Scope::default() });
    let sheet = on("a-1").unwrap();
    let mut texts: Vec<_> = sheet.texts.iter().map(|t| (t.text.as_str(), t.at_mm.map(f64::round))).collect();
    texts.sort_by_key(|t| t.0);
    assert_eq!(texts, [("Elevation 1-2", [280.0, 140.0]), ("Level 1 plan", [90.0, 190.0]), ("Sheet 1", [300.0, 20.0])]);
    let lines = |name: &str| sheet.layers.iter().find(|l| l.name == name).unwrap().lines;
    assert_eq!((lines("Walls"), lines("Facade"), lines("Furniture")), (8, 4, 9), "the furniture is frozen only in the window of the plan");
    let error = on("A-3").unwrap_err().message;
    assert!(error.contains("'A-1', 'A-2'"), "{error}");
}

/// The drawing with something in it replaced.
fn changed<T>(name: &str, from: &str, to: &str, read: impl Fn(&Path) -> T) -> T {
    let text = std::fs::read_to_string(path(name)).unwrap().replace("\r\n", "\n");
    assert!(text.contains(from));
    static COUNT: AtomicUsize = AtomicUsize::new(0);
    let file = std::env::temp_dir().join(format!("archi_changed_{}_{}.dxf", std::process::id(), COUNT.fetch_add(1, Ordering::Relaxed)));
    std::fs::write(&file, text.replacen(from, to, 1)).unwrap();
    let out = read(&file);
    std::fs::remove_file(&file).unwrap();
    out
}

#[test]
fn wrong_units_of_the_file_are_noticed() {
    let words: String = (0..5).map(|i| format!("0\nTEXT\n8\nLabels\n10\n{}\n20\n900\n40\n250\n1\nRoom {i}\n", i * 1000)).collect();
    let notes = |unit: i64, scope: Scope| {
        let (from, to) = ("$INSUNITS\n70\n4\n0\nENDSEC\n0\nSECTION\n2\nENTITIES\n", format!("$INSUNITS\n70\n{unit}\n0\nENDSEC\n0\nSECTION\n2\nENTITIES\n{words}"));
        changed("wall.dxf", from, &to, |file| overview(file, &scope).unwrap().notes)
    };
    let [metres] = notes(6, Scope::default()).try_into().unwrap();
    assert!(metres.contains("text comes out 250 m high") && metres.contains("mm_per_unit = 1"), "{metres}");
    assert!(notes(6, Scope { mm_per_unit: Some(1.0), ..Scope::default() }).is_empty());
    assert!(notes(4, Scope::default()).is_empty());
}

#[test]
fn a_spoilt_object_does_not_spoil_the_drawing() {
    let spoilt = "0\nSECTION\n2\nENTITIES\n0\nLINE\n8\nWalls\n10\n0\n20\n1e300\n11\n5\n21\n5\n";
    let (seen, read) = changed("wall.dxf", "0\nSECTION\n2\nENTITIES\n", spoilt, |file| (overview(file, &Scope::default()).unwrap(), read_walls(file, &request()).unwrap()));
    assert!(seen.notes.iter().any(|n| n.contains("impossible numbers were left out: 1") && n.contains("'Walls'")), "{:?}", seen.notes);
    assert_eq!(read.model.walls.len(), 1);
    assert!(read.unclear.iter().any(|u| u.what.contains("impossible numbers")), "{:?}", read.unclear);
}

#[test]
fn window_signs_without_an_opening_are_reported() {
    // The mark W-1 is moved away from the opening.
    let reading = changed("wall.dxf", "10\n2500\n20\n250\n", "10\n5000\n20\n250\n", |file| read_walls(file, &request()).unwrap());
    assert_eq!(reading.model.walls[0].openings[0].usage, None);
    assert!(reading.unclear.iter().any(|u| u.what.contains("no opening was found in the wall")), "{:?}", reading.unclear);
}

#[test]
fn damaged_files_are_errors() {
    let good = std::fs::read(path("wall.dxf")).unwrap();
    let text = String::from_utf8(good.clone()).unwrap();
    let cases: [(&str, Vec<u8>); 6] = [
        ("cut", good[..good.len() / 2].to_vec()),
        ("number", text.replacen("3500", "35x0", 1).into_bytes()),
        ("junk", b"hello\nworld\n".to_vec()),
        ("empty", Vec::new()),
        ("dwg", b"AC1027\0\0\0".to_vec()),
        ("no_point", b"0\nSECTION\n2\nENTITIES\n0\nLINE\n8\nx\n0\nENDSEC\n0\nEOF\n".to_vec()),
    ];
    for (name, bytes) in cases {
        let file = std::env::temp_dir().join(format!("archi_{name}_{}.dxf", std::process::id()));
        std::fs::write(&file, bytes).unwrap();
        let result = overview(&file, &Scope::default());
        std::fs::remove_file(&file).unwrap();
        let error = result.expect_err(name);
        assert!(error.message.split_whitespace().count() > 3, "{name}: {error}");
    }
    assert!(overview(path("no_such.dxf"), &Scope::default()).is_err());
    let missing = Request { wall_layers: vec!["No such".into()], ..Request::default() };
    assert!(read_walls(path("wall.dxf"), &missing).unwrap_err().message.contains("no layer"));
    assert!(read_walls(path("wall.dxf"), &Request::default()).is_err());
}

fn exactly(layers: &[&str], opened: &[&str], scope: &Scope) -> Vec<Value> {
    let list = |names: &[&str]| names.iter().map(|&n| n.to_owned()).collect::<Vec<_>>();
    let told = objects(path("objects.dxf"), &list(layers), &list(opened), scope).unwrap();
    assert!(told.notes.is_empty(), "{:?}", told.notes);
    told.objects.iter().map(|o| serde_json::to_value(o).unwrap()).collect()
}

#[test]
fn everything_on_the_chosen_layers_is_told_exactly() {
    let whole = Scope::default();
    let square = json!({ "layer": "Columns", "kind": "polyline", "points_mm": [[-200.0, -200.0], [200.0, -200.0], [200.0, 200.0], [-200.0, 200.0]], "closed": true, "area_m2": 0.16 });
    let round = json!({ "layer": "Columns", "kind": "circle", "centre_mm": [6000.0, 0.0], "radius_mm": 250.0 });
    // 0.4 × 0.4 and half of a circle of 0.2.
    let half_round = json!({ "layer": "Columns", "kind": "polyline", "points_mm": [[3000.0, -200.0], [3400.0, -200.0], [3400.0, 200.0], [3000.0, 200.0]], "closed": true,
        "arcs": [{ "side": 1, "through_mm": [3600.0, 0.0] }], "area_m2": 0.223 });
    let foot = json!({ "layer": "Columns", "kind": "polyline", "points_mm": [[2050.0, 3000.0], [2050.0, 2950.0], [1950.0, 2950.0], [1950.0, 3000.0]], "closed": true, "area_m2": 0.005, "in_block": "Pump" });
    assert_eq!(exactly(&["columns"], &[], &whole), [square.clone(), round, half_round, foot.clone()]);
    let near = Scope { area_mm: Some(Extents { min_mm: [150.0, -50.0], max_mm: [2500.0, 50.0] }), ..Scope::default() };
    assert_eq!(exactly(&["Columns"], &[], &near), [square]);

    // The block is told as one; what is in it is only counted until it is opened.
    let pump = |inside: usize| json!({ "layer": "Equipment", "kind": "block", "name": "Pump", "at_mm": [2000.0, 3000.0], "turn_deg": 270.0, "scale": [1.0, -1.0],
        "box_mm": { "min_mm": [1900.0, 2600.0], "max_mm": [2100.0, 3000.0] }, "values": { "MARK": "P-1", "POWER": "5.5 kW", "CODE": "77" }, "inside": inside });
    assert_eq!(exactly(&["Equipment"], &[], &whole), [pump(2)]);
    assert_eq!(exactly(&["Equipment", "Columns"], &[], &whole).last(), Some(&pump(3)));
    let opened = exactly(&["Equipment"], &["pump"], &whole);
    let kinds: Vec<_> = opened.iter().map(|o| (o["kind"].as_str().unwrap(), o["in_block"].as_str())).collect();
    assert_eq!(kinds, [("text", None), ("text", None), ("line", Some("Pump")), ("circle", Some("Pump"))]);
    assert_eq!((&opened[2]["to_mm"], &opened[3]["centre_mm"]), (&json!([2000.0, 2600.0]), &json!([2000.0, 2800.0])));

    let doors = exactly(&["Doors"], &[], &whole);
    assert_eq!(doors[0], json!({ "layer": "Doors", "kind": "arc", "centre_mm": [20000.0, 0.0], "radius_mm": 900.0, "from_deg": 270.0, "to_deg": 0.0, "in_block": "Plan" }), "a mirror turns an arc the other way");
    let Value::Array(oval) = &doors[1]["points_mm"] else { panic!("{doors:?}") };
    assert_eq!((&doors[1]["kind"], oval.len(), &oval[0]), (&json!("curve"), 40, &json!([31000.0, 0.0])));

    // The longer one is another block without a name in the file.
    let boards: Vec<_> = exactly(&["Boards"], &[], &whole).iter().map(|b| (b["name"].clone(), b["box_mm"]["max_mm"].clone())).collect();
    assert_eq!(boards, [(json!("Board"), json!([40400.0, 200.0])), (json!("Board"), json!([42900.0, 200.0]))]);
    let sides = exactly(&["Boards"], &["Board"], &whole);
    assert!(sides.len() == 2 && sides.iter().all(|s| s["in_block"] == "Board"), "both are opened by its name: {sides:?}");

    let floor = &exactly(&["Floors"], &[], &whole)[0];
    assert_eq!((&floor["area_m2"], &floor["pattern"], floor["outlines_mm"].as_array().unwrap().len()), (&json!(11.0), &json!("ANSI31"), 2));

    let refused = |layers: &[&str], opened: &[&str]| {
        let list = |names: &[&str]| names.iter().map(|&n| n.to_owned()).collect::<Vec<_>>();
        objects(path("objects.dxf"), &list(layers), &list(opened), &whole).unwrap_err().message
    };
    assert!(refused(&["Pipes"], &[]).contains("no layer 'Pipes'"));
    assert!(refused(&["Doors"], &["Pipe"]).contains("no block 'Pipe'"));
}

#[test]
fn axes_are_lines_with_a_name_in_a_circle() {
    let axes = overview(path("objects.dxf"), &Scope::default()).unwrap().axes;
    let told: Vec<_> = axes.iter().map(|a| (a.name.as_str(), a.from_mm, a.to_mm)).collect();
    let expected = [("1", [0.0, -1600.0], [0.0, 6500.0]), ("2", [6000.0, -1600.0], [6000.0, 6500.0]), ("A", [-1600.0, 0.0], [7600.0, 0.0]), ("2", [6000.0, 9400.0], [6000.0, 16000.0])];
    assert_eq!(told, expected, "and none of the other numbers in circles");
}

#[test]
fn numbers_on_dimension_lines_are_compared_with_what_is_drawn() {
    let read = overview(path("objects.dxf"), &Scope::default()).unwrap();
    assert_eq!(serde_json::to_value(&read.dimensions).unwrap(), json!({ "total": 2, "differ": [{ "at_mm": [1500.0, 2200.0], "layer": "Dimensions", "written": "5200", "measured_mm": 5000.0 }] }));
    let all = objects(path("objects.dxf"), &["Dimensions".into()], &[], &Scope::default()).unwrap().objects;
    let told: Vec<_> = all.iter().filter_map(|o| if let Shape::Dimension(d) = &o.shape { Some((d.written.as_str(), d.measured_mm)) } else { None }).collect();
    assert_eq!(told, [("6000", 6000.0), ("5200", 5000.0), ("", 4000.0)]);
    let walls = read_walls(path("objects.dxf"), &Request { wall_layers: vec!["Columns".into()], ..Request::default() }).unwrap();
    assert!(walls.unclear.iter().any(|u| u.at_mm == [[1500.0, 2200.0]] && u.what.contains("says '5200' but 5000 mm is drawn")), "{:?}", walls.unclear);
}

#[test]
fn texts_are_found_in_the_model_and_on_the_sheets() {
    let told = |name: &str, words: &str, scope: &Scope| -> Vec<(String, Option<String>)> { find(path(name), words, scope).unwrap().into_iter().map(|f| (f.item.text, f.sheet)).collect() };
    let whole = Scope::default();
    assert_eq!(told("sheets.dxf", "plan LEVEL", &whole), [("Level 1 plan".to_owned(), None)], "once, not in every window");
    assert_eq!(told("sheets.dxf", "sheet", &whole), [("Sheet 1".to_owned(), Some("A-1".to_owned()))]);
    assert_eq!(told("sheets.dxf", "sheet", &Scope { sheet: Some("A-2".into()), ..Scope::default() }), []);
    let near = Scope { area_mm: Some(Extents { min_mm: [-500.0, -3000.0], max_mm: [500.0, 100.0] }), ..Scope::default() };
    assert_eq!(told("objects.dxf", "5200", &whole), [("5200".to_owned(), None)], "numbers of dimensions as well");
    assert_eq!(told("objects.dxf", "1", &near), [("1".to_owned(), None)]);
    assert!(find(path("sheets.dxf"), " ", &whole).unwrap_err().message.contains("nothing to look for"));
}
