//! The legend: samples of walls with words at their right. The samples are no walls themselves, and the words
//! tell what the walls that are drawn in the same way are made of.

use crate::Extents;
use crate::cyrillic::{self, latin_all};
use crate::scene::{Hatched, Note, Scene};

struct Sample {
    text: String,
    area: Extents,
    hatches: Vec<Hatched>,
    /// Lower-case names of the layers of its lines.
    layers: Vec<String>,
    /// How far apart its long lines are.
    drawn_mm: Option<f64>,
}

#[derive(Default)]
pub struct Legend(Vec<Sample>);

/// How far under its title the list begins and how far apart its rows stand, in heights of a letter.
const FIRST: f64 = 12.0;
const STEP: f64 = 9.0;
const ASIDE: f64 = 80.0;
/// A sample stands so close on the left of its words and is not longer; one row takes so much at most above its middle.
const GAP: f64 = 8.0;
const REACH: f64 = 25.0;
const ROW: f64 = 3.0;
/// Walls are drawn as thick as it is written with this accuracy.
const SAME_MM: f64 = 5.0;
/// A title inside the list and the second line of long words have no samples of their own.
const BARE_ROWS: usize = 2;

pub(crate) fn is_title(text: &str) -> bool {
    let text = text.trim().to_lowercase();
    cyrillic::LEGENDS.iter().any(|w| text.starts_with(w)) || matches!(text.trim_end_matches(':'), "legend" | "wall legend" | "wall types" | "key" | "symbols")
}

/// A row of the list: the left edge of its words, its middle, and how many rows without a sample stand above it.
struct Row {
    left: f64,
    y: f64,
    bare: usize,
}

impl Legend {
    /// `matters` tells the layers whose lines are walls or columns: other samples are read as neither anyway.
    pub fn find(scene: &Scene, matters: &dyn Fn(&str) -> bool) -> Self {
        let level = |n: &&Note| n.frame.along[0] > 0.99 && !scene.is_hidden(&n.item.layer);
        let mut notes: Vec<&Note> = scene.notes.iter().filter(level).collect();
        notes.sort_by(|a, b| b.frame.middle[1].total_cmp(&a.frame.middle[1]));
        let mut out = Vec::new();
        for title in notes.iter().filter(|n| is_title(&n.item.text)) {
            let mut rows: Vec<Row> = Vec::new();
            for note in notes.iter().filter(|n| n.item.text.chars().filter(|c| c.is_alphabetic()).count() > 2 && !is_title(&n.item.text)) {
                let (left, y, high) = (note.frame.at(-1.0, 0.0)[0], note.frame.middle[1], note.height_mm);
                let under = title.frame.middle[1] - y;
                let first = under > 0.0 && under <= FIRST * high.max(title.height_mm) && (left - title.frame.middle[0]).abs() <= ASIDE * high;
                let above = rows.iter().rev().find(|r| (r.left - left).abs() <= 2.0 * high && r.y > y && r.y - y <= STEP * high);
                let bare = match above {
                    Some(row) => row.bare,
                    None if first => 0,
                    None => continue,
                };
                match sample(scene, matters, note, &notes) {
                    Some(sample) => {
                        out.push(sample);
                        rows.push(Row { left, y, bare: 0 });
                    }
                    None if above.is_some() && bare < BARE_ROWS => rows.push(Row { left, y, bare: bare + 1 }),
                    None => {}
                }
            }
        }
        Legend(out)
    }

    /// Whether everything that has these points stands in a sample.
    pub fn holds(&self, mut points: impl Iterator<Item = [f64; 2]> + Clone) -> bool {
        self.0.iter().any(|s| points.clone().all(|p| s.area.has(p))) && points.next().is_some()
    }

    pub fn count(&self) -> usize {
        self.0.len()
    }

    /// A place to look at.
    pub fn first(&self) -> Option<[f64; 2]> {
        self.0.first().map(|s| [0, 1].map(|k| (s.area.min_mm[k] + s.area.max_mm[k]) / 2.0))
    }

    /// The words about what is hatched like this. Bare lines are all alike, so of them only those of the same thickness are
    /// meant. Of several samples those that name the same thickness are right.
    pub fn says(&self, how: Option<&Hatched>, layer: &str, thick_mm: f64) -> Vec<&str> {
        let thick = |mm: Option<f64>| mm.is_some_and(|mm| (mm - thick_mm).abs() <= SAME_MM);
        let fits = |s: &&Sample| match how {
            Some(how) => s.hatches.contains(how),
            None => s.hatches.is_empty() && s.layers.iter().any(|l| *l == layer.to_lowercase()) && (thick(s.drawn_mm) || thick(thickness(&s.text))),
        };
        let mut out: Vec<&str> = self.0.iter().filter(fits).map(|s| s.text.as_str()).collect();
        out.sort_unstable();
        out.dedup();
        let same: Vec<&str> = out.iter().copied().filter(|t| thick(thickness(t))).collect();
        if out.len() > 1 && !same.is_empty() { same } else { out }
    }
}

/// What is drawn on the left of the words, when all of it stands within the row.
fn sample(scene: &Scene, matters: &dyn Fn(&str) -> bool, note: &Note, notes: &[&Note]) -> Option<Sample> {
    let (left, y, high) = (note.frame.at(-1.0, 0.0)[0], note.frame.middle[1], note.height_mm);
    let beside = notes.iter().filter(|n| (n.frame.at(-1.0, 0.0)[0] - left).abs() <= 2.0 * high).map(|n| (n.frame.middle[1] - y).abs()).filter(|d| *d > 0.5 * high);
    let half = beside.fold(ROW * high, |least, d| least.min(d / 2.0));
    let row = Extents { min_mm: [left - REACH * high, y - half], max_mm: [left + 0.5 * high, y + half] };
    // Samples in a close list nearly touch one another.
    let loose = Extents { min_mm: [row.min_mm[0], row.min_mm[1] - 0.7 * half], max_mm: [row.max_mm[0], row.max_mm[1] + 0.7 * half] };

    let mut lines: Vec<[[f64; 2]; 2]> = Vec::new();
    let mut layers: Vec<String> = Vec::new();
    for s in scene.segments.iter().filter(|s| matters(&s.layer) && row.segment(s.a, s.b).is_some()) {
        let middle = (s.a[1] + s.b[1]) / 2.0;
        match (loose.has(s.a) && loose.has(s.b), (middle - y).abs() <= half) {
            (true, true) => {
                lines.push([s.a, s.b]);
                layers.push(s.layer.to_lowercase());
            }
            // It belongs to the next row.
            (true, false) => {}
            // Something larger than a sample stands or passes here.
            (false, _) => return None,
        }
    }
    let mut points: Vec<[f64; 2]> = lines.iter().flatten().copied().collect();
    let mut hatches: Vec<Hatched> = Vec::new();
    for area in &scene.areas {
        let Some(around) = Extents::of(area.loops.iter().flatten().copied()) else { continue };
        let middle = [0, 1].map(|k| (around.min_mm[k] + around.max_mm[k]) / 2.0);
        if row.has(middle) && loose.has(around.min_mm) && loose.has(around.max_mm) {
            points.extend([around.min_mm, around.max_mm]);
            hatches.push(area.how.clone());
        }
    }
    let area = Extents::of(points)?;
    if left - area.max_mm[0] > GAP * high {
        return None;
    }
    layers.sort_unstable();
    layers.dedup();
    let words = note.item.text.split_whitespace().collect::<Vec<_>>().join(" ");
    let text = words.trim_start_matches(|c: char| !c.is_alphanumeric()).trim_end_matches([';', '.', ',']).to_owned();
    let area = Extents { min_mm: area.min_mm.map(|v| v - 1.0), max_mm: area.max_mm.map(|v| v + 1.0) };
    (!text.is_empty()).then_some(Sample { text, area, hatches, layers, drawn_mm: apart(&lines) })
}

/// From the longest line to the farthest of those that run along it and are at least half as long.
fn apart(lines: &[[[f64; 2]; 2]]) -> Option<f64> {
    let way = |l: &[[f64; 2]; 2]| [l[1][0] - l[0][0], l[1][1] - l[0][1]];
    let length = |l: &[[f64; 2]; 2]| way(l)[0].hypot(way(l)[1]);
    let first = lines.iter().max_by(|a, b| length(a).total_cmp(&length(b)))?;
    let long = length(first);
    let u = way(first).map(|v| v / long);
    let aside = |p: [f64; 2]| ((p[0] - first[0][0]) * u[1] - (p[1] - first[0][1]) * u[0]).abs();
    let others = lines.iter().filter(|l| length(l) >= 0.5 * long).map(|l| [aside(l[0]), aside(l[1])]).filter(|[a, b]| a.min(*b) > 1.0 && (a - b).abs() <= 1.0);
    others.map(|[a, b]| a.max(b)).max_by(f64::total_cmp)
}

/// A thickness in millimetres that is written in the words: `block wall 190 mm`, `δ=120`.
pub(crate) fn thickness(words: &str) -> Option<f64> {
    let words = latin_all(&words.to_uppercase());
    let chars: Vec<char> = words.chars().collect();
    let mut found: Vec<f64> = Vec::new();
    let mut i = 0;
    while i < chars.len() {
        if !chars[i].is_ascii_digit() {
            i += 1;
            continue;
        }
        let from = i;
        while i < chars.len() && chars[i].is_ascii_digit() {
            i += 1;
        }
        let after: String = chars[i..].iter().skip_while(|c| c.is_whitespace()).take(3).collect();
        let before: String = chars[..from].iter().rev().skip_while(|c| c.is_whitespace()).take(2).collect::<Vec<_>>().into_iter().rev().collect();
        let of_size = after.starts_with("MM") && !after.starts_with("MM2") || ["Δ=", "T=", "B="].iter().any(|w| before == *w);
        // A size of a brick or a mesh has several numbers.
        let one = !after.starts_with(['X', '×', '*', ',', '.']) && !before.ends_with(['X', '×', '*', ',', '.']);
        if of_size && one {
            found.extend(chars[from..i].iter().collect::<String>().parse::<f64>().ok());
        }
    }
    match found[..] {
        [mm] if (20.0..=1500.0).contains(&mm) => Some(mm),
        _ => None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_thickness_is_one_number_of_millimetres() {
        assert_eq!(thickness("block wall 190mm"), Some(190.0));
        assert_eq!(thickness("Partition, δ=120"), Some(120.0));
        assert_eq!(thickness("stud partition 100 mm"), Some(100.0));
        assert_eq!(thickness("brick 250x120x65 mm"), None);
        assert_eq!(thickness("insulation 100 mm, plaster 20 mm"), None);
        assert_eq!(thickness("wall by detail 1.038"), None);
    }

    #[test]
    fn a_sample_is_as_thick_as_its_long_lines_are_apart() {
        let boxed = [[[0.0, 0.0], [900.0, 0.0]], [[900.0, 0.0], [900.0, 120.0]], [[900.0, 120.0], [0.0, 120.0]], [[0.0, 120.0], [0.0, 0.0]]];
        assert_eq!(apart(&boxed), Some(120.0));
        assert_eq!(apart(&boxed[..2]), None, "a corner");
        assert_eq!(apart(&[boxed[0], [[0.0, 60.0], [900.0, 60.0]], [[0.0, 100.0], [900.0, 100.0]]]), Some(100.0), "all its layers together");
        assert_eq!(apart(&[]), None);
    }

    #[test]
    fn titles_are_known_by_their_words() {
        assert!(["Legend:", " LEGEND", "Wall types"].iter().all(|t| is_title(t)));
        assert!(!is_title("Legend of the marks on sheet 3"));
    }
}
