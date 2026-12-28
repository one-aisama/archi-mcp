//! Rooms of a plan: places closed by walls, with the number, the name and the area that are written in them or in the list
//! of rooms.

mod passages;
mod space;
pub(crate) mod words;

use std::collections::{BTreeMap, BTreeSet};

use serde::Serialize;

use crate::scene::{Area, Note};
use crate::tables::Named;
use crate::walls::{Doubt, Wall};
use crate::{Extents, from_the_left, round};

pub use space::{Bar, Space};

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Room {
    pub id: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub number: Option<String>,
    /// Several names when nothing parts them.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub name: Option<String>,
    /// Between the walls as they are drawn; missing when they do not close around the words.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub area_m2: Option<f64>,
    /// As it is written on the plan or in the list of rooms.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub written_m2: Option<f64>,
    /// A place well inside it, or the place of its name.
    pub at_mm: [f64; 2],
    /// Corners by the faces of the walls, anticlockwise.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub outline_mm: Vec<[f64; 2]>,
    /// Windows and doors in its walls.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub openings: Vec<String>,
}

/// A closed place without a name is a room when it is not smaller; a shaft and a niche are.
const LEAST_M2: f64 = 1.0;
const LEAST_MM: f64 = 600.0;
const NICHE_MM: f64 = 100.0;
/// The finish of the walls takes less of the area.
const FINISH: f64 = 0.05;
const FINISH_M2: f64 = 0.3;
/// A number without a unit is the area when it is so close to what is drawn.
const AREA: f64 = 0.15;
/// Partitions between rooms that were read as one take not more.
const PARTED: f64 = 0.1;

/// Walls of the reading.
pub fn bars(walls: &[Wall]) -> Vec<Bar> {
    walls.iter().map(|w| Bar { a: w.point(w.start), b: w.point(w.end), half: w.thickness() / 2.0 }).collect()
}

/// A place without its name and number.
fn room(space: &Space) -> Room {
    let (_, at) = space.square();
    let outline_mm = space.outline().into_iter().map(|p| p.map(round)).collect();
    Room { id: String::new(), number: None, name: None, area_m2: Some(round(space.area_m2())), written_m2: None, at_mm: at.map(round), outline_mm, openings: Vec::new() }
}

fn is_spacious(space: &Space) -> bool {
    space.area_m2() >= LEAST_M2 && space.square().0 >= LEAST_MM
}

/// What is written in a room.
#[derive(Default)]
struct Written {
    numbers: Vec<String>,
    names: Vec<String>,
    /// With a unit, and without.
    areas: Vec<f64>,
    bare: Vec<f64>,
}

/// The spacious before the others, and from the left within each part.
fn by_place(spaces: &[&Space]) -> Vec<usize> {
    let (large, small): (Vec<usize>, Vec<usize>) = (0..spaces.len()).partition(|&i| is_spacious(spaces[i]));
    let sorted = |part: &[usize]| {
        let corners: Vec<[f64; 2]> = part.iter().map(|&i| spaces[i].extents().min_mm).collect();
        from_the_left(&corners).into_iter().map(|k| part[k]).collect::<Vec<usize>>()
    };
    [sorted(&large), sorted(&small)].concat()
}

/// An area stands no further under the name of its room than so many heights of the letters.
const UNDER: f64 = 6.0;

/// What names rooms or tells their areas, one label for a room.
fn labels(notes: &[&Note], tags: &[words::Tag], continued: &BTreeMap<usize, usize>) -> Vec<passages::Label> {
    let is_next = |n: usize| continued.values().any(|&next| next == n);
    let mut out: Vec<(passages::Label, f64)> = Vec::new();
    let mut areas: Vec<(&Note, f64, bool)> = Vec::new();
    for (n, note) in notes.iter().enumerate() {
        let said = words::read(note);
        if (said.name.is_some() || tags.iter().any(|t| t.name == n)) && !is_next(n) {
            out.push((passages::Label { at: note.frame.middle, area_m2: said.area_m2 }, note.height_mm));
        } else if let Some(area) = said.area_m2 {
            areas.push((note, area, said.unit));
        }
    }
    let names = out.len();
    for (note, area, unit) in areas {
        let away = |l: &passages::Label| (l.at[0] - note.frame.middle[0]).hypot(l.at[1] - note.frame.middle[1]);
        let nearest = out[..names].iter_mut().filter(|(l, height)| away(l) <= UNDER * height).min_by(|a, b| away(&a.0).total_cmp(&away(&b.0)));
        match nearest {
            Some((label, _)) if label.area_m2.is_none() => label.area_m2 = Some(area),
            None if unit => out.push((passages::Label { at: note.frame.middle, area_m2: Some(area) }, note.height_mm)),
            _ => {}
        }
    }
    out.into_iter().map(|l| l.0).collect()
}

/// `columns` stand in the rooms or between the ends of the walls, and so do the hatched `bodies` that became no walls.
/// `notes` are those outside tables; `ringed` tells that a number stands in a circle and is not a mark of an opening.
/// `opening` is the name of an opening by the wall and the gap.
pub fn find((walls, columns, bodies): (&[Wall], &[Bar], &[Area]), notes: &[&Note], listed: &[Named], ringed: &dyn Fn(&Note) -> bool, opening: &dyn Fn(usize, usize) -> String, doubts: &mut Vec<Doubt>) -> Vec<Room> {
    let solids: Vec<&[Vec<[f64; 2]>]> = bodies.iter().map(|b| b.loops.as_slice()).collect();
    let bars: Vec<Bar> = bars(walls).into_iter().chain(columns.iter().copied()).collect();
    let tags = words::tags(notes);
    let continued = words::continued(notes);
    let (spaces, borders) = passages::part((&bars, walls.len()), &solids, space::find(&bars, &solids), &labels(notes, &tags, &continued));
    doubts.extend(borders.into_iter().map(|at| Doubt::new(at, "", "neither a wall nor a door was read between the rooms here: the border goes straight from the end of a wall to the next one and is checked against the written areas where there are any")));
    let boxes: Vec<Extents> = spaces.iter().map(Space::extents).collect();
    let place = |p: [f64; 2]| (0..spaces.len()).find(|&i| boxes[i].has(p) && spaces[i].has(p));
    let known = |number: &str| listed.iter().any(|r| words::same_number(&r.number, number));
    let mut written: BTreeMap<usize, Written> = BTreeMap::new();
    let mut outside: Vec<(&Note, Room)> = Vec::new();
    let named: BTreeMap<usize, &words::Tag> = tags.iter().map(|t| (t.name, t)).collect();
    let numbered: BTreeSet<usize> = tags.iter().filter_map(|t| t.number).collect();
    for (n, note) in notes.iter().copied().enumerate() {
        let said = words::read(note);
        let tag = named.get(&n);
        let text = |note: &Note| note.item.text.trim().to_owned();
        let name = said.name.clone().or_else(|| tag.map(|_| text(note))).filter(|_| !continued.values().any(|&next| next == n));
        let name = name.map(|name| continued.get(&n).map_or(name.clone(), |&next| format!("{name} {}", text(notes[next]))));
        let Some(at) = place(note.frame.middle) else {
            // The words right under a name are all that is known of a room whose walls do not close.
            if let Some(name) = name {
                let number = said.number.or_else(|| Some(text(notes[tag?.number?])));
                let written_m2 = said.area_m2.or_else(|| words::read(notes[tag?.area?]).area_m2);
                outside.push((note, Room { id: String::new(), number, name: Some(name), area_m2: None, written_m2, at_mm: note.frame.middle.map(round), outline_mm: Vec::new(), openings: Vec::new() }));
            }
            continue;
        };
        let here = written.entry(at).or_default();
        // A number by itself may be anything until a name over it, a circle or the list of rooms says that it is the number of a room.
        let own = |number: &String| said.name.is_some() || ringed(note) || known(number) && !is_flat(note, notes);
        here.numbers.extend(if numbered.contains(&n) { Some(text(note)) } else { said.number.clone().filter(own) });
        here.names.extend(name);
        if said.unit { here.areas.extend(said.area_m2) } else { here.bare.extend(said.area_m2) }
    }

    let mut rooms: Vec<(usize, Room)> = Vec::new();
    let mut small: Vec<[f64; 2]> = Vec::new();
    // Where the areas do not agree, by the space.
    let mut differ: Vec<(usize, String)> = Vec::new();
    for (i, space) in spaces.iter().enumerate() {
        let mut said = written.remove(&i).unwrap_or_default();
        let area = space.area_m2();
        said.names.dedup();
        said.numbers.dedup();
        let near = |v: &&f64| (*v - area).abs() <= area * AREA;
        // Several areas are those of several rooms: what parts them stands on layers that were not named.
        let parted = said.areas.len() > 1;
        let own = if parted {
            Some(said.areas.iter().sum::<f64>()).filter(|sum| (sum - area).abs() <= area * PARTED).map(round)
        } else {
            said.areas.iter().chain(said.bare.iter().filter(near)).min_by(|a, b| (*a - area).abs().total_cmp(&(*b - area).abs())).copied()
        };
        let row = said.numbers.first().filter(|_| said.numbers.len() == 1).and_then(|n| row_of(listed, n, own.unwrap_or(area)));
        let written_m2 = own.or(row.and_then(|r| r.area_m2));
        let names = if said.names.is_empty() { row.map(|r| r.name.clone()).into_iter().collect() } else { said.names };
        let (side, at) = space.square();
        if names.is_empty() && said.numbers.is_empty() && written_m2.is_none() && !is_spacious(space) {
            // Slivers in slanted corners are nothing at all.
            small.extend((side >= NICHE_MM).then_some(at));
            continue;
        }
        if parted {
            doubts.push(Doubt::new(at, "", "several areas are written in one closed place: the partitions between the rooms seem to be on other layers, name them in wall_layers too"));
        } else if names.len() > 1 {
            doubts.push(Doubt::new(at, "", format!("several rooms are written in one closed place: {}; the drawing has no walls between them", names.join(", "))));
        }
        if let Some(told) = written_m2.filter(|v| (v - area).abs() > (area * FINISH).max(FINISH_M2) && !parted && names.len() < 2) {
            let place = if own.is_some() { "on the plan" } else { "in the room schedule" };
            differ.push((i, format!("{place} {} m², but {} m² is drawn between the walls", short(told), short(area))));
        }
        if let Some((own, row)) = own.zip(row.and_then(|r| r.area_m2)).filter(|(a, b)| (a - b).abs() >= 0.05) {
            differ.push((i, format!("{} m² on the plan, but {} m² in the room schedule", short(own), short(row))));
        }
        let room = Room { number: (!said.numbers.is_empty()).then(|| said.numbers.join(", ")), name: (!names.is_empty()).then(|| names.join(", ")), written_m2, ..room(space) };
        rooms.push((i, room));
    }
    if !small.is_empty() {
        doubts.push(Doubt::new(small[0], "", format!("closed places under {LEAST_M2} m² without words: {}; these are shafts, niches or columns, they are not counted as rooms", small.len())));
    }
    let several = outside.len() > NAMED;
    for (note, room) in outside {
        let named = room.name.as_ref().filter(|_| !several).map_or(String::new(), |n| format!(": '{n}'"));
        doubts.push(Doubt::new(note.frame.middle, &note.item.layer, format!("a room is written where the walls are not closed{named}")));
        rooms.push((usize::MAX, room));
    }

    rooms.sort_by(|(_, a), (_, b)| {
        let number = |r: &Room| r.number.as_deref().map(words::order);
        let least = |r: &Room| r.outline_mm.first().copied().unwrap_or(r.at_mm);
        // Those without a number go last.
        (number(a).is_none(), number(a)).cmp(&(number(b).is_none(), number(b))).then(least(a)[0].total_cmp(&least(b)[0])).then(least(a)[1].total_cmp(&least(b)[1]))
    });
    let index: BTreeMap<usize, usize> = rooms.iter().enumerate().map(|(n, (i, _))| (*i, n)).collect();
    let order = by_place(&spaces.iter().collect::<Vec<_>>());
    let named: Vec<usize> = order.iter().filter_map(|i| index.get(i)).copied().collect();
    let without = (0..rooms.len()).filter(|&n| rooms[n].0 == usize::MAX).collect::<Vec<_>>();
    for (k, n) in named.into_iter().chain(without).enumerate() {
        rooms[n].1.id = format!("R{}", k + 1);
    }
    let several = differ.len() > NAMED;
    for (i, what) in differ {
        let room = &rooms[index[&i]].1;
        let name = room.name.as_ref().map_or(String::new(), |n| format!(" '{n}'"));
        let what = if several { "the written area of a room differs from the one between the walls or in the room schedule: written_m2 and area_m2 in rooms".to_owned() } else { format!("room {}{name}: {what}", room.id) };
        doubts.push(Doubt::new(room.at_mm, "", what));
    }
    for (i, w) in walls.iter().enumerate() {
        for (j, gap) in w.gaps.iter().enumerate().filter(|(_, g)| !g.outer) {
            let middle = (gap.t.0 + gap.t.1) / 2.0;
            for off in [w.offs.0 - BESIDE_MM, w.offs.1 + BESIDE_MM] {
                if let Some(&n) = place(w.axis.point(middle, off)).and_then(|s| index.get(&s)) {
                    rooms[n].1.openings.push(opening(i, j));
                }
            }
        }
    }
    rooms.into_iter().map(|r| r.1).collect()
}

/// The row with this number; where several flats number their rooms alike, the one with the same area.
fn row_of<'a>(listed: &'a [Named], number: &str, area: f64) -> Option<&'a Named> {
    let mut rows = listed.iter().filter(|r| words::same_number(&r.number, number)).peekable();
    let first = *rows.peek()?;
    let rows: Vec<&Named> = rows.collect();
    if rows.iter().all(|r| r.name == first.name) {
        return Some(first);
    }
    let away = |r: &&&Named| r.area_m2.map_or(f64::MAX, |a| (a - area).abs());
    rows.iter().min_by(|a, b| away(a).total_cmp(&away(b))).filter(|r| away(r) <= area * FINISH).copied()
}

/// `2`, `48.20` and `80.55` together: the number of rooms of a flat with its two areas.
fn is_flat(note: &Note, notes: &[&Note]) -> bool {
    let near = notes.iter().filter(|n| note.frame.distance(n.frame.middle) <= 6.0 * note.height_mm);
    near.filter(|n| words::is_decimal(&n.item.text)).count() > 1
}

/// The room of an opening is looked for so far from the wall.
const BESIDE_MM: f64 = 50.0;
/// More names outside the rooms are told together.
const NAMED: usize = 5;

fn short(v: f64) -> String {
    format!("{v:.2}").trim_end_matches('0').trim_end_matches('.').to_owned()
}
