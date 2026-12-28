//! Drawings whose words are Russian: the same objects as in the English samples, and a title block of GOST R 21.101.

use std::path::PathBuf;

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
    let plan = plan("russian_marks.dxf", &request());
    let expected = json!([
        { "opening": "O1", "mark": "ОК-1" },
        { "opening": "O2", "mark": "ДГ 21-9", "width_mm": 900.0, "height_mm": 2100.0 },
        { "opening": "O3", "mark": "ДГ 21-9", "width_mm": 900.0, "height_mm": 2100.0 },
        { "opening": "O4", "height_mm": 2070.0, "written": ["h проема - 2070 (от пола)"] },
        // The numbers of a size change places when only then the width fits.
        { "opening": "O5", "mark": "ОК-3.5", "width_mm": 1500.0, "height_mm": 1400.0, "written": ["1400х1500"] },
        { "opening": "O6", "mark": "OK-3" },
        { "opening": "O7", "mark": "1" },
        { "opening": "O8", "mark": "1" },
        { "opening": "O9", "mark": "2" },
        { "opening": "O10", "mark": "ОК-4" },
        { "opening": "O11", "width_mm": 1500.0, "height_mm": 1400.0, "written": ["1500х1400"] },
        { "opening": "O12", "width_mm": 1200.0, "height_mm": 1500.0, "bottom_mm": 900.0, "written": ["Окно 1200х1500(h), низ 900"] },
    ]);
    assert_eq!(serde_json::to_value(&plan.openings).unwrap(), expected, "{:#?}", plan.reading.unclear);
    doubts(
        &plan,
        &[
            ("opening O3 'ДГ 21-9' is labelled as 900 mm wide, but 800 mm is drawn", [7400.0, -150.0]),
            ("the opening has two marks, 'ОК-4' and 'ОК-5'", [2750.0, 17850.0]),
            ("no opening was found in the wall: 'Д-7'", [9281.25, 19125.0]),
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
    assert_eq!((source.reference.as_str(), source.note.as_deref()), ("russian_marks.dxf", Some("written beside the opening on the drawing")));
    assert!(plan.reading.axes.is_empty(), "the line from a circle to its door is no axis: {:?}", plan.reading.axes);
}

/// The rows of a table, their cells parted by `|`.
fn rows(table: &archi_drawings::Table) -> Vec<String> {
    table.rows.iter().map(|r| r.join("|")).collect()
}

#[test]
fn tables_are_read_by_rows_and_columns() {
    let found = tables(path("russian_tables.dxf"), &Scope::default()).unwrap();
    let told: Vec<_> = found.tables.iter().map(|t| (t.kind, t.title.as_str(), t.sheet.as_deref())).collect();
    let expected = [
        (TableKind::Rooms, "Экспликация помещений", None),
        (TableKind::Openings, "Спецификация элементов заполнения проёмов", None),
        (TableKind::Finishes, "Ведомость отделки помещений", None),
        (TableKind::Sheets, "Ведомость рабочих чертежей", Some("A-1")),
    ];
    assert_eq!(told, expected, "{:#?}", found.tables);
    let [rooms, openings, finishes, sheets] = found.tables.as_slice() else { unreachable!() };
    assert_eq!(rooms.columns, ["Номер помещения", "Наименование", "Площадь, м2", "Кат. пом."]);
    assert_eq!(rows(rooms), ["1|Кухня|8,9|", "2|Гостиная|13,9|", "|Итого|22,8|"]);
    assert_eq!(rooms.area_mm, Extents { min_mm: [20000.0, 6100.0], max_mm: [32500.0, 10000.0] });
    assert_eq!(openings.columns, ["Поз.", "Обозначение", "Наименование", "Кол.", "Масса ед., кг", "Примечание"]);
    let expected = ["Окна|||||", "ОК-1|ГОСТ 30674-99|ОП В2 1500-1400|1||", "Двери|||||", "1|ГОСТ 475-2016|ДГ 21-9|1||", "Д-2|↑|Дверь 800х2000(h)|1||"];
    assert_eq!(rows(openings), expected, "a cell over two rows and rows over the whole width");
    let over = "Вид отделки элементов интерьеров";
    let names = ["Потолок", "Площадь, м2", "Стены", "Площадь, м2"].map(|n| format!("{over} / {n}"));
    assert_eq!(finishes.columns, [&["Наименование или номер помещения".to_owned()][..], &names, &["Примечание".to_owned()]].concat());
    assert_eq!(rows(finishes), ["Кухня|Окраска ВД|8,9|Плитка|30,1|", "Гостиная|Окраска ВД|12,7|Обои|36,2|"]);
    assert_eq!(rows(sheets), ["1|Общие данные|", "2|План 1 этажа. Экспликация помещений. Ведомость отделки|", "3|Разрез 1-1|Изм. 1"], "no lines between the rows");
}

#[test]
fn graphs_of_a_stamp_are_named() {
    let found = tables(path("russian_tables.dxf"), &Scope::default()).unwrap();
    let [model, paper] = found.stamps.as_slice() else { panic!("{:#?}", found.stamps) };
    let expected = json!({
        "area_mm": { "min_mm": [23000.0, -49500.0], "max_mm": [41500.0, -44000.0] },
        "code": "12-24-АР",
        "object": "Жилой дом по ул. Примерной, 1 в г. Энске",
        "building": "Корпус 2",
        "images": "План 1 этажа. М 1:100",
        "stage": "Р",
        "number": "5",
        "count": "24",
        "scale": "1:100",
        "organisation": "ТОО «Пример»",
        "people": [
            { "role": "Разраб.", "name": "Петрова", "date": "12.24" },
            { "role": "Проверил", "name": "Сидоров", "date": "12.24" },
            { "role": "ГИП", "name": "Иванов", "date": "12.24" },
            { "role": "Н.контр.", "name": "Ким" },
        ],
    });
    assert_eq!(serde_json::to_value(model).unwrap(), expected);
    assert_eq!((paper.sheet.as_deref(), paper.number.as_deref(), paper.object.as_deref(), paper.scale.as_deref()), (Some("A-1"), Some("1"), Some("Жилой дом"), None));
    let only = tables(path("russian_tables.dxf"), &Scope { sheet: Some("A-1".into()), ..Scope::default() }).unwrap();
    assert_eq!((only.tables.len(), only.stamps.len()), (1, 1));
}

#[test]
fn rooms_and_openings_take_what_the_tables_say() {
    // Only the plan is read: its tables stand beside it.
    let area_mm = Some(Extents { min_mm: [-1000.0, -1000.0], max_mm: [8000.0, 5000.0] });
    for request in [request(), Request { area_mm, ..request() }] {
        let plan = plan("russian_tables.dxf", &request);
        let openings = json!([
            { "opening": "O1", "mark": "ОК-1", "width_mm": 1400.0, "height_mm": 1500.0, "schedule": true, "written": ["ОП В2 1500-1400, ГОСТ 30674-99"] },
            { "opening": "O2", "mark": "Д-2", "width_mm": 800.0, "height_mm": 2000.0, "schedule": true, "written": ["Дверь 800х2000(h)"] },
            { "opening": "O3", "mark": "1", "width_mm": 900.0, "height_mm": 2100.0, "schedule": true, "written": ["ДГ 21-9, ГОСТ 475-2016"] },
        ]);
        assert_eq!(serde_json::to_value(&plan.openings).unwrap(), openings, "{:#?}", plan.reading.unclear);
        let rooms = json!([
            { "id": "R1", "number": "1", "name": "Кухня", "area_m2": 8.93, "written_m2": 8.93, "at_mm": [1275.0, 2000.0], "outline_mm": [[100.0, 100.0], [2450.0, 100.0], [2450.0, 3900.0], [100.0, 3900.0]], "openings": ["O1", "O3"] },
            { "id": "R2", "number": "2", "name": "Гостиная", "area_m2": 12.73, "written_m2": 13.9, "at_mm": [4225.0, 2000.0], "outline_mm": [[2550.0, 100.0], [5900.0, 100.0], [5900.0, 3900.0], [2550.0, 3900.0]], "openings": ["O2", "O3"] },
        ]);
        assert_eq!(serde_json::to_value(&plan.reading.rooms).unwrap(), rooms);
        doubts(
            &plan,
            &[
                ("opening O2 'Д-2' is listed in the schedule as 800 mm wide, but 900 mm is drawn", [4450.0, 0.0]),
                ("room R2 'Гостиная': in the room schedule 13.9 m², but 12.73 m² is drawn between the walls", [4225.0, 2000.0]),
            ],
        );
        // A word in the body of a wall makes neither a table nor a stamp of it.
        assert_eq!(plan.reading.model.walls.len(), 5);
        let source = &plan.reading.model.sources["schedule"];
        assert_eq!(source.note.as_deref(), Some("the schedule of openings on the same drawing"));
    }
}

#[test]
fn heights_are_read_from_a_section() {
    let found = heights(path("russian_section.dxf"), &Scope::default()).unwrap();
    let [section] = found.sections.as_slice() else { panic!("{:#?}", found.sections) };
    assert_eq!(section.title, "Разрез 1-1");
    let levels: Vec<_> = section.levels.iter().map(|l| (l.elevation_mm, l.y_mm, l.slab.map(|s| (s.floor_mm, s.thickness_mm)))).collect();
    let slab = Some((50.0, 200.0));
    assert_eq!(levels, [(-450.0, -8450.0, None), (0.0, -8000.0, slab), (900.0, -7100.0, None), (2400.0, -5600.0, None), (3300.0, -4700.0, slab), (6600.0, -1400.0, slab)]);
    assert_eq!(serde_json::to_value(&section.axes).unwrap(), json!([{ "from": "А", "to": "Б", "mm": 4000.0 }]));
}

#[test]
fn a_plan_takes_its_level_and_the_height_of_its_walls_from_the_section() {
    let of_plan = Extents { min_mm: [-3000.0, -3000.0], max_mm: [8000.0, 7000.0] };
    let of_section = Extents { min_mm: [18000.0, -13000.0], max_mm: [30000.0, 0.0] };
    let alone = Request { area_mm: Some(of_plan), ..request() };
    let plan_alone = plan("russian_section.dxf", &alone);
    let level = |p: &Plan| (p.reading.model.levels[0].name.clone(), p.reading.model.levels[0].elevation_mm);
    assert_eq!(level(&plan_alone), ("Level 2".to_owned(), 3300.0), "the title says it");
    assert!(plan_alone.reading.model.walls.iter().all(|w| w.height_mm.is_none()));
    assert_eq!(plan_alone.reading.model.sources["level"].note.as_deref(), Some("the elevation is written on the plan: 'План 2 этажа на отм. +3,300'"));

    let place = SectionPlace { path: None, area_mm: Some(of_section) };
    let both = plan("russian_section.dxf", &Request { section: Some(place.clone()), ..alone.clone() });
    let model = &both.reading.model;
    assert_eq!(level(&both), ("Level 2".to_owned(), 3300.0));
    // From the floor to the slab over it: 3300 − 50 − 200.
    assert!(model.walls.len() == 4 && model.walls.iter().all(|w| w.height_mm == Some(3050.0) && w.from["height_mm"] == "section"), "{:#?}", model.walls);
    let note = model.sources["section"].note.as_deref().unwrap();
    assert_eq!(note, "'Разрез 1-1': the floor of the storey is at 3300 mm, the next floor is 3300 mm above, 50 mm of it is the floor build-up and 200 mm the slab; the walls go up to the underside of the slab");
    // A dimension that is not what is drawn breaks its chain too.
    let expected = [("the dimension says '2600' but 2500 mm is drawn", [4750.0, -1000.0]), ("the chain of dimensions 2000 + 1500 + 2600 = 6100, but the overall dimension above it is 6000", [3000.0, -1000.0])];
    doubts(&both, &expected);

    let wrong = plan("russian_section.dxf", &Request { section: Some(place), elevation_mm: Some(3000.0), ..alone });
    assert!(wrong.reading.unclear.iter().any(|u| u.what.contains("the plan is at the level 3000 mm, but the floors of the section are at 0, 3300 mm")), "{:#?}", wrong.reading.unclear);
}

#[test]
fn an_old_cp1251_file() {
    let request = Request { wall_layers: vec!["стены".into()], opening_layers: vec!["ОКНА".into()], ..request() };
    let reading = read_walls(path("wall_cp1251.dxf"), &request).unwrap();
    let texts: Vec<&str> = reading.texts.iter().map(|t| t.text.as_str()).collect();
    assert_eq!(texts, ["Қаб ⌀100 Стена", "ОК-1"]);
    let seen = overview(path("wall_cp1251.dxf"), &Scope::default()).unwrap();
    let names: Vec<&str> = seen.layers.iter().map(|l| l.name.as_str()).collect();
    assert!(["Стены", "Окна", "Подписи", "Размеры"].iter().all(|n| names.contains(n)), "{names:?}");
}

#[test]
fn a_legend_and_titles_in_a_row() {
    let samples: Vec<_> = read_walls(path("russian_frame.dxf"), &Request { opening_layers: vec!["Windows".into()], ..request() }).unwrap().model.sources.into_values().filter_map(|s| s.note).filter(|n| n.starts_with("legend")).collect();
    assert_eq!(samples, ["legend: the sample 'Кладка из газоблока D500, δ=300' is drawn the same way", "legend: the sample 'Перегородка из кирпича 120 мм' is drawn the same way"]);
    let row = heights(path("russian_row.dxf"), &Scope::default()).unwrap();
    assert_eq!(row.sections.iter().map(|s| s.title.as_str()).collect::<Vec<_>>(), ["Фасад 1-2", "Разрез 1-1", "Разрез 2-2", "", ""]);
}
