//! What is written on a drawing: marks and sizes of openings, tables, stamps, dimensions and levels.

use std::path::PathBuf;

use archi_core::model::OpeningUse;
use archi_drawings::{Extents, Plan, Request, Scope, SectionPlace, TableKind, heights, overview, read_plan, read_walls, tables};
use serde_json::{Value, json};

fn path(name: &str) -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../testbed/drawings").join(name)
}

fn request() -> Request {
    Request { wall_layers: vec!["Walls".into()], ..Request::default() }
}

fn plan(name: &str, request: &Request) -> Plan {
    let plan = read_plan(path(name), request).unwrap_or_else(|e| panic!("{name}: {e}"));
    assert!(plan.reading.model.problems().is_empty(), "{:?}", plan.reading.model.problems());
    plan
}

/// These remarks and no others: the words and the place.
fn doubts(plan: &Plan, expected: &[(&str, [f64; 2])]) {
    let got = &plan.reading.unclear;
    assert_eq!(got.iter().map(|u| u.at_mm.len().max(1)).sum::<usize>(), expected.len(), "{got:#?}");
    for (words, at) in expected {
        let there = |u: &&archi_drawings::Unclear| u.at_mm.iter().any(|p| (p[0] - at[0]).hypot(p[1] - at[1]) < 1.0);
        assert!(got.iter().filter(there).any(|u| u.what.contains(words)), "no '{words}' at {at:?} in {got:#?}");
    }
}

#[test]
fn marks_sizes_and_heights_come_to_their_openings() {
    let plan = plan("marks.dxf", &request());
    let expected = json!([
        { "opening": "O1", "mark": "W-1" },
        { "opening": "O2", "mark": "D-2", "width_mm": 900.0, "height_mm": 2100.0, "written": ["D-2 900x2100"] },
        { "opening": "O3", "mark": "D-2", "width_mm": 900.0, "height_mm": 2100.0, "written": ["D-2 900x2100"] },
        { "opening": "O4", "height_mm": 2070.0, "written": ["opening h = 2070"] },
        // The numbers of a size change places when only then the width fits.
        { "opening": "O5", "mark": "W-3.5", "width_mm": 1500.0, "height_mm": 1400.0, "written": ["1400x1500"] },
        { "opening": "O6", "mark": "W-3" },
        { "opening": "O7", "mark": "1" },
        { "opening": "O8", "mark": "1" },
        { "opening": "O9", "mark": "2" },
        { "opening": "O10", "mark": "W-4" },
        { "opening": "O11", "width_mm": 1500.0, "height_mm": 1400.0, "written": ["1500x1400"] },
        { "opening": "O12", "width_mm": 1200.0, "height_mm": 1500.0, "bottom_mm": 900.0, "written": ["Window 1200x1500(h), sill 900"] },
    ]);
    assert_eq!(serde_json::to_value(&plan.openings).unwrap(), expected, "{:#?}", plan.reading.unclear);
    doubts(
        &plan,
        &[
            ("opening O3 'D-2' is labelled as 900 mm wide, but 800 mm is drawn", [7400.0, -150.0]),
            ("the opening has two marks, 'W-4' and 'W-5'", [2750.0, 17850.0]),
            ("no opening was found in the wall: 'D-7'", [9281.25, 19125.0]),
        ],
    );

    let openings: Vec<_> = plan.reading.model.walls.iter().flat_map(|w| &w.openings).map(|o| serde_json::to_value(o).unwrap()).collect();
    let uses: Vec<_> = openings.iter().map(|o| o["use"].as_str().unwrap_or("-")).collect();
    assert_eq!(uses, ["window", "door", "door", "-", "window", "window", "-", "-", "-", "window", "-", "window"]);
    assert_eq!((openings[1]["width_mm"].as_f64(), openings[2]["width_mm"].as_f64()), (Some(900.0), Some(800.0)), "the width is what is drawn");
    assert_eq!(openings[1]["height_mm"], json!(2100.0));
    assert_eq!(openings[1]["from"], json!({ "*": "plan", "height_mm": "marks" }));
    assert_eq!(openings[11]["from"], json!({ "*": "plan", "height_mm": "marks", "bottom_mm": "marks" }));
    assert_eq!((&openings[0]["height_mm"], &openings[0]["from"]), (&Value::Null, &json!({ "*": "plan" })));
    let source = &plan.reading.model.sources["marks"];
    assert_eq!((source.reference.as_str(), source.note.as_deref()), ("marks.dxf", Some("written beside the opening on the drawing")));
    assert!(plan.reading.axes.is_empty(), "the line from a circle to its door is no axis: {:?}", plan.reading.axes);
}

/// The rows of a table, their cells parted by `|`.
fn rows(table: &archi_drawings::Table) -> Vec<String> {
    table.rows.iter().map(|r| r.join("|")).collect()
}

#[test]
fn tables_are_read_by_rows_and_columns() {
    let found = tables(path("tables.dxf"), &Scope::default()).unwrap();
    let told: Vec<_> = found.tables.iter().map(|t| (t.kind, t.title.as_str(), t.sheet.as_deref())).collect();
    let expected = [
        (TableKind::Rooms, "Room schedule", None),
        (TableKind::Openings, "Schedule of doors and windows", None),
        (TableKind::Finishes, "Finish schedule", None),
        (TableKind::Sheets, "List of drawings", Some("A-1")),
    ];
    assert_eq!(told, expected, "{:#?}", found.tables);
    let [rooms, openings, finishes, sheets] = found.tables.as_slice() else { unreachable!() };
    assert_eq!(rooms.columns, ["Room number", "Name", "Area, m2", "Room type"]);
    assert_eq!(rows(rooms), ["1|Kitchen|8.9|", "2|Living room|13.9|", "|Total|22.8|"]);
    assert_eq!(rooms.area_mm, Extents { min_mm: [20000.0, 6100.0], max_mm: [32500.0, 10000.0] });
    assert_eq!(openings.columns, ["Mark", "Model", "Description", "Qty", "Mass of one, kg", "Remarks"]);
    let expected = ["Windows|||||", "W-1|EN 14351-1|Casement 1400x1500|1||", "Doors|||||", "1|EN 14351-2|Door leaf 900x2100|1||", "D-2|↑|Door 800x2000(h)|1||"];
    assert_eq!(rows(openings), expected, "a cell over two rows and rows over the whole width");
    let over = "Finish of the room";
    let names = ["Ceiling", "Area, m2", "Walls", "Area, m2"].map(|n| format!("{over} / {n}"));
    assert_eq!(finishes.columns, [&["Name or number of the room".to_owned()][..], &names, &["Remarks".to_owned()]].concat());
    assert_eq!(rows(finishes), ["Kitchen|Paint|8.9|Tiles|30.1|", "Living room|Paint|12.7|Wallpaper|36.2|"]);
    assert_eq!(rows(sheets), ["1|General notes|", "2|Level 1 plan. Room schedule. Finishes|", "3|Section 1-1|Rev. 1"], "no lines between the rows");
}

#[test]
fn rooms_and_openings_take_what_the_tables_say() {
    // Only the plan is read: its tables stand beside it.
    let area_mm = Some(Extents { min_mm: [-1000.0, -1000.0], max_mm: [8000.0, 5000.0] });
    for request in [request(), Request { area_mm, ..request() }] {
        let plan = plan("tables.dxf", &request);
        let openings = json!([
            { "opening": "O1", "mark": "W-1", "width_mm": 1400.0, "height_mm": 1500.0, "schedule": true, "written": ["Casement 1400x1500, EN 14351-1"] },
            { "opening": "O2", "mark": "D-2", "width_mm": 800.0, "height_mm": 2000.0, "schedule": true, "written": ["Door 800x2000(h)"] },
            { "opening": "O3", "mark": "1", "width_mm": 900.0, "height_mm": 2100.0, "schedule": true, "written": ["Door leaf 900x2100, EN 14351-2"] },
        ]);
        assert_eq!(serde_json::to_value(&plan.openings).unwrap(), openings, "{:#?}", plan.reading.unclear);
        let rooms = json!([
            { "id": "R1", "number": "1", "name": "Kitchen", "area_m2": 8.93, "written_m2": 8.93, "at_mm": [1275.0, 2000.0], "outline_mm": [[100.0, 100.0], [2450.0, 100.0], [2450.0, 3900.0], [100.0, 3900.0]], "openings": ["O1", "O3"] },
            { "id": "R2", "number": "2", "name": "Living room", "area_m2": 12.73, "written_m2": 13.9, "at_mm": [4225.0, 2000.0], "outline_mm": [[2550.0, 100.0], [5900.0, 100.0], [5900.0, 3900.0], [2550.0, 3900.0]], "openings": ["O2", "O3"] },
        ]);
        assert_eq!(serde_json::to_value(&plan.reading.rooms).unwrap(), rooms);
        doubts(
            &plan,
            &[
                ("opening O2 'D-2' is listed in the schedule as 800 mm wide, but 900 mm is drawn", [4450.0, 0.0]),
                ("room R2 'Living room': in the room schedule 13.9 m², but 12.73 m² is drawn between the walls", [4225.0, 2000.0]),
            ],
        );
        // A word in the body of a wall makes neither a table nor a stamp of it.
        assert_eq!(plan.reading.model.walls.len(), 5);
        let source = &plan.reading.model.sources["schedule"];
        assert_eq!(source.note.as_deref(), Some("the schedule of openings on the same drawing"));
    }
}

#[test]
fn a_net_of_axes_is_not_a_table() {
    let found = tables(path("net.dxf"), &Scope::default()).unwrap();
    let told: Vec<_> = found.tables.iter().map(|t| (t.kind, t.title.as_str(), t.rows.len(), t.area_mm.min_mm)).collect();
    // Marks without a header and a title do not make a list of openings either.
    assert_eq!(told, [(TableKind::Other, "", 3, [40000.0, 3600.0])], "{:#?}", found.tables);

    let plan = plan("net.dxf", &request());
    let walls: Vec<_> = plan.reading.model.walls.iter().map(|w| (w.start_mm, w.end_mm, w.drawn_mm.unwrap(), w.openings.len())).collect();
    let house = |x: f64| {
        [
            ([x, 0.0], [x, 7000.0], 300.0, 0),
            ([x, 0.0], [x + 9000.0, 0.0], 300.0, 2),
            ([x, 3500.0], [x + 4500.0, 3500.0], 100.0, 0),
            ([x, 7000.0], [x + 9000.0, 7000.0], 300.0, 0),
            ([x + 4500.0, 0.0], [x + 4500.0, 7000.0], 100.0, 1),
            ([x + 9000.0, 0.0], [x + 9000.0, 7000.0], 300.0, 0),
        ]
    };
    assert_eq!(walls, [house(0.0), house(20000.0)].concat(), "{:#?}", plan.reading.unclear);
    let marks: Vec<_> = plan.openings.iter().map(|o| o.mark.as_deref().unwrap()).collect();
    assert_eq!(marks, ["W-2", "W-2", "D-1", "W-2", "W-2", "D-1"]);
    let rooms: Vec<_> = plan.reading.rooms.iter().map(|r| (r.name.as_deref(), r.area_m2.unwrap())).collect();
    assert_eq!(rooms, [(None, 14.19), (None, 14.19), (None, 28.81), (None, 14.19), (Some("Kitchen"), 14.19), (Some("Living room"), 28.81)]);
}

#[test]
fn a_hall_between_the_ends_of_two_walls_is_not_an_opening() {
    let plan = plan("hall.dxf", &Request { opening_layers: vec!["Doors".into()], ..request() });
    let walls: Vec<_> = plan.reading.model.walls.iter().map(|w| (w.start_mm, w.end_mm, w.openings.iter().map(|o| (o.left_mm, o.width_mm)).collect::<Vec<_>>())).collect();
    let expected = [
        ([0.0, 0.0], [0.0, 8000.0], vec![]),
        ([0.0, 0.0], [12000.0, 0.0], vec![]),
        ([0.0, 4000.0], [4000.0, 4000.0], vec![]),
        ([0.0, 8000.0], [12000.0, 8000.0], vec![]),
        ([4000.0, 0.0], [4000.0, 8000.0], vec![(4400.0, 900.0)]),
        ([7000.0, 0.0], [7000.0, 8000.0], vec![(2700.0, 900.0)]),
        ([7000.0, 4000.0], [12000.0, 4000.0], vec![]),
        ([12000.0, 0.0], [12000.0, 8000.0], vec![]),
    ];
    assert_eq!(walls, expected, "{:#?}", plan.reading.unclear);
    let mut rooms: Vec<f64> = plan.reading.rooms.iter().map(|r| r.area_m2.unwrap()).collect();
    rooms.sort_by(f64::total_cmp);
    assert_eq!(rooms, [14.44, 14.44, 18.24, 18.24, 21.84]);
    doubts(&plan, &[("have no jambs between them", [5500.0, 4000.0])]);
}

#[test]
fn a_house_printed_from_a_building_model_is_read_by_its_rooms() {
    let plan = plan("cottage.dxf", &Request { opening_layers: vec!["Windows".into()], ..request() });
    let rooms: Vec<_> = plan.reading.rooms.iter().filter_map(|r| Some((r.name.as_deref()?, r.area_m2, r.written_m2?))).collect();
    let found = |name: &str| rooms.iter().find(|r| r.0 == name).unwrap_or_else(|| panic!("no '{name}' in {:#?} {:#?}", plan.reading.rooms, plan.reading.unclear));
    for name in ["Dining room", "Living room", "Bedroom", "Store room for things", "Hall"] {
        let (_, drawn, written) = found(name);
        assert!(drawn.is_some_and(|v| (v - written).abs() < 0.3), "{name}: {drawn:?} and not {written}: {:#?}", plan.reading.unclear);
    }
    let walls = &plan.reading.model.walls;
    let of = |thick: f64| walls.iter().filter(|w| (w.drawn_mm.unwrap() - thick).abs() < 1.0).count();
    // The covered walls are one with their layer; the upper one stands by itself; no step became a wall.
    assert_eq!((of(550.0), of(400.0), of(150.0), of(300.0)), (3, 1, 0, 0), "{walls:#?} {:#?}", plan.reading.unclear);
    let covered: Vec<_> = walls.iter().filter(|w| w.drawn_mm == Some(550.0)).map(|w| (w.layers.len(), w.openings.len())).collect();
    assert_eq!(covered.iter().map(|c| c.0).collect::<Vec<_>>(), [2, 2, 2]);
    let doors = walls.iter().flat_map(|w| &w.openings).filter(|o| o.width_mm == 900.0).count();
    assert_eq!(doors, 3, "{walls:#?}");
    assert!(plan.reading.unclear.iter().any(|u| u.what.contains("the border goes straight")), "{:#?}", plan.reading.unclear);
}

#[test]
fn an_empty_box_between_hatched_pieces_is_an_opening() {
    let plan = plan("boxes.dxf", &request());
    let [wall] = plan.reading.model.walls.as_slice() else { panic!("{:#?}", plan.reading.model.walls) };
    let openings: Vec<_> = wall.openings.iter().map(|o| (o.left_mm, o.width_mm)).collect();
    // Neither the place of a text nor concrete with its own hatch.
    assert_eq!((wall.start_mm, wall.end_mm, openings), ([0.0, 190.0], [14000.0, 190.0], vec![(1000.0, 900.0), (2000.0, 1500.0), (3600.0, 900.0)]));
    let ends = [6000.0, 6700.0, 8000.0, 9200.0].map(|x| ("a line on the wall layer has no pair", [x, 190.0]));
    doubts(&plan, &[&[("empty places between their pieces in one line: 3; they are counted as openings", [1450.0, 190.0])][..], &ends].concat());
}

#[test]
fn a_door_between_the_end_of_a_wall_and_the_side_of_another() {
    let request = Request { opening_layers: vec!["Doors".into()], ..request() };
    let plan = plan("ends.dxf", &request);
    let walls: Vec<_> = plan.reading.model.walls.iter().map(|w| (w.start_mm, w.end_mm, w.openings.iter().map(|o| (o.left_mm, o.width_mm, o.usage)).collect::<Vec<_>>())).collect();
    let door = |left: f64| vec![(left, 900.0, Some(OpeningUse::Door))];
    let expected = [
        ([0.0, 100.0], [12000.0, 100.0], vec![]),
        ([2060.0, -4000.0], [2060.0, 100.0], door(3100.0)),
        ([5060.0, -4000.0], [5060.0, 100.0], door(3100.0)),
        ([8060.0, -4000.0], [8060.0, 100.0], door(3100.0)),
        // Nothing says that there is a door: the wall ends where it is drawn.
        ([11060.0, -4000.0], [11060.0, -900.0], vec![]),
        ([20000.0, 100.0], [28000.0, 100.0], vec![(2000.0, 2800.0, None)]),
        ([30000.0, 200.0], [32000.0, 200.0], vec![]),
        // The door hangs in the partition, up to the end of the thicker wall.
        ([32000.0, 60.0], [33260.0, 60.0], door(0.0)),
        ([33260.0, 60.0], [33260.0, 3000.0], vec![]),
    ];
    assert_eq!(walls, expected, "{:#?}", plan.reading.unclear);
    // The lines of axes beside the wide opening are no leaders, and their names are no marks of it.
    let marks: Vec<_> = plan.openings.iter().map(|o| (o.opening.as_str(), o.mark.as_deref().unwrap())).collect();
    assert_eq!(marks, [("O1", "D-1"), ("O2", "D-2")]);
    assert_eq!(plan.reading.axes.iter().map(|a| a.name.as_str()).collect::<Vec<_>>(), ["1", "2"]);
}

#[test]
fn heights_are_read_from_a_section() {
    let found = heights(path("section.dxf"), &Scope::default()).unwrap();
    let [section] = found.sections.as_slice() else { panic!("{:#?}", found.sections) };
    assert_eq!(section.title, "Section 1-1");
    let levels: Vec<_> = section.levels.iter().map(|l| (l.elevation_mm, l.y_mm, l.slab.map(|s| (s.floor_mm, s.thickness_mm)))).collect();
    let slab = Some((50.0, 200.0));
    assert_eq!(levels, [(-450.0, -8450.0, None), (0.0, -8000.0, slab), (900.0, -7100.0, None), (2400.0, -5600.0, None), (3300.0, -4700.0, slab), (6600.0, -1400.0, slab)]);
    assert_eq!(serde_json::to_value(&section.axes).unwrap(), json!([{ "from": "A", "to": "B", "mm": 4000.0 }]));
}

#[test]
fn drawings_that_stand_in_a_row_are_read_each_by_itself() {
    let found = heights(path("row.dxf"), &Scope::default()).unwrap();
    let of = |s: &archi_drawings::Section| {
        let slabs: Vec<_> = s.levels.iter().map(|l| (l.elevation_mm, l.y_mm, l.slab.map(|s| (s.floor_mm, s.thickness_mm)))).collect();
        (s.title.clone(), slabs, s.axes.iter().map(|a| (a.from.clone(), a.to.clone(), a.mm)).collect::<Vec<_>>())
    };
    let expected = |title: &str, slab: Option<(f64, f64)>, axes: (&str, &str, f64)| (title.to_owned(), [0.0, 3300.0, 6600.0].map(|at| (at, at, slab)).to_vec(), vec![(axes.0.to_owned(), axes.1.to_owned(), axes.2)]);
    let untitled = |slab: (f64, f64)| (String::new(), [0.0, 3000.0, 6000.0].map(|at| (at, at - 20_000.0, Some(slab))).to_vec(), vec![]);
    let all = [
        expected("Elevation 1-2", None, ("1", "2", 6000.0)),
        expected("Section 1-1", Some((50.0, 200.0)), ("A", "B", 4000.0)),
        expected("Section 2-2", Some((100.0, 160.0)), ("1", "2", 6000.0)),
        untitled((80.0, 180.0)),
        untitled((80.0, 220.0)),
    ];
    assert_eq!(found.sections.iter().map(of).collect::<Vec<_>>(), all, "{:#?}", found.sections);
    let places: Vec<_> = found.sections.iter().map(|s| (s.area_mm.min_mm[0], s.area_mm.max_mm[0])).collect();
    assert!([&places[..3], &places[3..]].iter().all(|row| row.windows(2).all(|w| w[0].1 < w[1].0)), "{places:?}");
}

#[test]
fn a_plan_takes_its_level_and_the_height_of_its_walls_from_the_section() {
    let of_plan = Extents { min_mm: [-3000.0, -3000.0], max_mm: [8000.0, 7000.0] };
    let of_section = Extents { min_mm: [18000.0, -13000.0], max_mm: [30000.0, 0.0] };
    let alone = Request { area_mm: Some(of_plan), ..request() };
    let plan_alone = plan("section.dxf", &alone);
    let level = |p: &Plan| (p.reading.model.levels[0].name.clone(), p.reading.model.levels[0].elevation_mm);
    assert_eq!(level(&plan_alone), ("Level 2".to_owned(), 3300.0), "the title says it");
    assert!(plan_alone.reading.model.walls.iter().all(|w| w.height_mm.is_none()));
    assert_eq!(plan_alone.reading.model.sources["level"].note.as_deref(), Some("the elevation is written on the plan: 'Level 2 plan at +3.300'"));

    let place = SectionPlace { path: None, area_mm: Some(of_section) };
    let both = plan("section.dxf", &Request { section: Some(place.clone()), ..alone.clone() });
    let model = &both.reading.model;
    assert_eq!(level(&both), ("Level 2".to_owned(), 3300.0));
    // From the floor to the slab over it: 3300 − 50 − 200.
    assert!(model.walls.len() == 4 && model.walls.iter().all(|w| w.height_mm == Some(3050.0) && w.from["height_mm"] == "section"), "{:#?}", model.walls);
    let note = model.sources["section"].note.as_deref().unwrap();
    assert_eq!(note, "'Section 1-1': the floor of the storey is at 3300 mm, the next floor is 3300 mm above, 50 mm of it is the floor build-up and 200 mm the slab; the walls go up to the underside of the slab");
    // A dimension that is not what is drawn breaks its chain too.
    let expected = [("the dimension says '2600' but 2500 mm is drawn", [4750.0, -1000.0]), ("the chain of dimensions 2000 + 1500 + 2600 = 6100, but the overall dimension above it is 6000", [3000.0, -1000.0])];
    doubts(&both, &expected);

    let wrong = plan("section.dxf", &Request { section: Some(place), elevation_mm: Some(3000.0), ..alone });
    assert!(wrong.reading.unclear.iter().any(|u| u.what.contains("the plan is at the level 3000 mm, but the floors of the section are at 0, 3300 mm")), "{:#?}", wrong.reading.unclear);
}

#[test]
fn axes_are_told_with_their_steps() {
    let seen = overview(path("section.dxf"), &Scope::default()).unwrap();
    // The letters stand under the section too: the same step is told once.
    let steps = json!([{ "from": "1", "to": "2", "mm": 6000.0, "written": "6000" }, { "from": "A", "to": "B", "mm": 4000.0, "written": "4000" }]);
    assert_eq!(serde_json::to_value(&seen.steps).unwrap(), steps);
    assert_eq!(seen.broken_chains.iter().map(|c| (c.sum, c.overall.as_deref())).collect::<Vec<_>>(), [(6100.0, Some("6000"))]);
}

#[test]
fn sizes_prove_the_unit_of_the_drawing() {
    // No unit in the file: the sizes are enough.
    let request = Request { opening_layers: vec!["Windows".into()], ..request() };
    let read = read_walls(path("no_units_by_sizes.dxf"), &request).unwrap();
    let wall = &read.model.walls[0];
    assert_eq!((wall.start_mm, wall.end_mm, wall.drawn_mm), ([0.0, -100.0], [6000.0, -100.0], Some(200.0)));
    assert!(read.model.sources["plan"].note.as_deref().unwrap().contains("the drawing unit of 1000 mm is taken from the dimensions"));
    let seen = overview(path("no_units_by_sizes.dxf"), &Scope::default()).unwrap();
    assert_eq!(seen.proved_unit.map(|p| (p.mm_per_unit, p.agree, p.of)), Some((1000.0, 4, 4)));

    // The file says millimetres, the sizes say metres: nothing is changed in silence.
    let seen = overview(path("wrong_units_by_sizes.dxf"), &Scope::default()).unwrap();
    assert_eq!((seen.units.mm_per_unit, seen.proved_unit.map(|p| p.mm_per_unit), seen.dimensions.differ.len()), (1.0, Some(1000.0), 0));
    assert!(seen.notes.iter().any(|n| n.contains("Set mm_per_unit = 1000")), "{:?}", seen.notes);
    let right = overview(path("wrong_units_by_sizes.dxf"), &Scope { mm_per_unit: Some(1000.0), ..Scope::default() }).unwrap();
    assert!(right.proved_unit.is_none() && !right.notes.iter().any(|n| n.contains("mm_per_unit")), "{:?}", right.notes);
}
