//! What the English tests of the same functions do not cover: words in Russian.

mod labels {
    use archi_core::model::OpeningUse::{Door, Window};

    use crate::label::{Said, read, size_in};

    fn told(text: &str) -> Said {
        read(text, false).unwrap_or_else(|| panic!("{text} is not read"))
    }

    #[test]
    fn marks_of_windows_and_doors() {
        for (text, usage, key) in [
            ("ОК-1", Window, "OK1"),
            ("OK - 3.5", Window, "OK3.5"),
            ("ок3а", Window, "OK3A"),
            ("Д-2", Door, "Д2"),
            ("ДВ 12", Door, "ДB12"),
            ("Дн-50", Door, "ДH50"),
            ("ДПМ-1", Door, "ДПM1"),
            ("Д-2-1", Door, "Д2-1"),
            ("ОК-1 (2 шт.)", Window, "OK1"),
        ] {
            let said = told(text);
            assert_eq!((said.usage, said.mark.map(|m| m.key), said.sure), (Some(usage), Some(key.to_owned()), true), "{text}");
        }
        for other in ["Ду 50", "Дн110", "Д=25", "Д25мм", "Д16 А400", "Д 100", "Д-1, Д-2", "Дом 5", "ОП-5", "В1", "О2", "Кухня", "1", "3600", "±0.000", "Папка: Д-10-12."] {
            assert_eq!(read(other, false), None, "{other}");
        }
        assert_eq!(read("В-1", true).unwrap().usage, Some(Window));
    }

    #[test]
    fn standard_names_hold_the_size() {
        for (text, drawn, size) in [
            // GOST 6629: the height, then the width, in decimetres.
            ("ДГ 21-9", 900.0, (900.0, 2100.0)),
            ("ДО 21-10П", 1000.0, (1000.0, 2100.0)),
            ("ДГ21-9", 800.0, (900.0, 2100.0)),
            // GOST 11214.
            ("ОС 15-9", 900.0, (900.0, 1500.0)),
            ("БС 22-7,5", 750.0, (750.0, 2200.0)),
            // GOST 475.
            ("ДМ 1Рл 21 х 9 Г ПрБ Мд1", 900.0, (900.0, 2100.0)),
            // GOST 30674 and 31173: millimetres.
            ("ОП В2 1840-1220 (4М1-16Аг-К4)", 1220.0, (1220.0, 1840.0)),
            ("ДСВ ДКН 2100-1270 М3", 1300.0, (1270.0, 2100.0)),
            ("ОК-1 1500х1400", 1500.0, (1500.0, 1400.0)),
            ("ОК-1 1500х1400", 1400.0, (1400.0, 1500.0)),
            ("Окно 1510x1460(h)", 1300.0, (1510.0, 1460.0)),
            ("дверь 0,9х2,1", 900.0, (900.0, 2100.0)),
            ("дверь 2,1*0,9 м", 900.0, (900.0, 2100.0)),
            ("ПВХ 1500×1400", 1500.0, (1500.0, 1400.0)),
            ("1500/1400", 1500.0, (1500.0, 1400.0)),
            ("900", 900.0, (0.0, 0.0)),
        ] {
            let got = read(text, false).and_then(|s| s.size).and_then(|s| s.at(drawn));
            assert_eq!(got.unwrap_or_default(), size, "{text}");
        }
        assert_eq!(told("ДГ 21-9").mark.unwrap().key, "ДГ21-9");
        assert_eq!(told("ДО 21-10П").mark.unwrap().text, "ДО 21-10П");
        assert_eq!(told("ДМ 1Рл 21 х 9").mark.unwrap().text, "ДМ 1Рл");
        // A number that is something else is no size where the opening is drawn otherwise.
        let of = |text: &str, drawn: f64| told(text).size.and_then(|s| s.at(drawn));
        assert_eq!((of("ОК 15-12", 1200.0), of("ОК 15-12", 1800.0)), (Some((1200.0, 1500.0)), None));
        assert_eq!((of("1500х1400", 1390.0), of("1500х1400", 900.0)), (Some((1400.0, 1500.0)), None));
        assert!(read("10-10", false).is_none() && read("40*40*4", false).is_none());
        assert!(read("Плитка керамическая 300x600мм", false).is_none());
        // Norms are not sizes.
        assert_eq!(size_in("Блок оконный ОП В2 1500-1400, ГОСТ 30674-99").and_then(|s| s.at(1400.0)), Some((1400.0, 1500.0)));
        assert!(size_in("ГОСТ 475-2016").is_none() && size_in("ГОСТ Р 475-2016").is_none());
    }

    #[test]
    fn heights_are_read_only_where_an_opening_is_named() {
        let of = |text: &str| read(text, false).map(|s| (s.height_mm, s.bottom_mm, s.usage));
        assert_eq!(of("h проема - 2070 (от пола)"), Some((Some(2070.0), None, None)));
        assert_eq!(of("h окна - 1500, h под - 850 (от пола)"), Some((Some(1500.0), Some(850.0), Some(Window))));
        assert_eq!(of("h окна - 600, h - 1650 (от пола)"), Some((Some(600.0), Some(1650.0), Some(Window))));
        assert_eq!(of("сдвижная дверь,  h проема= 2100мм"), Some((Some(2100.0), None, Some(Door))));
        assert_eq!(of("Окно, высота 1,5 м, низ 0,9 м от пола"), Some((Some(1500.0), Some(900.0), Some(Window))));
        assert_eq!(of("ОК-3 h=1500"), Some((Some(1500.0), None, Some(Window))));
        for other in ["h=2500мм", "h- 300мм (розетка) от пола", "h = -1200мм", "h=1.40м", "h подпорной стены - 3000 (от грунта)"] {
            assert_eq!(of(other), None, "{other}");
        }
        // A switch at a door says nothing about the door.
        assert_eq!(of("h- 900мм (выключатель) от пола на дверном наличнике"), None);
        assert_eq!(of("Входная дверь"), Some((None, None, Some(Door))));
        for other in ["Ряд дверных проёмов", "Ригель витража", "расширить проем до 1000мм", "Обрамление проёма - уголок 40*40*4"] {
            assert_eq!(of(other), None, "{other}");
        }
    }
}

mod rooms {
    use crate::rooms::words::{Said, line, lines, order, same_number};

    fn said(number: Option<&str>, name: Option<&str>, area_m2: Option<f64>, unit: bool) -> Said {
        Said { number: number.map(str::to_owned), name: name.map(str::to_owned), area_m2, unit }
    }

    #[test]
    fn words_in_a_room() {
        for (text, expected) in [
            ("Кухня", said(None, Some("Кухня"), None, false)),
            ("1 Кухня-гостиная", said(Some("1"), Some("Кухня-гостиная"), None, false)),
            ("Жилая комната", said(None, Some("Жилая комната"), None, false)),
            ("С/у", said(None, Some("С/у"), None, false)),
            ("Кухня 12,45", said(None, Some("Кухня"), Some(12.45), false)),
            ("Кухня S=12,45 м2", said(None, Some("Кухня"), Some(12.45), true)),
            ("12.5 м²", said(None, None, Some(12.5), true)),
            ("12,45м2", said(None, None, Some(12.45), true)),
            ("12,45", said(None, None, Some(12.45), false)),
            ("20 м2", said(None, None, Some(20.0), true)),
            ("150 SF", said(None, None, Some(13.94), true)),
            ("3а", said(Some("3а"), None, None, false)),
            ("12", said(Some("12"), None, None, false)),
        ] {
            assert_eq!(line(text), expected, "{text}");
        }
        assert_eq!(line("1.05"), said(Some("1.05"), None, Some(1.05), false), "a number of a room or an area");
        for other in ["План кухни", "Балконная дверь", "Шкаф", "3600", "ОК-1", "+3,300", "2 окна", "Душевая кабина", "h=2,50", "h = 2,50"] {
            assert_eq!(line(other), Said::default(), "{other}");
        }
        assert_eq!(lines(["1", "Спальня", "14,2 м2"].into_iter()), said(Some("1"), Some("Спальня"), Some(14.2), true));
    }

    #[test]
    fn numbers_with_letters_go_in_their_order() {
        let mut numbers = ["10", "2а", "2"];
        numbers.sort_by_key(|n| order(n));
        assert_eq!(numbers, ["2", "2а", "10"]);
        assert!(same_number("2А", "2а") && !same_number("2", "2а"));
    }
}

mod schedules {
    use crate::Extents;
    use crate::tables::rows::{Listed, openings, rooms};
    use crate::tables::{Kind, Table};

    fn table(kind: Kind, columns: &[&str], rows: &[&[&str]]) -> Table {
        let own = |list: &[&str]| list.iter().map(|&s| s.to_owned()).collect::<Vec<_>>();
        Table { title: String::new(), kind, sheet: None, area_mm: Extents { min_mm: [0.0; 2], max_mm: [1.0; 2] }, columns: own(columns), rows: rows.iter().map(|r| own(r)).collect() }
    }

    #[test]
    fn sizes_of_openings_are_found_in_any_column() {
        let size = |list: &[Listed], key: &str, drawn: f64| list.iter().find(|l| l.key == key).and_then(|l| l.size).and_then(|s| s.at(drawn));
        let by_name = openings(&[table(
            Kind::Openings,
            &["Поз.", "Обозначение", "Наименование", "Кол.", "Примечание"],
            &[&["", "", "Окна", "", ""], &["ОК-1", "ГОСТ 30674-99", "ОП В2 1500-1400", "4", ""], &["1", "ГОСТ 475-2016", "ДГ 21-9", "2", ""], &["ОК-3, ОК-3а", "", "Окно 1500х600(h)", "1", ""]],
        )]);
        assert_eq!(by_name.iter().map(|l| l.key.as_str()).collect::<Vec<_>>(), ["OK1", "1", "OK3", "OK3A"]);
        assert_eq!((size(&by_name, "OK1", 1400.0), size(&by_name, "1", 900.0)), (Some((1400.0, 1500.0)), Some((900.0, 2100.0))));
        assert_eq!((size(&by_name, "OK3A", 1500.0), by_name[0].name.as_str()), (Some((1500.0, 600.0)), "ОП В2 1500-1400, ГОСТ 30674-99"));
        let by_sides = openings(&[table(Kind::Other, &["Марка", "Размер проема, мм / b", "Размер проема, мм / h"], &[&["Д-1", "910", "2 070"], &["Р-1", "100", "200"]])]);
        assert_eq!((by_sides.len(), size(&by_sides, "Д1", 900.0)), (1, Some((910.0, 2070.0))));
        let together = openings(&[table(Kind::Openings, &["Марка", "Размер проема bxh"], &[&["ОК-2", "1,5х1,2"]])]);
        assert_eq!(size(&together, "OK2", 1500.0), Some((1500.0, 1200.0)));
    }

    #[test]
    fn rooms_are_listed_by_their_numbers() {
        let list = rooms(&[table(Kind::Rooms, &["Номер помещения", "Наименование", "Площадь, м2", "Кат. помещения"], &[&["1", "Кухня", "12,45", ""], &["2а", "Коридор", "8.1", ""], &["", "Итого:", "20,55", ""]])]);
        let told: Vec<_> = list.iter().map(|r| (r.number.as_str(), r.name.as_str(), r.area_m2)).collect();
        assert_eq!(told, [("1", "Кухня", Some(12.45)), ("2а", "Коридор", Some(8.1))]);
    }
}

mod titles {
    use crate::heights::{level, level_in_title, storey_in_title};
    use crate::legend::{is_title, thickness};
    use crate::tables::stamp::scale;

    #[test]
    fn storeys_and_levels() {
        assert_eq!((level("Ур.ч.п. +3,300"), level("отм. 12.600"), level("ОК-3.500")), (Some(3300.0), Some(12600.0), None));
        assert_eq!(level_in_title("Черновой план 2 этажа на отм. 3.000"), Some(3000.0));
        assert_eq!(level_in_title("План цокольного этажа на отметке -2,700 (М 1:100)"), Some(-2700.0));
        assert_eq!(level_in_title("План 2 этажа"), None);
        for (text, storey) in [("План 2 этажа", Some(2)), ("Черновой план 3-го этажа", Some(3)), ("План первого этажа", Some(1)), ("План цокольного этажа", Some(-1)), ("План 7-10 этажей", None), ("План кровли", None), ("Лифт до 5 этажа", None)] {
            assert_eq!(storey_in_title(text), storey, "{text}");
        }
    }

    #[test]
    fn legends_and_scales() {
        assert!(["Условные обозначения:", " УСЛОВНЫЕ ОБОЗНАЧЕНИЯ", "Условное обозначение", "Шартты белгілер"].iter().all(|t| is_title(t)));
        assert!(!is_title("Обозначения марок даны условно"));
        assert_eq!((thickness("стена из газоблока 190мм"), thickness("Перегородка, δ=120"), thickness("кирпич 250х120х65 мм")), (Some(190.0), Some(120.0), None));
        assert_eq!((scale("План 1 этажа. М 1:100").as_deref(), scale("План М 1:100, узел М 1:10")), (Some("1:100"), None));
    }
}
