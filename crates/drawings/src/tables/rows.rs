//! What the plan needs from tables: sizes of windows and doors by their marks, names and areas of rooms by their numbers.

use super::read::SAME_AS_ABOVE;
use super::{Kind, Table};
use crate::cyrillic::{columns as ru, upper};
use crate::label::{self, Size};

/// A row about a window or a door.
#[derive(Clone, Debug, PartialEq)]
pub struct Listed {
    /// As it is looked for.
    pub key: String,
    pub size: Option<Size>,
    /// As the schedule describes it.
    pub name: String,
}

/// A row of the list of rooms.
#[derive(Clone, Debug, PartialEq)]
pub struct Named {
    pub number: String,
    pub name: String,
    pub area_m2: Option<f64>,
}

/// The first column with one of these words in its name, in English or in Russian.
fn column(table: &Table, words: &[&str], russian: &[&str]) -> Option<usize> {
    table.columns.iter().position(|c| {
        // Remarks are no marks.
        let name = upper(c).replace("REMARK", "");
        words.iter().chain(russian).any(|w| name.contains(w))
    })
}

fn number(text: &str) -> Option<f64> {
    let text: String = text.trim().chars().map(|c| if c == ',' { '.' } else { c }).filter(|c| !c.is_whitespace()).collect();
    text.trim_end_matches(char::is_alphabetic).parse().ok().filter(|v: &f64| v.is_finite() && *v > 0.0)
}

/// A side of an opening written alone: in millimetres, or in metres when it is less than ten.
fn side(text: &str) -> Option<f64> {
    let v = number(text)?;
    let mm = if v < 10.0 { v * 1000.0 } else { v };
    (300.0..=9000.0).contains(&mm).then_some(mm)
}

pub fn openings(tables: &[Table]) -> Vec<Listed> {
    tables.iter().filter(|t| matches!(t.kind, Kind::Openings | Kind::Specification | Kind::Other)).flat_map(of_table).collect()
}

fn of_table(table: &Table) -> Vec<Listed> {
    let first = column(table, &["MARK", "TYPE", "NUMBER", "NO.", "№"], ru::MARK).or_else(|| table.columns.iter().position(|c| upper(c).trim() == "NO")).unwrap_or(0);
    let last = |words: &[&str], russian: &[&str]| table.columns.iter().rposition(|c| [words, russian].iter().any(|list| list.contains(&upper(c).rsplit(" / ").next().unwrap_or_default().trim())));
    let width = column(table, &["WIDTH"], ru::WIDTH).or_else(|| last(&["W", "B", "L"], ru::WIDTH_SHORT));
    let height = column(table, &["HEIGHT"], ru::HEIGHT).or_else(|| last(&["H"], ru::HEIGHT_SHORT));
    let sizes = column(table, &["SIZE", "DIMENSION"], ru::SIZE);
    let names = [column(table, &["DESCRIPTION", "NAME"], ru::NAME), column(table, &["DESIGNATION", "MODEL"], ru::DESIGNATION)];
    let mut out = Vec::new();
    for row in &table.rows {
        let mark = row.get(first).map_or("", |m| m.trim());
        // One row for several marks: `W-3, W-3a`, `D-1 (D-1L)`.
        let marks: Vec<&str> = mark.split([',', ';', '(']).map(|m| m.trim_end_matches(')').trim()).filter(|m| !m.is_empty()).collect();
        // A number is a mark only in a table about openings.
        let marked = marks.first().and_then(|m| label::read(m, true)).is_some_and(|s| s.mark.is_some());
        let numbered = table.kind == Kind::Openings && !mark.is_empty() && mark.chars().count() <= 5 && mark.starts_with(|c: char| c.is_ascii_digit());
        if !marked && !numbered || mark == SAME_AS_ABOVE {
            continue;
        }
        let cell = |k: Option<usize>| k.and_then(|k| row.get(k)).map(String::as_str).filter(|t| !t.is_empty() && *t != SAME_AS_ABOVE);
        let sides = cell(width).and_then(side).zip(cell(height).and_then(side)).map(|(w, h)| Size::plain(w, h));
        let told = || names.iter().chain([&Some(first)]).find_map(|&k| label::size_in(cell(k)?));
        let size = sides.or_else(|| label::size_in(cell(sizes)?)).or_else(told);
        let name = names.iter().filter_map(|&k| cell(k)).collect::<Vec<_>>().join(", ");
        let keys = marks.iter().map(|m| label::key(m)).filter(|key| !key.is_empty());
        out.extend(keys.map(|key| Listed { key, size, name: name.clone() }));
    }
    out
}

pub fn rooms(tables: &[Table]) -> Vec<Named> {
    let mut out = Vec::new();
    for table in tables.iter().filter(|t| t.kind == Kind::Rooms) {
        let numbers = column(table, &["NUMBER", "NO.", "№"], ru::ROOM_NUMBER).or_else(|| table.columns.iter().position(|c| upper(c).trim() == "NO")).or_else(|| column(table, &[], ru::ROOM)).unwrap_or(0);
        let Some(names) = column(table, &["NAME", "DESCRIPTION"], ru::ROOM_NAME).or_else(|| (table.columns.len() > 1).then_some(1)).filter(|n| *n != numbers) else { continue };
        let areas = column(table, &["AREA", "M2", "M²", "SQ"], ru::AREA);
        for row in &table.rows {
            let cell = |k: usize| row.get(k).map_or("", |t| t.trim());
            let (number_of, name) = (cell(numbers), cell(names));
            // Totals and headings have no number.
            if number_of.chars().any(|c| c.is_ascii_digit()) && number_of.chars().count() <= 8 && name.chars().any(char::is_alphabetic) {
                let area_m2 = areas.and_then(|k| number(cell(k)));
                out.push(Named { number: number_of.to_owned(), name: name.to_owned(), area_m2 });
            }
        }
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::Extents;

    fn table(kind: Kind, columns: &[&str], rows: &[&[&str]]) -> Table {
        let own = |list: &[&str]| list.iter().map(|&s| s.to_owned()).collect::<Vec<_>>();
        Table { title: String::new(), kind, sheet: None, area_mm: Extents { min_mm: [0.0; 2], max_mm: [1.0; 2] }, columns: own(columns), rows: rows.iter().map(|r| own(r)).collect() }
    }

    #[test]
    fn sizes_of_openings_are_found_in_any_column() {
        let size = |list: &[Listed], key: &str, drawn: f64| list.iter().find(|l| l.key == key).and_then(|l| l.size).and_then(|s| s.at(drawn));
        let by_name = openings(&[table(
            Kind::Openings,
            &["No", "Model", "Description", "Qty", "Remarks"],
            &[&["", "", "Windows", "", ""], &["W-1", "EN 14351-1", "Casement 1400x1500", "4", ""], &["1", "", "Door 900x2100", "2", ""], &["W-3, W-3a", "", "Window 1500x600(h)", "1", ""]],
        )]);
        assert_eq!(by_name.iter().map(|l| l.key.as_str()).collect::<Vec<_>>(), ["W1", "1", "W3", "W3A"]);
        assert_eq!((size(&by_name, "W1", 1400.0), size(&by_name, "1", 900.0)), (Some((1400.0, 1500.0)), Some((900.0, 2100.0))));
        assert_eq!((size(&by_name, "W3A", 1500.0), by_name[0].name.as_str()), (Some((1500.0, 600.0)), "Casement 1400x1500, EN 14351-1"));
        let by_sides = openings(&[table(Kind::Other, &["Mark", "Opening, mm / W", "Opening, mm / H"], &[&["D-1", "910", "2 070"], &["P-1", "100", "200"]])]);
        assert_eq!((by_sides.len(), size(&by_sides, "D1", 900.0)), (1, Some((910.0, 2070.0))));
        let named = openings(&[table(Kind::Openings, &["Type Mark", "Width", "Height"], &[&["D-2", "0.9", "2.1"]])]);
        assert_eq!(size(&named, "D2", 900.0), Some((900.0, 2100.0)));
    }

    #[test]
    fn rooms_are_listed_by_their_numbers() {
        let list = rooms(&[table(Kind::Rooms, &["Number", "Name", "Area, m2", "Level"], &[&["1", "Kitchen", "12.45", ""], &["2a", "Corridor", "8.1", ""], &["", "Total:", "20.55", ""]])]);
        let told: Vec<_> = list.iter().map(|r| (r.number.as_str(), r.name.as_str(), r.area_m2)).collect();
        assert_eq!(told, [("1", "Kitchen", Some(12.45)), ("2a", "Corridor", Some(8.1))]);
    }
}
