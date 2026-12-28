//! The number, the name and the area of a room in the words that stand in it.

use std::collections::BTreeMap;

use crate::cyrillic::{self, latin_all, upper};
use crate::scene::Note;

/// Beginnings of the names of rooms.
const ROOMS: &[&str] = &[
    "KITCHEN", "BEDROOM", "LIVING", "BATH", "CORRIDOR", "HALL", "LOBBY", "ENTRANCE", "FOYER", "VESTIBULE", "TOILET", "WC", "SHOWER", "LAUNDRY", "UTILITY", "PANTRY", "CLOSET", "WARDROBE", "DRESSING", "STORE", "STORAGE", "OFFICE",
    "STUDY", "DINING", "LOUNGE", "GARAGE", "BALCONY", "TERRACE", "STAIR", "LANDING", "PLANT ROOM", "BOILER", "MECHANICAL", "ELECTRICAL", "SERVER", "MEETING", "RECEPTION", "LIBRARY", "GYM", "SAUNA", "WORKSHOP", "ATTIC", "BASEMENT", "ROOM",
];
/// Things that are called by the room they stand in.
const THINGS: &[&str] = &["DOOR", "WINDOW", "WALL", "SLAB", "CABINET", "SINK", "TAP", "SOCKET", "SWITCH", "LIGHT", "PLAN", "ELEVATION", "SECTION", "SCHEDULE", "FINISH", "FLOOR", "CEILING", "UNIT", "RAIL", "TILE", "HEATER", "EXIT"];

fn is_room(word: &str) -> bool {
    ROOMS.iter().chain(cyrillic::ROOMS).any(|r| word.starts_with(r))
}

fn is_thing(word: &str) -> bool {
    THINGS.iter().chain(cyrillic::THINGS).any(|t| word.starts_with(t))
}

/// A name with a number or an area right under it, by their places in the list of notes.
#[derive(Debug, PartialEq)]
pub struct Tag {
    pub name: usize,
    pub number: Option<usize>,
    pub area: Option<usize>,
}

/// `LIVING ROOM` over `101` over `150 SF`: any words are a name of a room when its number or its area stands under them.
pub fn tags(notes: &[&Note]) -> Vec<Tag> {
    let mut order: Vec<usize> = (0..notes.len()).collect();
    order.sort_by(|&a, &b| notes[a].frame.middle[0].total_cmp(&notes[b].frame.middle[0]));
    let under = |top: usize, fits: &dyn Fn(&str) -> bool| {
        let (frame, height) = (notes[top].frame, notes[top].height_mm);
        // The words may be turned with the plan: across and down are those of the reader.
        let down = |i: usize| {
            let d = [0, 1].map(|k| notes[i].frame.middle[k] - frame.middle[k]);
            (d[0] * frame.along[0] + d[1] * frame.along[1], d[0] * frame.along[1] - d[1] * frame.along[0])
        };
        let far = 4.0 * height;
        let from = order.partition_point(|&i| notes[i].frame.middle[0] < frame.middle[0] - far);
        let near = order[from..].iter().copied().take_while(|&i| notes[i].frame.middle[0] <= frame.middle[0] + far);
        let fit = near.filter(|&i| {
            let (aside, down) = down(i);
            aside.abs() < 1.5 * height && down > 0.8 * height && down < 3.5 * height && fits(notes[i].item.text.trim())
        });
        fit.min_by(|&a, &b| down(a).1.total_cmp(&down(b).1))
    };
    let mut out = Vec::new();
    for (name, note) in notes.iter().enumerate() {
        let text = note.item.text.trim();
        let words = upper(text);
        let is_name = text.chars().filter(|c| c.is_alphabetic()).count() >= 3 && !is_tagged(text) && !line(text).unit && !words.split_whitespace().any(is_thing);
        if !is_name {
            continue;
        }
        let number = under(name, &is_tagged);
        let area = under(number.unwrap_or(name), &|t| line(t).unit);
        if number.is_some() || area.is_some() {
            out.push(Tag { name, number, area });
        }
    }
    // Words that are no known name of a room are one when the whole plan is written so.
    let style = |t: &Tag| (notes[t.name].item.layer.as_str(), (notes[t.name].height_mm * 10.0).round() as i64);
    let styles: Vec<(&str, i64)> = out.iter().map(style).collect();
    let mut kept = styles.iter().map(|s| styles.iter().filter(|o| *o == s).count() >= ALIKE);
    out.retain(|t| kept.next() == Some(true) || line(notes[t.name].item.text.trim()).name.is_some());
    out
}

/// `Store room` over `for the kitchen`: a name that goes on in the next line, by the places of both in the list.
pub fn continued(notes: &[&Note]) -> BTreeMap<usize, usize> {
    let lower = |n: &Note| n.item.text.trim().chars().next().is_some_and(char::is_lowercase) && n.item.text.chars().filter(|c| c.is_alphabetic()).count() >= 3 && !line(&n.item.text).unit;
    let lowers: Vec<usize> = (0..notes.len()).filter(|&i| lower(notes[i])).collect();
    let mut out = BTreeMap::new();
    for (top, note) in notes.iter().enumerate().filter(|(_, n)| line(&n.item.text).name.is_some()) {
        let (frame, height) = (note.frame, note.height_mm);
        let is_next = |&&i: &&usize| {
            let (next, d) = (notes[i], [0, 1].map(|k| notes[i].frame.middle[k] - frame.middle[k]));
            let (aside, down) = (d[0] * frame.along[0] + d[1] * frame.along[1], d[0] * frame.along[1] - d[1] * frame.along[0]);
            let alike = next.item.layer == note.item.layer && (next.height_mm / height - 1.0).abs() < 0.1;
            // One under another by their middles or by their left ends.
            i != top && alike && down > 0.8 * height && down < 2.2 * height && aside.abs() <= (frame.width_mm - next.frame.width_mm).abs() / 2.0 + height
        };
        if let Some(&next) = lowers.iter().find(is_next) {
            out.insert(top, next);
        }
    }
    out
}

/// So many tags written alike show how the plan names its rooms.
const ALIKE: usize = 3;

/// `101`, `12a`, `S1`, `K101`.
fn is_tagged(text: &str) -> bool {
    let rest = text.trim_start_matches(char::is_alphabetic);
    let digits = rest.chars().take_while(char::is_ascii_digit).count();
    let tail: Vec<char> = rest.chars().skip(digits).collect();
    text.chars().count() - rest.chars().count() <= 2 && (1..=3).contains(&digits) && tail.len() <= 1 && tail.iter().all(|c| c.is_alphabetic())
}

#[derive(Debug, Default, PartialEq)]
pub struct Said {
    pub number: Option<String>,
    pub name: Option<String>,
    pub area_m2: Option<f64>,
    /// The area is written with its unit.
    pub unit: bool,
}

pub fn read(note: &Note) -> Said {
    if note.lines.is_empty() { line(&note.item.text) } else { lines(note.lines.iter().map(String::as_str)) }
}

/// A name may go on in the next line, the area and the number stand in their own.
pub(crate) fn lines<'a>(texts: impl Iterator<Item = &'a str>) -> Said {
    let mut out = Said::default();
    for text in texts {
        let said = line(text);
        out.number = out.number.or(said.number);
        out.name = out.name.or(said.name);
        if said.area_m2.is_some() && out.area_m2.is_none() {
            (out.area_m2, out.unit) = (said.area_m2, said.unit);
        }
    }
    out
}

/// `12`, `3a`, `1.05`, `2-14`.
fn is_number(text: &str) -> bool {
    let body = text.trim_end_matches('.').trim_end_matches(char::is_alphabetic);
    let tail = text.trim_end_matches('.').chars().count() - body.chars().count();
    let parts: Vec<&str> = body.split(['.', '-']).collect();
    let digits = |p: &&str| !p.is_empty() && p.len() <= 3 && p.bytes().all(|b| b.is_ascii_digit());
    tail <= 1 && parts.len() <= 2 && parts.iter().all(digits) && !(parts.len() == 1 && parts[0].starts_with('0'))
}

pub fn is_decimal(text: &str) -> bool {
    decimal(text.trim()).is_some()
}

/// A number with a comma or a point: `12,45`.
fn decimal(text: &str) -> Option<f64> {
    let (whole, part) = text.split_once([',', '.'])?;
    let digits = |p: &str, most: usize| !p.is_empty() && p.len() <= most && p.bytes().all(|b| b.is_ascii_digit());
    (digits(whole, 4) && digits(part, 2)).then(|| format!("{whole}.{part}").parse().ok()).flatten()
}

pub(crate) fn line(text: &str) -> Said {
    let mut out = Said::default();
    let text = text.trim();
    if text.is_empty() || text.chars().count() > 60 {
        return out;
    }
    let folded = upper(text);
    // The area: `S = 12.45 m2`, `12.45 sq.m`, `12.45`.
    let mut words: Vec<&str> = text.split_whitespace().collect();
    // Square feet are told as they are and counted in square metres.
    let feet = folded.ends_with("SF") || folded.ends_with("SQ FT");
    let is_unit = |w: &str| {
        let w = upper(w);
        let w = w.trim_matches(|c| matches!(c, '(' | ')' | '.' | ','));
        matches!(w, "M2" | "M²" | "SQM" | "SQ.M" | "SM" | "SF" | "SQ" | "FT") || cyrillic::SQUARE_METRES.contains(&w)
    };
    let unit = words.iter().any(|w| is_unit(w)) || ["M2", "M²", "SQM", "SQ.M"].iter().chain(cyrillic::AFTER_AREA).any(|u| folded.trim_end_matches('.').ends_with(u));
    let bare = |w: &str| {
        let w = w.trim_start_matches(['S', '=', '(']).trim_end_matches(')');
        let w = ["m2", "m²", "M2", "M²", "sqm", "sq.m.", "sq.m", "SF", "sf"].iter().chain(cyrillic::AREA_ENDINGS).find_map(|u| w.strip_suffix(u)).unwrap_or(w);
        let whole = || w.parse::<u32>().ok().filter(|_| unit).map(f64::from);
        decimal(w).or_else(whole).map(|v| if feet { (v * 9.2903).round() / 100.0 } else { v })
    };
    if let Some(at) = words.iter().rposition(|w| bare(w).is_some()) {
        let alone = words.iter().enumerate().all(|(i, w)| i == at || is_unit(w) || matches!(upper(w).as_str(), "S" | "A" | "=" | "S=" | "A=" | "AREA" | "AREA:" | "M.") || cyrillic::AREA_PARTS.contains(&upper(w).as_str()));
        // Under a name or after it, not a level and not a number of a room.
        if unit || alone || at + 1 == words.len() && words.len() > 1 {
            (out.area_m2, out.unit) = (bare(words[at]), unit);
            // `1.05` may be a number too.
            out.number = Some(text.to_owned()).filter(|t| !unit && words.len() == 1 && is_number(t));
            words.truncate(at);
            while words.last().is_some_and(|w| matches!(upper(w).as_str(), "S" | "=" | "S=" | "A=" | "-" | "–" | "AREA" | "AREA:" | cyrillic::AREA)) {
                words.pop();
            }
        }
    }
    if words.first().is_some_and(|w| is_number(w)) {
        out.number = words.first().map(|w| w.trim_end_matches('.').to_owned());
        words.remove(0);
        while words.first().is_some_and(|w| matches!(*w, "-" | "–" | ".")) {
            words.remove(0);
        }
    }
    let name = words.join(" ");
    let folded = upper(&name);
    let parts: Vec<&str> = folded.split_whitespace().collect();
    // `Master bedroom`, `Guest WC`; in Russian the ending of the first word tells that it is such a name and not the plan of a room.
    let english = (2..=3).contains(&parts.len()) && parts.iter().all(|w| w.is_ascii() && w.len() > 1 && w.bytes().all(|b| b.is_ascii_alphabetic())) && parts.last().is_some_and(|w| is_room(w));
    let described = english || parts.len() > 1 && parts[0].ends_with(cyrillic::WHICH) && is_room(parts[1]);
    let named = parts.first().is_some_and(|w| is_room(w)) || described || cyrillic::ROOM_PHRASES.iter().any(|p| folded.starts_with(p));
    if named && parts.len() <= 6 && !parts.iter().any(|w| is_thing(w)) {
        out.name = Some(name);
    } else if !words.is_empty() {
        // A number before other words counts something else.
        out.number = None;
        if !out.unit {
            out.area_m2 = None;
        }
    }
    out
}

/// `03` and `3`, `2A` and `2a` are the same.
pub fn same_number(a: &str, b: &str) -> bool {
    order(a) == order(b)
}

/// Numbers in their natural order: 2 before 10, 2a after 2.
pub fn order(number: &str) -> Vec<(u32, String)> {
    let folded = latin_all(&upper(number.trim()));
    let parts = folded.split([',', '.', '-', ' ', '/']).filter(|p| !p.is_empty());
    parts
        .map(|p| {
            let digits: String = p.chars().take_while(char::is_ascii_digit).collect();
            (digits.parse().unwrap_or(u32::MAX), p[digits.len()..].to_owned())
        })
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn said(number: Option<&str>, name: Option<&str>, area_m2: Option<f64>, unit: bool) -> Said {
        Said { number: number.map(str::to_owned), name: name.map(str::to_owned), area_m2, unit }
    }

    #[test]
    fn words_in_a_room() {
        for (text, expected) in [
            ("Kitchen", said(None, Some("Kitchen"), None, false)),
            ("1 Kitchen-living", said(Some("1"), Some("Kitchen-living"), None, false)),
            ("Master bedroom", said(None, Some("Master bedroom"), None, false)),
            ("WC", said(None, Some("WC"), None, false)),
            ("Kitchen 12.45", said(None, Some("Kitchen"), Some(12.45), false)),
            ("Kitchen S=12.45 m2", said(None, Some("Kitchen"), Some(12.45), true)),
            ("Bedroom area 14.2 m²", said(None, Some("Bedroom"), Some(14.2), true)),
            ("12.5 m²", said(None, None, Some(12.5), true)),
            ("12.45m2", said(None, None, Some(12.45), true)),
            ("12,45", said(None, None, Some(12.45), false)),
            ("20 sqm", said(None, None, Some(20.0), true)),
            ("150 SF", said(None, None, Some(13.94), true)),
            ("3a", said(Some("3a"), None, None, false)),
            ("12", said(Some("12"), None, None, false)),
        ] {
            assert_eq!(line(text), expected, "{text}");
        }
        assert_eq!(line("1.05"), said(Some("1.05"), None, Some(1.05), false), "a number of a room or an area");
        for other in ["Kitchen plan", "Balcony door", "Cabinet", "3600", "W-1", "+3.300", "2 windows", "Shower cabinet", "h=2.50", "h = 2.50"] {
            assert_eq!(line(other), Said::default(), "{other}");
        }
        assert_eq!(lines(["1", "Bedroom", "14.2 m2"].into_iter()), said(Some("1"), Some("Bedroom"), Some(14.2), true));
    }

    #[test]
    fn a_number_or_an_area_under_words_makes_them_a_name() {
        let note = |x: f64, y: f64, text: &str| {
            let frame = crate::art::Frame { middle: [x, y], along: [1.0, 0.0], width_mm: 500.0, height_mm: 250.0 };
            Note { item: crate::TextItem { at_mm: [x, y], layer: String::new(), text: text.to_owned() }, height_mm: 250.0, frame, lines: Vec::new() }
        };
        let notes = [note(0.0, 1000.0, "Workshop"), note(150.0, 500.0, "101"), note(100.0, 0.0, "12.5 m²"), note(9000.0, 0.0, "101A"), note(9000.0, 500.0, "2 windows"), note(5000.0, 0.0, "Cabinet"), note(5000.0, -500.0, "20 m2"), note(-5000.0, 0.0, "LOBBY"), note(-5000.0, -500.0, "150 SF")];
        let all: Vec<&Note> = notes.iter().collect();
        assert_eq!(tags(&all).iter().map(|t| (t.name, t.number, t.area)).collect::<Vec<_>>(), [(0, Some(1), Some(2)), (7, None, Some(8))], "one thing over a number may be anything");
        let more = [note(-9000.0, 0.0, "GREAT SPACE"), note(-9000.0, -500.0, "102"), note(-13000.0, 0.0, "DEN"), note(-13000.0, -500.0, "103")];
        let all: Vec<&Note> = notes.iter().chain(&more).collect();
        assert_eq!(tags(&all).iter().map(|t| t.name).collect::<Vec<_>>(), [0, 7, 9, 11], "the whole plan is written so");
    }

    #[test]
    fn numbers_go_in_their_order() {
        let mut numbers = ["10", "2a", "2", "1.10", "1.2"];
        numbers.sort_by_key(|n| order(n));
        assert_eq!(numbers, ["1.2", "1.10", "2", "2a", "10"]);
        assert!(same_number("03", "3") && same_number("2A", "2a") && !same_number("2", "2a"));
    }
}
