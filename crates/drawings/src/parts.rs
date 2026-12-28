//! Which drawings lie apart from one another in the model: a designer puts plans, facades and tables side by side.

use crate::file::Document;
use crate::scene::{Note, Scene};
use crate::{Extents, Part, round};

/// The largest objects show where the drawings are; the others only join them.
const LEADING: usize = 4000;
/// A small group this close to a larger one belongs to it, in shares of the side of the larger.
const BESIDE: f64 = 0.15;
/// Fewer lines and texts are not a drawing.
const MIN_OBJECTS: usize = 8;
const TITLES: usize = 3;

/// The pages of a printed file, and in any other the groups of objects with free space around them.
pub fn find(document: &Document, scene: &Scene) -> Vec<Part> {
    let bare = |area: Extents| Part { area_mm: area.rounded(), sheet: None, scale: None, titles: Vec::new(), lines: 0, texts: 0 };
    let page = |s: &crate::file::Sheet| {
        let (laid, place) = (s.laid.as_ref()?, s.in_model()?);
        let area = Extents { min_mm: place.min_mm.map(|v| v * scene.unit), max_mm: place.max_mm.map(|v| v * scene.unit) };
        Some(Part { sheet: Some(s.name.clone()), scale: document.scale.map(|_| round(laid.scale * scene.unit)), ..bare(area) })
    };
    let pages: Vec<Part> = document.sheets.iter().filter_map(page).collect();
    if pages.len() > 1 {
        return described(pages, scene);
    }
    let mut parts = described(groups(scene).into_iter().map(bare).collect(), scene);
    parts.retain(|p| p.lines + p.texts >= MIN_OBJECTS);
    if parts.len() < 2 { Vec::new() } else { in_order(parts) }
}

fn groups(scene: &Scene) -> Vec<Extents> {
    let mut objects = scene.objects.clone();
    objects.sort_by(|a, b| side(b).total_cmp(&side(a)));
    let (leading, others) = objects.split_at(objects.len().min(LEADING));
    let mut groups: Vec<Extents> = Vec::new();
    for object in leading {
        join(&mut groups, *object);
    }
    for object in others {
        if !groups.iter().any(|g| meet(g, object)) {
            // A lonely small object only matters next to a drawing.
            if let Some(near) = groups.iter_mut().find(|g| belongs(object, g)) {
                *near = both(near, object);
            }
        }
    }
    // Titles, dimensions and notes around a drawing.
    groups.sort_by(|a, b| side(b).total_cmp(&side(a)));
    let mut whole: Vec<Extents> = Vec::new();
    for group in groups {
        match whole.iter_mut().filter(|g| belongs(&group, g)).min_by(|a, b| distance(&group, a).total_cmp(&distance(&group, b))) {
            Some(near) => *near = both(near, &group),
            None => whole.push(group),
        }
    }
    let mut groups = Vec::new();
    whole.into_iter().for_each(|g| join(&mut groups, g));
    groups
}

/// How much is drawn in each of them, and its titles.
fn described(mut parts: Vec<Part>, scene: &Scene) -> Vec<Part> {
    for s in scene.segments.iter().filter(|s| !scene.is_hidden(&s.layer)) {
        if let Some(part) = parts.iter_mut().find(|p| p.area_mm.has(s.a) && p.area_mm.has(s.b)) {
            part.lines += 1;
        }
    }
    let mut texts: Vec<Vec<&Note>> = vec![Vec::new(); parts.len()];
    for note in scene.notes.iter().filter(|n| !scene.is_hidden(&n.item.layer)) {
        if let Some(i) = parts.iter().position(|p| p.area_mm.has(note.item.at_mm)) {
            parts[i].texts += 1;
            texts[i].push(note);
        }
    }
    for (part, texts) in parts.iter_mut().zip(texts) {
        part.titles = titles(texts);
    }
    parts
}

fn side(e: &Extents) -> f64 {
    (e.max_mm[0] - e.min_mm[0]).max(e.max_mm[1] - e.min_mm[1])
}

fn both(a: &Extents, b: &Extents) -> Extents {
    Extents { min_mm: [0, 1].map(|k| a.min_mm[k].min(b.min_mm[k])), max_mm: [0, 1].map(|k| a.max_mm[k].max(b.max_mm[k])) }
}

/// The free space between two boxes, none when they meet.
fn distance(a: &Extents, b: &Extents) -> f64 {
    let gap = |k: usize| (a.min_mm[k] - b.max_mm[k]).max(b.min_mm[k] - a.max_mm[k]).max(0.0);
    gap(0).max(gap(1))
}

fn meet(a: &Extents, b: &Extents) -> bool {
    distance(a, b) <= 0.0
}

fn belongs(small: &Extents, large: &Extents) -> bool {
    side(small) < side(large) / 2.0 && distance(small, large) <= side(large) * BESIDE
}

/// Adds a box to the groups; those that it connects become one.
fn join(groups: &mut Vec<Extents>, mut new: Extents) {
    while let Some(i) = groups.iter().position(|g| meet(g, &new)) {
        new = both(&groups.swap_remove(i), &new);
    }
    groups.push(new);
}

/// The largest texts that are words rather than numbers and marks.
fn titles(mut texts: Vec<&Note>) -> Vec<String> {
    texts.retain(|t| t.item.text.chars().filter(|c| c.is_alphabetic()).count() >= 4);
    texts.sort_by(|a, b| b.height_mm.total_cmp(&a.height_mm).then(b.item.at_mm[1].total_cmp(&a.item.at_mm[1])));
    let mut out: Vec<String> = Vec::new();
    for text in texts {
        let title: String = text.item.text.split_whitespace().collect::<Vec<_>>().join(" ").chars().take(90).collect();
        if !out.contains(&title) {
            out.push(title);
        }
        if out.len() == TITLES {
            break;
        }
    }
    out
}

/// Row by row from the top, from left to right.
fn in_order(mut parts: Vec<Part>) -> Vec<Part> {
    parts.sort_by(|a, b| b.area_mm.max_mm[1].total_cmp(&a.area_mm.max_mm[1]));
    let mut out: Vec<Part> = Vec::new();
    while !parts.is_empty() {
        let first = parts[0].area_mm;
        let middle = |p: &Part| (p.area_mm.min_mm[1] + p.area_mm.max_mm[1]) / 2.0;
        let (mut row, rest): (Vec<Part>, Vec<Part>) = parts.into_iter().partition(|p| p.area_mm == first || middle(p) >= first.min_mm[1]);
        row.sort_by(|a, b| a.area_mm.min_mm[0].total_cmp(&b.area_mm.min_mm[0]));
        out.append(&mut row);
        parts = rest;
    }
    out
}
