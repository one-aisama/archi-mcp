//! The title block of a Russian sheet: the stage, the sheet and the number of sheets stand in it side by side, the other
//! graphs are known by their places beside them (GOST R 21.101, forms 3–6; form 1 of GOST 2.104 for the scale). Title blocks
//! elsewhere have no common form: their words are read as texts.

use super::grid::{Cell, Grid};
use super::read::words_in;
use super::{Person, Stamp};
use crate::Extents;
use crate::cyrillic::{stamp as ru, upper};
use crate::scene::Note;

/// Widths of the graphs in millimetres of paper: the stage, the graphs to the left of it, the whole left part.
const STAGE: f64 = 15.0;
const NAME: f64 = 70.0;
const LEFT: f64 = 65.0;
/// No part of the stamp is so high.
const HIGHEST: f64 = 60.0;

fn plain(text: &str) -> String {
    upper(text).split_whitespace().collect::<Vec<_>>().join(" ")
}

/// Every stamp among the notes, with the cells that belong to it left out of the rest.
pub fn stamps(grid: &Grid, notes: &[&Note]) -> Vec<Stamp> {
    let mut out: Vec<Stamp> = Vec::new();
    let called = |note: &&&Note, words: &[&str]| words.contains(&plain(&note.item.text).trim_end_matches('.'));
    for note in notes.iter().filter(|n| called(n, ru::STAGE)) {
        if let Some(stamp) = stamp(grid, notes, note) {
            let same = |s: &Stamp| s.area_mm.has(note.frame.middle);
            if !out.iter().any(same) {
                out.push(stamp);
            }
        }
    }
    out
}

fn stamp(grid: &Grid, notes: &[&Note], note: &Note) -> Option<Stamp> {
    let height = note.height_mm;
    let aside = height * 0.5;
    let cell = |p: [f64; 2]| grid.cell(p, height);
    let right = |c: &Cell| cell([c.max[0] + aside, c.middle()[1]]);
    let below = |c: &Cell| cell([c.min[0] + aside, c.min[1] - aside]);
    let above = |c: &Cell| cell([c.min[0] + aside, c.max[1] + aside]);
    let text = |c: Option<Cell>| c.map(|c| words_in(&c, notes)).filter(|t| !t.is_empty());

    let stage = cell(note.frame.middle)?;
    // The sheet of the changes stands in the same stamp, but not beside the stage.
    let heads: Vec<Cell> = std::iter::successors(Some(stage), right).take(3).collect();
    let mut out = Stamp::default();
    let mut last = stage;
    // Under the name may stand its translation: the value is one row lower.
    let translated = |c: &Cell| ["STAGE", "SHEET", "SHEETS", "SCALE"].iter().chain(ru::TRANSLATED).any(|w| *w == plain(&words_in(c, notes)));
    let value_of = |head: &Cell| below(head).and_then(|c| if translated(&c) { below(&c) } else { Some(c) });
    for head in &heads {
        let value = || text(value_of(head));
        let name = plain(&words_in(head, notes));
        match name.trim_end_matches('.') {
            n if ru::STAGE.contains(&n) => out.stage = value(),
            n if ru::SHEET.contains(&n) => out.number = value(),
            n if ru::SHEETS.contains(&n) => out.count = value(),
            n if ru::SCALE.contains(&n) => out.scale = value(),
            n if ru::MASS.contains(&n) => {}
            _ => break,
        }
        last = *head;
    }
    // A column of a table with such a name has no sheet beside it.
    if heads.len() < 2 || last == stage {
        return None;
    }
    let mm = stage.width() / STAGE;
    let values = value_of(&stage)?;
    // Below the values: who has issued the drawing; to the left of it what is on the sheet, higher the building.
    let organisation = below(&values).filter(|c| c.min[1] > stage.max[1] - HIGHEST * mm);
    let beside = |y: f64| cell([stage.min[0] - aside, y]).filter(|c| c.width() > 1.5 * stage.width() && c.min[0] > stage.min[0] - (NAME + 10.0) * mm);
    let building = beside(stage.max[1] - aside);
    let images = organisation.and_then(|o| beside(o.min[1] + aside)).filter(|c| Some(*c) != building);
    let object = above(&stage).filter(|c| c.max[1] < stage.min[1] + HIGHEST * mm);
    // What stands on the stamp may be a table of its own.
    let as_wide = |c: &Cell, o: &Cell| (c.min[0] - o.min[0]).abs() < aside && (c.max[0] - o.max[0]).abs() < aside;
    let code = object.and_then(|o| above(&o).filter(|c| c.max[1] < stage.min[1] + HIGHEST * mm && as_wide(c, &o)));
    (out.organisation, out.building, out.images) = (text(organisation), text(building), text(images));
    // With one graph over the stage it is the code: `12-24-AR`.
    let is_code = |t: &str| t.chars().any(|c| c.is_ascii_digit()) && t.contains(['-', '/', '.']) && t.split_whitespace().count() <= 3;
    match (text(code), text(object)) {
        (None, Some(only)) if is_code(&only) => out.code = Some(only),
        (code, object) => (out.code, out.object) = (code, object),
    }

    let bottom = organisation.unwrap_or(values).min[1];
    let top = [Some(stage), object, code].into_iter().flatten().map(|c| c.max[1]).fold(stage.max[1], f64::max);
    let left = building.map_or(stage.min[0], |c| c.min[0]);
    let area = Extents { min_mm: [left - LEFT * mm * 1.02, bottom], max_mm: [last.max[0], top] };
    out.people = people(grid, notes, &area, left, height);
    // The left part is as wide as its own cells say.
    let signed: Vec<Cell> = notes.iter().filter(|n| area.has(n.frame.middle) && n.frame.middle[0] < left).filter_map(|n| cell(n.frame.middle)).collect();
    let start = signed.iter().map(|c| c.min[0]).filter(|x| *x > area.min_mm[0] - mm * 5.0).fold(left, f64::min);
    let lowest = signed.iter().map(|c| c.min[1]).fold(bottom, f64::min);
    out.area_mm = Extents { min_mm: [start, lowest.max(bottom - HIGHEST * mm)], ..area }.rounded();
    if out.scale.is_none() {
        out.scale = out.images.as_deref().and_then(scale);
    }
    Some(out)
}

/// `1:100` in the words about what is on the sheet, if it is the only one.
pub(crate) fn scale(text: &str) -> Option<String> {
    let chars: Vec<char> = text.chars().collect();
    let mut found = Vec::new();
    for (i, _) in chars.iter().enumerate().filter(|(_, c)| **c == ':') {
        let before = chars[..i].iter().rev().skip_while(|c| **c == ' ').take_while(|c| c.is_ascii_digit()).count();
        let after: String = chars[i + 1..].iter().skip_while(|c| **c == ' ').take_while(|c| c.is_ascii_digit()).collect();
        let one = chars[..i].iter().rev().find(|c| **c != ' ') == Some(&'1');
        if before == 1 && one && !after.is_empty() {
            found.push(format!("1:{after}"));
        }
    }
    found.dedup();
    if let [only] = found.as_slice() { Some(only.clone()) } else { None }
}

/// The rows with signatures: the role, the name in the next cell, the date in the last one.
fn people(grid: &Grid, notes: &[&Note], area: &Extents, left: f64, height: f64) -> Vec<Person> {
    let aside = height * 0.5;
    let mut out: Vec<(f64, Person)> = Vec::new();
    for note in notes.iter().filter(|n| area.has(n.frame.middle) && n.frame.middle[0] < left) {
        let role = plain(&note.item.text);
        if !ru::ROLES.iter().any(|r| role.starts_with(r)) {
            continue;
        }
        let Some(first) = grid.cell(note.frame.middle, height) else { continue };
        let row: Vec<Cell> = std::iter::successors(Some(first), |c| grid.cell([c.max[0] + aside, c.middle()[1]], height)).skip(1).take(4).take_while(|c| c.max[0] <= left + aside).collect();
        let words = |c: &Cell| Some(words_in(c, notes)).filter(|t| !t.is_empty());
        let name = row.first().and_then(words);
        let date = row.iter().skip(1).rev().find_map(words).filter(|t| t.chars().any(|c| c.is_ascii_digit()));
        out.push((first.middle()[1], Person { role: note.item.text.clone(), name, date }));
    }
    out.sort_by(|a, b| b.0.total_cmp(&a.0));
    out.into_iter().map(|p| p.1).collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_scale_is_told_when_there_is_one() {
        assert_eq!(scale("Level 1 plan. 1:100").as_deref(), Some("1:100"));
        assert_eq!(scale("Section 1-1 (1 : 50)").as_deref(), Some("1:50"));
        for other in ["Plan 1:100, detail 1:10", "Plan at 0.000", "11:20", "Ratio 2:1"] {
            assert_eq!(scale(other), None, "{other}");
        }
    }
}
