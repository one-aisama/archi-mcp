//! Heights on a section or a facade: levels by their marks, the place of the zero on the drawing, slabs under the floors.

use std::collections::BTreeSet;

use serde::Serialize;

use crate::cyrillic;
use crate::chains::Step;
use crate::scene::{Note, Scene, Segment};
use crate::walls::union;
use crate::{Extents, round};

/// A section or a facade.
#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Section {
    /// The words under or over it: `Section 1-1`.
    #[serde(skip_serializing_if = "String::is_empty")]
    pub title: String,
    /// The whole drawing along, with its marks.
    pub area_mm: Extents,
    /// From the bottom.
    pub levels: Vec<Height>,
    /// Axes that stand under it.
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub axes: Vec<Step>,
}

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Height {
    pub elevation_mm: f64,
    pub written: String,
    /// One of its marks.
    pub at_mm: [f64; 2],
    /// Where the level lies on the drawing.
    pub y_mm: f64,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub slab: Option<Slab>,
}

/// What lies under a floor.
#[derive(Clone, Copy, Debug, PartialEq, Serialize)]
pub struct Slab {
    /// From the level down to the top of the slab: the floor itself.
    pub floor_mm: f64,
    pub thickness_mm: f64,
}

/// Marks of one section differ from their heights by one distance with this accuracy, in heights of the text.
const EVEN: f64 = 0.5;
/// Drawings that stand on one line are parted by a free strip, in heights of the text: 30 mm of the sheet. Between two titles
/// a narrower one is enough.
const APART: f64 = 12.0;
const TITLED: f64 = 3.0;
/// What is narrower is no drawing, in heights of the text.
const NARROW: f64 = 8.0;
/// The title stands not further from its drawing, in heights of the text.
const TITLE: f64 = 60.0;
/// Words that begin the titles of drawings; the first three name sections and facades.
const TITLES: [&str; 5] = ["section", "elevation", "view ", "plan", "detail"];
const FACADES: [&str; 2] = ["elevation", "view "];
/// The axes of a section end not further under it and beside it.
const UNDER_MM: f64 = 10_000.0;
const BESIDE_MM: f64 = 1000.0;
/// A slab is not thinner and not thicker, a floor over it not thicker.
const SLAB_MM: std::ops::RangeInclusive<f64> = 100.0..=500.0;
const FLOOR_MM: f64 = 260.0;
/// Slabs of two storeys that differ less are the same.
const ALIKE_MM: f64 = 5.0;
/// Lines of slabs are not shorter; a wall between the pieces of one line is not thicker.
const LONG_MM: f64 = 1000.0;
const WALL_MM: f64 = 700.0;
/// Steps are as high as one another and as wide, with this accuracy.
const EVEN_MM: f64 = 5.0;
const STEP_MM: f64 = 60.0;
/// The levels of a section are further apart.
const LEAST_MM: f64 = 500.0;

/// `±0,000`, `+3.300`, `-1.200`, `FFL +3.300`: in millimetres. Three decimals are the rule for levels, two are taken
/// with a sign.
pub fn level(text: &str) -> Option<f64> {
    let chars: Vec<char> = text.trim().chars().map(|c| if c == ',' { '.' } else if matches!(c, '−' | '–' | '—') { '-' } else { c }).collect();
    let letters = chars.iter().filter(|c| c.is_alphabetic()).count();
    if chars.len() > 40 || letters > 22 {
        return None;
    }
    let mut found = None;
    let mut at = 0;
    while at < chars.len() {
        if !chars[at].is_ascii_digit() {
            at += 1;
            continue;
        }
        let digits = |from: usize| chars[from.min(chars.len())..].iter().take_while(|c| c.is_ascii_digit()).count();
        let whole = digits(at);
        let decimals = if chars.get(at + whole) == Some(&'.') { digits(at + whole + 1) } else { 0 };
        let end = at + whole + if decimals > 0 { 1 + decimals } else { 0 };
        let sign_at = chars[..at].iter().rposition(|c| *c != ' ').filter(|&i| matches!(chars[i], '+' | '-' | '±'));
        let sign = sign_at.map(|i| chars[i]);
        // A number after a letter or a point is a part of a longer one, and so is one after a dash that follows a letter.
        let joined = |i: usize| i > 0 && (chars[i - 1] == '.' || chars[i - 1].is_alphabetic());
        let part = joined(at) || sign_at.is_some_and(joined) || chars.get(end) == Some(&'.') && chars.get(end + 1).is_some_and(char::is_ascii_digit);
        let is_level = whole <= 3 && !part && (decimals == 3 || decimals == 2 && sign.is_some());
        if is_level {
            if found.is_some() {
                return None;
            }
            let value: f64 = chars[at..at + whole + 1 + decimals].iter().collect::<String>().parse().ok()?;
            found = Some(round(value * if sign == Some('-') { -1000.0 } else { 1000.0 }));
        } else if whole > 0 && letters == 0 {
            // `12.345 + 6` and other sums.
            return None;
        }
        at = end.max(at + 1);
    }
    found
}

/// The level that a title of a plan names: `Level 2 plan at +3.000`.
pub fn level_in_title(text: &str) -> Option<f64> {
    let folded = text.to_lowercase();
    let end = |c: char| c.is_alphabetic() || c == ')' || c == ';';
    if let Some(tail) = cyrillic::after_level(&folded) {
        let tail: String = tail.chars().take(20).collect();
        return level(tail.split(end).next()?);
    }
    // In English only the number with its decimals tells it from the number of the storey.
    folded.contains("plan").then(|| folded.split(|c| end(c) || c == '(').filter_map(level).collect::<Vec<_>>()).filter(|all| all.len() == 1).map(|all| all[0])
}

/// The number of the storey in a title: `Level 2 plan`, `Plan of storey 3`, `Ground floor plan`. Names such as `first floor`
/// mean different storeys in different countries and say nothing.
pub fn storey_in_title(text: &str) -> Option<i32> {
    if let Some(n) = cyrillic::storey(text) {
        return Some(n);
    }
    let folded = text.to_lowercase();
    let words: Vec<&str> = folded.split(|c: char| c.is_whitespace() || c == ',').filter(|w| !w.is_empty()).collect();
    if !words.contains(&"plan") {
        return None;
    }
    let after = |name: &str| words.iter().position(|w| *w == name).and_then(|i| one_number(words.get(i + 1)?));
    let named = || match () {
        _ if words.windows(2).any(|w| w == ["ground", "floor"]) => Some(1),
        _ if words.contains(&"basement") => Some(-1),
        _ => None,
    };
    after("level").or_else(|| after("storey")).or_else(named)
}

/// The number a word begins with; `7-10` is about several.
pub(crate) fn one_number(word: &str) -> Option<i32> {
    let digits: String = word.chars().take_while(char::is_ascii_digit).collect();
    let rest = &word[digits.len()..];
    // `3.000` is a level.
    let more = rest.trim_start_matches(['-', '–', '.', ',']).starts_with(|c: char| c.is_ascii_digit());
    digits.parse().ok().filter(|_| !more)
}

struct Mark<'a> {
    note: &'a Note,
    value: f64,
}

impl Mark<'_> {
    fn x(&self) -> f64 {
        self.note.frame.middle[0]
    }

    fn y(&self) -> f64 {
        self.note.frame.middle[1]
    }

    /// How far to the sides and up and down from the middle of the words its sign goes.
    fn reach(&self) -> [f64; 2] {
        [self.note.frame.width_mm / 2.0 + 4.0 * self.note.height_mm, 6.0 * self.note.height_mm]
    }
}

/// One of the drawings that stand on one line.
struct Drawing<'a> {
    from: f64,
    to: f64,
    marks: Vec<Mark<'a>>,
    title: Option<&'a Note>,
}

impl Drawing<'_> {
    fn away(&self, x: f64) -> f64 {
        (self.from - x).max(x - self.to).max(0.0)
    }
}

fn is_titled(note: &Note, words: &[&str], russian: &[&str]) -> bool {
    let text = note.item.text.to_lowercase();
    words.iter().chain(russian).any(|w| text.starts_with(w))
}

/// The steps of the axes whose lines go through the section or end under it.
pub fn axes_under(section: &Section, axes: &[crate::Axis], scene: &Scene) -> Vec<Step> {
    let (low, high) = (section.area_mm.min_mm, section.area_mm.max_mm);
    let here = |a: &&crate::Axis| {
        let (x, y) = ((a.from_mm[0] + a.to_mm[0]) / 2.0, (a.from_mm[1].min(a.to_mm[1]), a.from_mm[1].max(a.to_mm[1])));
        let upright = (a.from_mm[0] - a.to_mm[0]).abs() < (a.from_mm[1] - a.to_mm[1]).abs() * 0.01;
        upright && x >= low[0] - BESIDE_MM && x <= high[0] + BESIDE_MM && y.1 >= low[1] - UNDER_MM && y.0 <= high[1]
    };
    let under: Vec<crate::Axis> = axes.iter().filter(here).cloned().collect();
    crate::chains::steps(&under, &scene.dimensions, &scene.dimension_lines)
}

/// Steps of the axes that are drawn both on the plan and under the section, where they are not the same.
pub fn compare(plan: &[crate::Axis], section: &Section) -> Vec<String> {
    let place = |name: &str| plan.iter().find(|a| a.name == name).map(|a| (a.from_mm, a.to_mm));
    let apart = |a: ([f64; 2], [f64; 2]), b: ([f64; 2], [f64; 2])| {
        let d = [a.1[0] - a.0[0], a.1[1] - a.0[1]];
        let to = [b.0[0] - a.0[0], b.0[1] - a.0[1]];
        ((d[0] * to[1] - d[1] * to[0]) / d[0].hypot(d[1])).abs()
    };
    let differs = |s: &Step| {
        let mm = apart(place(&s.from)?, place(&s.to)?);
        ((mm - s.mm).abs() > 10.0).then(|| format!("between the axes {} and {} there are {mm:.0} mm on the plan and {:.0} mm on the section: these are different buildings, or one of the drawings is out of date", s.from, s.to, s.mm))
    };
    section.axes.iter().filter_map(differs).collect()
}

/// What a plan says about its own storey.
#[derive(Debug, Default, PartialEq)]
pub struct OfPlan {
    pub elevation_mm: Option<f64>,
    pub storey: Option<i32>,
    /// The words that say it.
    pub words: String,
}

/// The value that all the words agree on.
fn only(mut values: Vec<(f64, &Note)>) -> Option<(f64, &Note)> {
    values.sort_by(|a, b| a.0.total_cmp(&b.0));
    values.dedup_by(|a, b| a.0 == b.0);
    if let [one] = values[..] { Some(one) } else { None }
}

/// By the title of the plan first, then by the marks between its walls. `walls` is the place of the plan.
pub fn of_plan(notes: &[&Note], walls: &Extents) -> OfPlan {
    let titled = only(notes.iter().filter_map(|n| Some((level_in_title(&n.item.text)?, *n))).collect());
    let numbered = only(notes.iter().filter_map(|n| Some((f64::from(storey_in_title(&n.item.text)?), *n))).collect());
    let mut inside: Vec<(f64, &Note)> = notes.iter().filter(|n| walls.has(n.frame.middle)).filter_map(|n| Some((level(&n.item.text)?, *n))).collect();
    inside.sort_by(|a, b| a.0.total_cmp(&b.0));
    // A wet room lies a little lower than the others.
    let marked = inside.chunk_by(|a, b| a.0 == b.0).max_by_key(|same| same.len()).filter(|same| same.len() * 5 >= inside.len() * 3).map(|same| same[0]);
    let level = titled.or(marked);
    let words = [level.map(|l| l.1), numbered.map(|n| n.1)].into_iter().flatten().map(|n| format!("'{}'", n.item.text)).collect::<Vec<_>>();
    let words = if words.len() == 2 && words[0] == words[1] { words[0].clone() } else { words.join(" and ") };
    OfPlan { elevation_mm: level.map(|l| l.0), storey: numbered.map(|n| n.0 as i32), words }
}

/// A storey between two floors of a section.
#[derive(Clone, Debug, PartialEq)]
pub struct Storey {
    pub elevation_mm: f64,
    /// From its floor to the next one.
    pub height_mm: f64,
    /// Over it.
    pub slab: Slab,
    /// From one for the storey whose floor is the zero, below zero for those under it.
    pub number: i32,
}

/// The storey whose floor lies so high, or with this number; the only one there is when nothing is told about it.
pub fn storey(section: &Section, elevation_mm: Option<f64>, number: Option<i32>) -> Result<Storey, String> {
    let floors: Vec<&Height> = section.levels.iter().filter(|l| l.slab.is_some()).collect();
    let below = floors.iter().filter(|l| l.elevation_mm < -LEAST_MM).count() as i32;
    let of = |i: usize| i as i32 - below + if (i as i32) < below { 0 } else { 1 };
    let all: Vec<Storey> = floors.windows(2).enumerate().filter_map(|(i, w)| Some(Storey { elevation_mm: w[0].elevation_mm, height_mm: round(w[1].elevation_mm - w[0].elevation_mm), slab: w[1].slab?, number: of(i) })).collect();
    let list = || all.iter().map(|s| format!("{}", s.elevation_mm)).collect::<Vec<_>>().join(", ");
    if all.is_empty() {
        return Err("the section does not show two floors with levels, so there is nothing to take the storey height from".to_owned());
    }
    match (elevation_mm, number) {
        (Some(at), _) => all.iter().find(|s| (s.elevation_mm - at).abs() < 1.0).cloned().ok_or_else(|| format!("the plan is at the level {at} mm, but the floors of the section are at {} mm", list())),
        (None, Some(n)) => all.iter().find(|s| s.number == n).cloned().ok_or_else(|| format!("the section does not show storey {n}, its floors are at {} mm", list())),
        (None, None) if all.len() == 1 => Ok(all[0].clone()),
        (None, None) => Err(format!("the section shows several storeys (floors at {} mm), and it is not visible which of them the plan shows: set storey", list())),
    }
}

/// Sections and facades among the notes that a person sees; `skipped` are those in tables.
pub fn find(scene: &Scene, skipped: &dyn Fn(&Note) -> bool) -> Vec<Section> {
    let visible = |n: &&Note| n.height_mm > 0.0 && !scene.is_hidden(&n.item.layer) && !skipped(n);
    let notes: Vec<&Note> = scene.notes.iter().filter(visible).collect();
    // Upright ones: beside a plan the levels lie as they like.
    let mut free: Vec<Mark> = notes.iter().filter(|n| n.frame.along[0] > 0.99).filter_map(|&note| Some(Mark { note, value: level(&note.item.text)? })).collect();
    let titles: Vec<&Note> = notes.into_iter().filter(|n| is_titled(n, &TITLES, cyrillic::TITLES)).collect();
    let lines: Vec<&Segment> = scene.segments.iter().filter(|s| !s.hatch && !scene.is_hidden(&s.layer)).collect();
    let mut out: Vec<Section> = Vec::new();
    while let Some((row, rest)) = largest(free) {
        let (whole, other): (Vec<Drawing>, Vec<Drawing>) = drawings(row, &lines, &titles).into_iter().partition(|d| are_enough(d.marks.iter()));
        free = rest;
        if !whole.is_empty() {
            // The others may belong to the next row.
            free.extend(other.into_iter().flat_map(|d| d.marks));
        }
        out.extend(whole.iter().filter_map(|d| section(d, &lines)));
    }
    out.sort_by(|a, b| b.area_mm.max_mm[1].total_cmp(&a.area_mm.max_mm[1]).then(a.area_mm.min_mm[0].total_cmp(&b.area_mm.min_mm[0])));
    out
}

/// Marks of a plan that happen to stand in a row differ by a step or two.
fn are_enough<'m, 'a: 'm>(marks: impl Iterator<Item = &'m Mark<'a>>) -> bool {
    let (mut count, mut height, mut low, mut high) = (0, f64::MAX, f64::MAX, f64::MIN);
    for m in marks {
        count += 1;
        height = height.min(m.note.height_mm);
        (low, high) = (low.min(m.value), high.max(m.value));
    }
    count > 2 && high - low >= (height * EVEN * 8.0).max(LEAST_MM)
}

/// The most marks whose places on the drawing agree with their heights, and the rest of them. Several drawings may stand on
/// one line.
fn largest(marks: Vec<Mark>) -> Option<(Vec<Mark>, Vec<Mark>)> {
    let zero = |m: &Mark| m.y() - m.value;
    let mut order: Vec<usize> = (0..marks.len()).collect();
    order.sort_by(|&a, &b| zero(&marks[a]).total_cmp(&zero(&marks[b])));
    let mut best: &[usize] = &[];
    for (k, &first) in order.iter().enumerate() {
        let loose = marks[first].note.height_mm * EVEN;
        let many = order[k..].iter().take_while(|&&i| zero(&marks[i]) - zero(&marks[first]) <= loose).count();
        let near = &order[k..k + many];
        if near.len() > best.len() && are_enough(near.iter().map(|&i| &marks[i])) {
            best = near;
        }
    }
    if best.is_empty() {
        return None;
    }
    let best: BTreeSet<usize> = best.iter().copied().collect();
    let (mut row, mut rest) = (Vec::new(), Vec::new());
    for (i, mark) in marks.into_iter().enumerate() {
        if best.contains(&i) { row.push(mark) } else { rest.push(mark) }
    }
    Some((row, rest))
}

/// The drawings that stand on one line, with the free strips of the sheet between them. A mark belongs to the nearest one:
/// between two drawings stand the marks of both.
fn drawings<'a>(mut marks: Vec<Mark<'a>>, lines: &[&Segment], titles: &[&'a Note]) -> Vec<Drawing<'a>> {
    marks.sort_by(|a, b| a.x().total_cmp(&b.x()));
    let h = marks.iter().map(|m| m.note.height_mm).fold(f64::MAX, f64::min);
    let (low, high) = marks.iter().map(Mark::y).fold((f64::MAX, f64::MIN), |(low, high), y| (low.min(y), high.max(y)));
    let mut titles: Vec<&'a Note> = titles.iter().copied().filter(|n| (low - TITLE * h..=high + TITLE * h).contains(&n.frame.middle[1])).collect();
    titles.sort_by(|a, b| a.frame.middle[1].total_cmp(&b.frame.middle[1]));
    // Titles on one line name drawings that stand side by side.
    let in_row = |row: &[&Note]| {
        let mut x: Vec<f64> = row.iter().map(|n| n.frame.middle[0]).collect();
        x.sort_by(f64::total_cmp);
        x
    };
    let named: Vec<Vec<f64>> = titles.chunk_by(|a, b| b.frame.middle[1] - a.frame.middle[1] <= 2.0 * h).map(in_row).collect();
    // One drawing has a column of levels at its left and one at its right.
    let mut columns: Vec<(f64, BTreeSet<i64>)> = Vec::new();
    for m in &marks {
        match columns.last_mut() {
            Some((x, levels)) if m.x() - *x <= m.reach()[0] => levels.extend([m.value.round() as i64]),
            _ => columns.push((m.x(), BTreeSet::from([m.value.round() as i64]))),
        }
    }
    columns.retain(|c| c.1.len() > 2);

    let of_mark = |along: (f64, f64), up: (f64, f64)| {
        marks.iter().any(|m| {
            let [wide, tall] = m.reach();
            along.0 >= m.x() - wide && along.1 <= m.x() + wide && up.0 >= m.y() - tall && up.1 <= m.y() + tall
        })
    };
    let drawn = lines.iter().filter_map(|s| {
        let along = (s.a[0].min(s.b[0]), s.a[0].max(s.b[0]));
        let up = (s.a[1].min(s.b[1]), s.a[1].max(s.b[1]));
        if up.1 < low || up.0 > high {
            return None;
        }
        // Frames and axes go up through all the heights, a common line of the ground or of a level runs through several drawings.
        let upright = along.1 - along.0 <= 0.5 && up.0 <= low && up.1 >= high;
        let common = named.iter().any(|row| row.iter().filter(|x| (along.0..=along.1).contains(*x)).count() > 1) || columns.len() > 3 && columns.iter().filter(|c| (along.0..=along.1).contains(&c.0)).count() > 2;
        (!upright && !common && !of_mark(along, up)).then_some(along)
    });
    let pieces = union(drawn.collect());
    let strips: Vec<f64> = pieces.windows(2).map(|w| w[1].0 - w[0].1).collect();
    let mut cuts: BTreeSet<usize> = (0..strips.len()).filter(|&k| strips[k] >= APART * h).collect();
    for names in named.iter().flat_map(|row| row.windows(2)) {
        let between = (0..strips.len()).filter(|&k| strips[k] >= TITLED * h && (names[0]..names[1]).contains(&((pieces[k].1 + pieces[k + 1].0) / 2.0)));
        cuts.extend(between.max_by(|&a, &b| strips[a].total_cmp(&strips[b])));
    }

    let mut out: Vec<Drawing<'a>> = Vec::new();
    for (k, &(from, to)) in pieces.iter().enumerate() {
        match out.last_mut() {
            Some(last) if !cuts.contains(&(k - 1)) => last.to = to,
            _ => out.push(Drawing { from, to, marks: Vec::new(), title: None }),
        }
    }
    out.retain(|d| d.to - d.from >= NARROW * h);
    if out.is_empty() {
        out.push(Drawing { from: marks[0].x(), to: marks[marks.len() - 1].x(), marks: Vec::new(), title: None });
    }
    let nearest = |all: &[Drawing], x: f64| (0..all.len()).min_by(|&a, &b| all[a].away(x).total_cmp(&all[b].away(x))).unwrap_or(0);
    for mark in marks {
        let at = nearest(&out, mark.x());
        out[at].marks.push(mark);
    }
    for title in titles.into_iter().filter(|n| is_titled(n, &TITLES[..3], cyrillic::UPRIGHT)) {
        let at = nearest(&out, title.frame.middle[0]);
        let far = |n: &Note| out[at].away(n.frame.middle[0]).hypot((low - n.frame.middle[1]).max(n.frame.middle[1] - high).max(0.0));
        if out[at].away(title.frame.middle[0]) <= TITLE * h && out[at].title.is_none_or(|other| far(title) < far(other)) {
            out[at].title = Some(title);
        }
    }
    out
}

fn section(drawing: &Drawing, lines: &[&Segment]) -> Option<Section> {
    let marks = &drawing.marks;
    let words = marks.iter().flat_map(|m| {
        let (half, h) = (m.note.frame.width_mm / 2.0, 2.0 * m.note.height_mm);
        [[m.x() - half, m.y() - h], [m.x() + half, m.y() + h]]
    });
    let area = Extents::of(words.chain([drawing.from, drawing.to].map(|x| [x, marks[0].y()])))?;
    let height = marks.iter().map(|m| m.note.height_mm).fold(f64::MAX, f64::min);
    let side = marks.iter().map(|m| m.note.frame.width_mm + 6.0 * m.note.height_mm).fold(0.0, f64::max);
    let within = |s: &&&Segment| {
        let (low, high) = (s.a[1].min(s.b[1]), s.a[1].max(s.b[1]));
        s.a[0].max(s.b[0]) > area.min_mm[0] - side && s.a[0].min(s.b[0]) < area.max_mm[0] + side && high > area.min_mm[1] - 10.0 * height && low < area.max_mm[1] + 10.0 * height
    };
    let near: Vec<&Segment> = lines.iter().filter(within).copied().collect();
    let level_lines = whole(near.iter().filter(|s| (s.a[1] - s.b[1]).abs() <= 0.5).map(|s| Level { y: (s.a[1] + s.b[1]) / 2.0, from: s.a[0].min(s.b[0]), to: s.a[0].max(s.b[0]) }).collect());
    let shift = arrow(marks, &near).or_else(|| below(marks, &level_lines)).unwrap_or(0.0);

    let mut levels: Vec<Height> = Vec::new();
    for m in marks {
        let y = m.y() + shift;
        if !levels.iter().any(|l| (l.elevation_mm - m.value).abs() < 0.5) {
            levels.push(Height { elevation_mm: m.value, written: m.note.item.text.clone(), at_mm: m.note.frame.middle.map(round), y_mm: round(y), slab: None });
        }
    }
    levels.sort_by(|a, b| a.elevation_mm.total_cmp(&b.elevation_mm));
    // The marks agree with one another, so their middle place is better than each by itself.
    let mut zeros: Vec<f64> = marks.iter().map(|m| m.y() + shift - m.value).collect();
    zeros.sort_by(f64::total_cmp);
    let zero = zeros[zeros.len() / 2];
    // The belts and the cornices of a facade are no slabs.
    let outside = drawing.title.is_some_and(|n| is_titled(n, &FACADES, cyrillic::FACADES));
    let own: Vec<Level> = level_lines.iter().copied().filter(|l| l.to > drawing.from && l.from < drawing.to).collect();
    let found: Vec<Vec<(f64, Slab)>> = levels.iter().map(|l| if outside { Vec::new() } else { slabs(zero + l.elevation_mm, &own) }).collect();
    let alike = |a: &Slab, b: &Slab| (a.floor_mm - b.floor_mm).abs() <= ALIKE_MM && (a.thickness_mm - b.thickness_mm).abs() <= ALIKE_MM;
    let times = |s: &Slab| found.iter().filter(|f| f.iter().any(|o| alike(&o.1, s))).count();
    for (l, found) in levels.iter_mut().zip(&found) {
        l.y_mm = round(zero + l.elevation_mm);
        // Floors of one building are made alike; the line that is the longest decides where they are not.
        let usual = found.iter().max_by(|a, b| times(&a.1).cmp(&times(&b.1)).then(a.0.total_cmp(&b.0))).filter(|s| times(&s.1) > 1);
        l.slab = usual.or_else(|| found.iter().max_by(|a, b| a.0.total_cmp(&b.0))).map(|s| s.1);
    }
    let title = drawing.title.map(|n| n.item.text.clone()).unwrap_or_default();
    Some(Section { title, area_mm: area.rounded(), levels, axes: Vec::new() })
}

/// A level line of the drawing.
#[derive(Clone, Copy)]
struct Level {
    y: f64,
    from: f64,
    to: f64,
}

/// Pieces of one line on both sides of a wall as one.
fn whole(mut lines: Vec<Level>) -> Vec<Level> {
    lines.sort_by(|a, b| (a.y.round() as i64).cmp(&(b.y.round() as i64)).then(a.from.total_cmp(&b.from)));
    let mut out: Vec<Level> = Vec::new();
    for l in lines {
        match out.last_mut() {
            Some(last) if (last.y - l.y).abs() <= 1.0 && l.from <= last.to + WALL_MM => last.to = last.to.max(l.to),
            _ => out.push(l),
        }
    }
    out
}

/// From the middle of the words to the tip of the arrow under them: two short lines that meet in it.
fn arrow(marks: &[Mark], lines: &[&Segment]) -> Option<f64> {
    let mut found: Vec<f64> = Vec::new();
    for m in marks {
        let (at, h, [wide, high]) = (m.note.frame.middle, m.note.height_mm, m.reach());
        let slanted: Vec<([f64; 2], [f64; 2])> = lines
            .iter()
            .filter(|s| {
                let d = [(s.a[0] - s.b[0]).abs(), (s.a[1] - s.b[1]).abs()];
                let near = |p: [f64; 2]| (p[0] - at[0]).abs() <= wide && (p[1] - at[1]).abs() <= high;
                d[0] > 0.1 * h && d[1] > 0.1 * h && d[0].hypot(d[1]) <= 4.0 * h && near(s.a) && near(s.b)
            })
            .map(|s| (s.a, s.b))
            .collect();
        let tips = slanted.iter().enumerate().flat_map(|(i, a)| slanted[i + 1..].iter().filter_map(move |b| tip(a, b, h)));
        found.extend(tips.min_by(|a, b| (a - at[1]).abs().total_cmp(&(b - at[1]).abs())).map(|y| y - at[1]));
    }
    common(found, marks.len(), marks[0].note.height_mm)
}

/// Where two slanted lines meet with their other ends on one level.
fn tip(a: &([f64; 2], [f64; 2]), b: &([f64; 2], [f64; 2]), h: f64) -> Option<f64> {
    let same = |p: [f64; 2], q: [f64; 2]| (p[0] - q[0]).hypot(p[1] - q[1]) <= 0.05 * h;
    for (p, far_p) in [(a.0, a.1), (a.1, a.0)] {
        for (q, far_q) in [(b.0, b.1), (b.1, b.0)] {
            if same(p, q) && (far_p[1] - far_q[1]).abs() <= 0.1 * h && (far_p[0] - p[0]) * (far_q[0] - q[0]) < 0.0 {
                return Some(p[1]);
            }
        }
    }
    None
}

/// From the middle of the words to a long line at the same distance from most of them.
fn below(marks: &[Mark], lines: &[Level]) -> Option<f64> {
    let mut found: Vec<f64> = Vec::new();
    for m in marks {
        let (at, h) = (m.note.frame.middle, m.note.height_mm);
        let far = m.note.frame.width_mm + 6.0 * h;
        let beside = |l: &&Level| l.to - l.from >= 8.0 * h && l.from <= at[0] + far && l.to >= at[0] - far && (at[1] - 8.0 * h..=at[1]).contains(&l.y);
        let mut here: Vec<f64> = lines.iter().filter(beside).map(|l| l.y - at[1]).collect();
        here.sort_by(f64::total_cmp);
        here.dedup_by(|b, a| *b - *a < 0.1 * h);
        found.extend(here);
    }
    common(found, marks.len(), marks[0].note.height_mm)
}

/// The value that comes most often, when at least a half of the marks has it.
fn common(mut values: Vec<f64>, marks: usize, h: f64) -> Option<f64> {
    values.sort_by(f64::total_cmp);
    let count = |v: f64| values.iter().filter(|o| (*o - v).abs() <= 0.1 * h).count();
    let best = values.iter().copied().max_by_key(|&v| count(v))?;
    (count(best) * 2 >= marks).then_some(best)
}

/// What may be the slab under a floor: thick layers between long lines just below the level, each with the length of its
/// lines. Those of a slab run through the walls, those of a floor and of a hung ceiling from wall to wall.
fn slabs(level: f64, lines: &[Level]) -> Vec<(f64, Slab)> {
    let mut near: Vec<Level> = lines.iter().copied().filter(|l| l.to - l.from >= LONG_MM && l.y <= level + 5.0 && l.y >= level - FLOOR_MM - SLAB_MM.end()).collect();
    near.sort_by(|a, b| b.y.total_cmp(&a.y));
    let mut out = Vec::new();
    for (i, top) in near.iter().enumerate().take_while(|(_, l)| l.y >= level - FLOOR_MM) {
        let common = |l: &Level| top.to.min(l.to) - top.from.max(l.from);
        // The next line under it that runs along with it.
        let Some(next) = near[i + 1..].iter().find(|l| top.y - l.y > 5.0 && common(l) >= LONG_MM) else { continue };
        let thickness = top.y - next.y;
        // Under a landing its steps go on down, one like another.
        let is_step = |k: f64| lines.iter().any(|l| (next.y - k * thickness - l.y).abs() <= EVEN_MM && (l.from - next.from).abs() <= STEP_MM && (l.to - next.to).abs() <= STEP_MM);
        if SLAB_MM.contains(&thickness) && !(is_step(1.0) && is_step(2.0)) {
            out.push((common(next), Slab { floor_mm: round((level - top.y).max(0.0)), thickness_mm: round(thickness) }));
        }
    }
    // Of lines that are nearly as long the thicker layer is the slab.
    let longest = out.iter().map(|s| s.0).fold(0.0, f64::max);
    out.iter_mut().filter(|s| s.0 > longest * 0.95).for_each(|s| s.0 = longest + s.1.thickness_mm);
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn levels_are_told_from_other_numbers() {
        for (text, mm) in [("±0,000", 0.0), ("0.000", 0.0), ("+3.300", 3300.0), ("-1,200", -1200.0), ("− 0,450", -450.0), ("FFL +3,300", 3300.0), ("+3,30", 3300.0), ("level 12.600", 12600.0)] {
            assert_eq!(level(text), Some(mm), "{text}");
        }
        for other in ["3,30", "3300", "12,5", "1.136.5-19", "+3.300 / +6.600", "Kitchen", "", "0.45", "W-3.500"] {
            assert_eq!(level(other), None, "{other}");
        }
    }

    #[test]
    fn a_plan_says_its_level_by_the_title_or_by_the_marks() {
        let note = |text: &str, at: [f64; 2]| {
            let frame = crate::art::Frame { middle: at, along: [1.0, 0.0], width_mm: 100.0, height_mm: 25.0 };
            Note { item: crate::TextItem { at_mm: at, layer: "0".into(), text: text.into() }, height_mm: 25.0, frame, lines: Vec::new() }
        };
        let walls = Extents { min_mm: [0.0; 2], max_mm: [9000.0; 2] };
        let of = |list: &[Note]| {
            let said = of_plan(&list.iter().collect::<Vec<_>>(), &walls);
            (said.elevation_mm, said.storey, said.words)
        };
        let marks = [note("+3,300", [1000.0, 1000.0]), note("+3,300", [5000.0, 1000.0]), note("+3,280", [2000.0, 7000.0]), note("+9,900", [20000.0, 0.0])];
        assert_eq!(of(&marks), (Some(3300.0), None, "'+3,300'".to_owned()));
        assert_eq!(of(&[note("Level 2 plan at +3.300", [4000.0, 12000.0])]), (Some(3300.0), Some(2), "'Level 2 plan at +3.300'".to_owned()));
        assert_eq!(of(&[note("Level 1 plan", [0.0, 10000.0]), note("Level 2 plan", [0.0, -5000.0])]), (None, None, String::new()), "two plans at once");
    }

    #[test]
    fn steps_under_a_landing_are_no_slab() {
        let line = |y: f64, from: f64, to: f64| Level { y, from, to };
        let floor = [line(3000.0, 0.0, 9000.0), line(2950.0, 0.0, 9000.0), line(2750.0, 0.0, 9000.0)];
        let of = |level: f64, lines: &[Level]| slabs(level, lines).into_iter().map(|s| (s.1.floor_mm, s.1.thickness_mm)).collect::<Vec<_>>();
        assert!(of(3000.0, &floor).contains(&(50.0, 200.0)));
        let flight: Vec<Level> = (0..8).map(|i| line(1400.0 - 175.0 * f64::from(i), 4000.0, 5100.0)).collect();
        assert_eq!(of(1400.0, &flight), []);
        assert_eq!(of(1400.0, &flight[..2]), [(0.0, 175.0)], "a landing by itself is a slab");
    }

    #[test]
    fn titles_name_the_storey_and_its_level() {
        assert_eq!(level_in_title("Level 2 plan at +3.000"), Some(3000.0));
        assert_eq!(level_in_title("Basement plan, -2.700 (1:100)"), Some(-2700.0));
        assert_eq!((level_in_title("Level 2 plan"), level_in_title("Section +3.000")), (None, None));
        let level = |elevation_mm: f64| Height { elevation_mm, written: String::new(), at_mm: [0.0; 2], y_mm: elevation_mm, slab: Some(Slab { floor_mm: 50.0, thickness_mm: 200.0 }) };
        let section = Section { title: String::new(), area_mm: Extents { min_mm: [0.0; 2], max_mm: [1.0; 2] }, levels: vec![level(-2700.0), level(0.0), level(3300.0), level(6000.0)], axes: Vec::new() };
        let of = |at: Option<f64>, number: Option<i32>| storey(&section, at, number).map(|s| (s.number, s.elevation_mm, s.height_mm));
        assert_eq!(of(Some(3300.0), None), Ok((2, 3300.0, 2700.0)));
        assert_eq!((of(None, Some(1)), of(None, Some(-1))), (Ok((1, 0.0, 3300.0)), Ok((-1, -2700.0, 2700.0))));
        assert!(of(Some(3000.0), None).is_err() && of(None, Some(5)).is_err() && of(None, None).is_err());
        for (text, storey) in [("Level 2 plan", Some(2)), ("Draft plan of storey 3", Some(3)), ("Ground floor plan", Some(1)), ("Basement plan", Some(-1)), ("Level 7-10 plan", None), ("First floor plan", None), ("Roof plan", None), ("Lift to level 5", None)] {
            assert_eq!(storey_in_title(text), storey, "{text}");
        }
    }
}
