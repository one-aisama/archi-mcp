//! A table from its cells: columns, the header, rows, the title and what the table is about.

use super::grid::{ASIDE, Cell, Piece};
use super::{Kind, Table};
use crate::Extents;
use crate::cyrillic::{self as ru, columns as columns_ru, titles, upper};
use crate::label;
use crate::scene::{Note, Scene};
use crate::walls::union;

/// Borders of cells closer than this are one, in heights of the text.
const SAME: f64 = 0.25;
/// A row of a table is not higher, in heights of its text; the rooms of a plan are.
const ROW: f64 = 9.0;
/// The title stands not further above the table, in its own heights.
const TITLE: f64 = 6.0;
/// So many lines over the borders of its cells may still be marks made in a table: a row that is crossed out.
const MARKED_OVER: usize = 2;
/// What a cell that goes on from the row above is told as.
pub const SAME_AS_ABOVE: &str = "↑";

/// A line of words and where its middle is.
#[derive(Clone, Debug)]
struct Line {
    at: [f64; 2],
    height: f64,
    text: String,
}

/// The lines of a text one by one.
fn lines(note: &Note) -> Vec<Line> {
    if note.lines.len() < 2 {
        return vec![Line { at: note.frame.middle, height: note.height_mm, text: note.item.text.clone() }];
    }
    let count = note.lines.len() as f64;
    let one = |(i, text): (usize, &String)| Line { at: note.frame.at(0.0, 1.0 - (2.0 * i as f64 + 1.0) / count), height: note.height_mm, text: text.clone() };
    note.lines.iter().enumerate().map(one).filter(|l| !l.text.is_empty()).collect()
}

/// The words of a cell as they are read: from the top, from the left.
fn joined(mut lines: Vec<Line>) -> String {
    lines.sort_by(|a, b| b.at[1].total_cmp(&a.at[1]));
    let mut rows: Vec<Vec<Line>> = Vec::new();
    for line in lines {
        match rows.last_mut() {
            Some(row) if row[0].at[1] - line.at[1] < line.height.min(row[0].height) * 0.6 => row.push(line),
            _ => rows.push(vec![line]),
        }
    }
    let mut out = String::new();
    for row in &mut rows {
        row.sort_by(|a, b| a.at[0].total_cmp(&b.at[0]));
        // The same words drawn twice at one place, on two layers.
        row.dedup_by(|b, a| a.text == b.text && b.at[0] - a.at[0] < a.height);
        let text = row.iter().map(|l| l.text.trim()).collect::<Vec<_>>().join(" ");
        let broken = out.ends_with('-') && out.chars().rev().nth(1).is_some_and(char::is_alphabetic) && text.starts_with(char::is_lowercase);
        if broken {
            out.pop();
        } else if !out.is_empty() {
            out.push(' ');
        }
        out += &text;
    }
    out.split_whitespace().collect::<Vec<_>>().join(" ")
}

/// All that is written in a cell.
pub fn words_in(cell: &Cell, notes: &[&Note]) -> String {
    joined(notes.iter().filter(|n| near(cell, n)).flat_map(|n| lines(n)).filter(|l| cell.has(l.at)).collect())
}

/// Whether some of its lines may stand in the cell.
fn near(cell: &Cell, note: &Note) -> bool {
    let (at, reach) = (note.frame.middle, note.frame.width_mm.max(note.frame.height_mm) / 2.0);
    (0..2).all(|k| cell.min[k] - reach <= at[k] && at[k] <= cell.max[k] + reach)
}

/// Borders in order, close ones as one.
fn borders(values: impl Iterator<Item = f64>, loose: f64) -> Vec<f64> {
    let mut all: Vec<f64> = values.collect();
    all.sort_by(f64::total_cmp);
    all.dedup_by(|b, a| *b - *a <= loose);
    all
}

fn index(borders: &[f64], v: f64) -> usize {
    let next = borders.partition_point(|b| *b < v);
    match (next.checked_sub(1), borders.get(next)) {
        (Some(before), Some(after)) if v - borders[before] < after - v => before,
        (Some(before), None) => before,
        _ => next,
    }
}

/// A cell on the net of rows and columns; the rows go from the top.
struct Placed {
    columns: (usize, usize),
    rows: (usize, usize),
    lines: Vec<Line>,
}

impl Placed {
    fn text(&self) -> String {
        joined(self.lines.clone())
    }
}

struct Net {
    columns: usize,
    rows: usize,
    cells: Vec<Placed>,
}

fn net(cells: &[Cell], notes: &[&Note], loose: f64) -> Net {
    let xs = borders(cells.iter().flat_map(|c| [c.min[0], c.max[0]]), loose);
    let ys = borders(cells.iter().flat_map(|c| [c.min[1], c.max[1]]), loose);
    let bottom = ys.len() - 1;
    let placed = |c: &Cell| Placed { columns: (index(&xs, c.min[0]), index(&xs, c.max[0])), rows: (bottom - index(&ys, c.max[1]), bottom - index(&ys, c.min[1])), lines: Vec::new() };
    let mut out: Vec<Placed> = cells.iter().map(placed).collect();
    for line in notes.iter().flat_map(|n| lines(n)) {
        if let Some(i) = cells.iter().position(|c| c.has(line.at)) {
            out[i].lines.push(line);
        }
    }
    out.sort_by_key(|c| (c.rows.0, c.columns.0));
    Net { columns: xs.len() - 1, rows: bottom, cells: out }
}

/// Tables that stand on one another have different columns; the lower one begins at the returned height.
fn seam(cells: &[Cell], loose: f64) -> Option<f64> {
    let (left, right) = (cells.iter().map(|c| c.min[0]).fold(f64::MAX, f64::min), cells.iter().map(|c| c.max[0]).fold(f64::MIN, f64::max));
    let ys = borders(cells.iter().flat_map(|c| [c.min[1], c.max[1]]), loose);
    let inner = |y: f64, above: bool| {
        let beside = cells.iter().filter(move |c| if above { (c.min[1] - y).abs() <= loose } else { (c.max[1] - y).abs() <= loose });
        borders(beside.flat_map(|c| [c.min[0], c.max[0]]), loose).into_iter().filter(|x| x - left > loose && right - x > loose).collect::<Vec<_>>()
    };
    let lacks = |a: &[f64], b: &[f64]| a.iter().filter(|x| !b.iter().any(|y| (*x - y).abs() <= loose)).count();
    let middle = ys.get(1..ys.len().saturating_sub(1)).unwrap_or_default();
    middle.iter().copied().find(|&y| {
        let crossed = cells.iter().any(|c| c.min[1] < y - loose && c.max[1] > y + loose);
        let (above, below) = (inner(y, true), inner(y, false));
        !crossed && lacks(&above, &below) > 0 && lacks(&below, &above) > 0 && lacks(&above, &below) + lacks(&below, &above) > 2
    })
}

/// Words that stand in headers of tables, by their beginnings.
const HEADS: &[&str] = &[
    "MARK", "TYPE", "NUMBER", "NAME", "DESCRIPTION", "QTY", "QUANTITY", "COUNT", "WIDTH", "HEIGHT", "SIZE", "AREA", "ROOM", "LEVEL", "MATERIAL", "FINISH", "SHEET", "TITLE", "REMARK", "COMMENT", "NOTE", "LENGTH", "THICKNESS", "UNIT",
    "TOTAL", "WEIGHT", "VOLUME", "DIAMETER", "REVISION", "MODEL", "MANUFACTURER", "CEILING", "WALLS",
];

fn is_head(text: &str) -> bool {
    let text = upper(text);
    let words = text.split(|c: char| !c.is_alphanumeric() && c != '№').filter(|w| !w.is_empty());
    text.starts_with('№') || words.take(4).any(|w| w == "NO" || HEADS.iter().chain(ru::HEADS).any(|h| w.starts_with(h)))
}

/// How many rows at the top name the columns.
fn head(net: &Net, from: usize) -> usize {
    let filled: Vec<&Placed> = net.cells.iter().filter(|c| c.rows.0 == from && !c.lines.is_empty()).collect();
    let named = filled.iter().filter(|c| is_head(&c.text())).count();
    let worded = filled.iter().filter(|c| !c.text().chars().any(|c| c.is_ascii_digit())).count();
    let is_header = named > 0 && (named * 2 >= filled.len() || worded * 4 >= filled.len() * 3);
    if !is_header {
        return 0;
    }
    let deep = filled.iter().map(|c| c.rows.1).max().unwrap_or(from + 1);
    let split = filled.iter().any(|c| c.columns.1 - c.columns.0 > 1);
    // Under a common name stand the names of its columns.
    let below = |row: usize| {
        let mut under = net.cells.iter().filter(|c| c.rows.0 == row && !c.lines.is_empty()).peekable();
        under.peek().is_some() && under.all(|c| !c.text().starts_with(|c: char| c.is_ascii_digit()) || is_head(&c.text()))
    };
    let deep = if deep == from + 1 && split && deep < net.rows && below(deep) { deep + 1 } else { deep };
    (deep - from).min(4)
}

pub fn table(piece: &Piece, notes: &[&Note], above: &[&Note], scene: &Scene) -> Vec<Table> {
    let loose = piece.text_mm * SAME;
    if let Some(y) = seam(&piece.cells, loose) {
        let part = |upper: bool| Piece { cells: piece.cells.iter().copied().filter(|c| (c.middle()[1] > y) == upper).collect(), text_mm: piece.text_mm };
        return [part(true), part(false)].iter().flat_map(|p| table(p, notes, above, scene)).collect();
    }
    one(piece, notes, above, loose).filter(|t| !is_drawing(piece, &t.area_mm, scene, loose)).into_iter().collect()
}

fn one(piece: &Piece, notes: &[&Note], above: &[&Note], loose: f64) -> Option<Table> {
    let area = Cell::join(piece.cells.iter().copied())?;
    let mut net = net(&piece.cells, notes, loose);
    let filled: Vec<&Placed> = net.cells.iter().filter(|c| !c.lines.is_empty()).collect();
    if net.columns < 2 || net.rows < 2 || filled.len() < 3 {
        return None;
    }
    // Rooms and walls of a plan make a net too, with words only here and there.
    let used = (0..net.columns).filter(|k| filled.iter().any(|c| c.columns.0 <= *k && *k < c.columns.1)).count();
    // Graphs 20–22 at the binding edge of a sheet belong to its frame.
    let of_frame = filled.iter().all(|c| ru::EDGE.iter().any(|w| upper(&c.text()).starts_with(w)));
    if used * 2 < net.columns || of_frame {
        return None;
    }
    // A cell over the whole width at the top is the title.
    let mut from = 0;
    let mut title = String::new();
    while let Some(row) = net.cells.iter().find(|c| c.rows.0 == from && c.columns == (0, net.columns) && c.rows.1 < net.rows) {
        let text = row.text();
        if text.is_empty() && from > 0 {
            break;
        }
        title = [title, text].join(" ").trim().to_owned();
        from = row.rows.1;
    }
    let deep = head(&net, from);
    if title.is_empty() {
        title = title_above(&area, above).unwrap_or_default();
    }
    let columns: Vec<String> = (0..net.columns)
        .map(|k| {
            let over = net.cells.iter().filter(|c| c.rows.0 >= from && c.rows.0 < from + deep && c.columns.0 <= k && k < c.columns.1).map(Placed::text);
            let mut names: Vec<String> = over.filter(|t| !t.is_empty()).collect();
            names.dedup();
            names.join(" / ")
        })
        .collect();
    split_rows(&mut net, from + deep);
    let mut rows = rows(&net, from + deep);
    // `1 2 3 4` under the header numbers the columns.
    if rows.first().is_some_and(|r| deep > 0 && r.len() > 2 && r.iter().enumerate().all(|(i, t)| *t == (i + 1).to_string())) {
        rows.remove(0);
    }
    let kind = kind(&title, &columns, &rows);
    // Words of a plan in a frame look like a header without rows.
    let bare = rows.is_empty() && kind == Kind::Other && !["SCHEDULE", "TABLE", "LIST"].iter().chain(titles::TABLE).any(|w| upper(&title).contains(w));
    (!bare && (deep > 0 || kind != Kind::Other || regular(&net, piece))).then(|| Table { title, kind, sheet: None, area_mm: area.rounded(), columns, rows })
}

/// Axes and rooms make a net like that of a table, and the words in it may be marks of windows. But the lines of a table
/// end with it, while those of axes run on both ways, and what is drawn in a table stays in its cells, while the walls of
/// a plan go from cell to cell.
fn is_drawing(piece: &Piece, area: &Extents, scene: &Scene, loose: f64) -> bool {
    let sides = [0, 1].map(|k| borders(piece.cells.iter().flat_map(|c| [c.min[k], c.max[k]]), loose));
    let [columns, rows] = [0, 1].map(|k| sides[k].len() - 1);
    let mut taken = vec![None; columns * rows];
    for (i, c) in piece.cells.iter().enumerate() {
        let across = |k: usize| index(&sides[k], c.min[k])..index(&sides[k], c.max[k]);
        across(1).for_each(|row| across(0).for_each(|column| taken[row * columns + column] = Some(i)));
    }
    let cell = |p: [f64; 2]| {
        let [x, y] = [0, 1].map(|k| sides[k].partition_point(|v| *v <= p[k]));
        if (1..=columns).contains(&x) && (1..=rows).contains(&y) { taken[(y - 1) * columns + x - 1] } else { None }
    };
    let aside = piece.text_mm * ASIDE;
    let drawn = || scene.segments.iter().filter(|s| !s.hatch && !scene.is_hidden(&s.layer));
    let run_on = |k: usize| {
        let along = |at: f64| drawn().filter(move |s| [s.a, s.b].iter().all(|p| (p[1 - k] - at).abs() <= loose)).map(|s| (s.a[k].min(s.b[k]), s.a[k].max(s.b[k])));
        let beyond = |t: &(f64, f64)| t.0 < area.min_mm[k] - aside && t.1 > area.max_mm[k] + aside;
        sides[1 - k].iter().any(|&at| union(along(at).collect()).iter().any(beyond))
    };
    if run_on(0) && run_on(1) {
        return true;
    }
    let crosses = |(a, b): &([f64; 2], [f64; 2])| {
        let way = [b[0] - a[0], b[1] - a[1]];
        let long = way[0].hypot(way[1]);
        // Its own lines, those of a double line too.
        let of_net = (0..2).any(|k| way[k].abs() <= long * 0.001 && sides[k].iter().any(|v| (v - a[k]).abs() <= aside));
        let inner = |p: &[f64; 2], step: f64| cell([0, 1].map(|k| p[k] + way[k] / long * step));
        long > 2.0 * aside && !of_net && matches!((inner(a, aside), inner(b, -aside)), (Some(from), Some(to)) if from != to)
    };
    let crossing = drawn().filter_map(|s| area.segment(s.a, s.b)).filter(crosses).count();
    crossing > MARKED_OVER && crossing * 4 > piece.cells.len()
}

/// Without a header a table is known by its rows: cells of one size one under another, most of them filled.
fn regular(net: &Net, piece: &Piece) -> bool {
    let filled: Vec<&Placed> = net.cells.iter().filter(|c| !c.lines.is_empty()).collect();
    let single = net.cells.iter().filter(|c| c.columns.1 - c.columns.0 == 1 && c.rows.1 - c.rows.0 == 1).count();
    let full = (0..net.rows).filter(|&r| filled.iter().filter(|c| c.rows.0 == r).count() >= 2).count();
    let mut heights: Vec<f64> = piece.cells.iter().map(Cell::height).collect();
    heights.sort_by(f64::total_cmp);
    full >= 3 && full * 2 >= net.rows && filled.len() * 5 >= net.cells.len() * 2 && single * 4 >= net.cells.len() * 3 && heights[heights.len() / 2] <= piece.text_mm * ROW
}

/// Rows that are not parted by lines: the first column tells where each begins.
fn split_rows(net: &mut Net, from: usize) {
    let mut row = from;
    while row < net.rows {
        let ys = starts(net, row);
        if ys.len() > 1 {
            let more = ys.len() - 1;
            let cells = std::mem::take(&mut net.cells);
            for mut c in cells {
                if c.rows.0 > row {
                    c.rows = (c.rows.0 + more, c.rows.1 + more);
                } else if c.rows == (row, row + 1) {
                    for (i, _) in ys.iter().enumerate() {
                        // A row goes from the middle between its beginning and the one before to the next such middle.
                        let top = if i == 0 { f64::MAX } else { (ys[i - 1] + ys[i]) / 2.0 };
                        let bottom = if i + 1 == ys.len() { f64::MIN } else { (ys[i] + ys[i + 1]) / 2.0 };
                        let lines = c.lines.iter().filter(|l| l.at[1] <= top && l.at[1] > bottom).cloned().collect();
                        net.cells.push(Placed { columns: c.columns, rows: (row + i, row + i + 1), lines });
                    }
                    continue;
                } else if c.rows.1 > row {
                    c.rows.1 += more;
                }
                net.cells.push(c);
            }
            net.rows += more;
            row += more;
        }
        row += 1;
    }
    net.cells.sort_by_key(|c| (c.rows.0, c.columns.0));
}

/// Where the rows begin in a cell of the first column that holds several numbers or marks.
fn starts(net: &Net, row: usize) -> Vec<f64> {
    let here = || net.cells.iter().filter(|c| c.rows == (row, row + 1) && !c.lines.is_empty());
    let Some(first) = here().min_by_key(|c| c.columns.0) else { return Vec::new() };
    let mut ys: Vec<f64> = first.lines.iter().map(|l| l.at[1]).collect();
    ys.sort_by(|a, b| b.total_cmp(a));
    // `W-1` and `12` begin rows, the name of a standard goes on in the same one.
    let short = |l: &Line| l.text.chars().count() <= 10 && l.text.chars().any(|c| c.is_ascii_digit()) && l.text.chars().filter(|c| c.is_alphabetic()).count() <= 3;
    let marks = first.lines.iter().filter(|l| short(l)).count();
    let others = here().filter(|c| c.columns.0 != first.columns.0 && c.lines.len() >= ys.len()).count();
    if ys.len() > 1 && marks * 5 >= ys.len() * 4 && others > 0 { ys } else { Vec::new() }
}

fn rows(net: &Net, from: usize) -> Vec<Vec<String>> {
    let mut out = vec![vec![String::new(); net.columns]; net.rows.saturating_sub(from)];
    for c in net.cells.iter().filter(|c| c.rows.0 >= from && !c.lines.is_empty()) {
        out[c.rows.0 - from][c.columns.0] = c.text();
        for row in c.rows.0 + 1..c.rows.1 {
            out[row - from][c.columns.0] = SAME_AS_ABOVE.to_owned();
        }
    }
    out.retain(|row| row.iter().any(|t| !t.is_empty() && t != SAME_AS_ABOVE));
    out
}

/// The nearest words over the table that are not longer than it.
fn title_above(area: &Extents, notes: &[&Note]) -> Option<String> {
    let over = notes.iter().filter(|n| {
        let at = n.frame.middle;
        let gap = at[1] - n.frame.height_mm / 2.0 - area.max_mm[1];
        area.min_mm[0] <= at[0] && at[0] <= area.max_mm[0] && gap > -n.height_mm * 0.5 && gap <= n.height_mm * TITLE && n.item.text.chars().any(char::is_alphabetic)
    });
    let mut over: Vec<&&Note> = over.collect();
    over.sort_by(|a, b| a.frame.middle[1].total_cmp(&b.frame.middle[1]));
    let first = over.first()?;
    // A title in two lines.
    let same = over.iter().take_while(|n| n.frame.middle[1] - first.frame.middle[1] <= first.height_mm * 4.0 && (n.height_mm - first.height_mm).abs() <= first.height_mm * 0.05);
    let lines = same.flat_map(|n| lines(n)).collect();
    Some(joined(lines))
}

/// What a table is about, by its title first and then by its columns and rows.
fn kind(title: &str, columns: &[String], rows: &[Vec<String>]) -> Kind {
    let title = upper(title);
    let heads: Vec<String> = columns.iter().map(|c| upper(c)).collect();
    let titled = |words: &[&str], russian: &[&str]| words.iter().chain(russian).any(|w| title.contains(w));
    let column = |words: &[&str], russian: &[&str]| heads.iter().any(|h| words.iter().chain(russian).any(|w| h.contains(w)));
    let of_openings = titled(&["DOOR", "WINDOW", "OPENING"], titles::OPENINGS);
    // Marks in the rows are not enough: they stand on a plan too.
    let marked = || {
        let marks = rows.iter().filter(|r| r.iter().take(2).any(|t| label::read(t, false).is_some_and(|s| s.mark.is_some()))).count();
        (of_openings || heads.iter().any(|h| !h.is_empty())) && marks > 0 && marks * 2 >= rows.len()
    };
    match () {
        _ if titled(&["FINISH"], titles::FINISHES) => Kind::Finishes,
        _ if titled(&["FLOOR TYPE", "FLOOR BUILD"], titles::FLOORS) || column(&["FLOOR TYPE"], columns_ru::FLOOR_TYPE) => Kind::Floors,
        _ if titled(&["LINTEL"], titles::LINTELS) || column(&[], columns_ru::SECTION_SCHEME) => Kind::Lintels,
        _ if titled(&["REFERENCE"], titles::REFERENCES) => Kind::References,
        _ if titled(&["SHEET LIST", "SHEET INDEX", "DRAWING LIST", "DRAWING INDEX", "LIST OF DRAWINGS", "LIST OF SHEETS"], &[]) || titled(&[], titles::SHEETS) && !titled(&[], titles::SPECIFICATION) => Kind::Sheets,
        _ if titled(&["ROOM"], titles::ROOMS) => Kind::Rooms,
        _ if of_openings && titled(&["SCHEDULE", "LIST", "TABLE"], titles::OPENING_TABLE) || marked() => Kind::Openings,
        _ if titled(&["LEGEND"], titles::LEGEND) => Kind::Legend,
        _ if titled(&["SPECIFICATION", "BILL OF", "MATERIAL SCHEDULE"], titles::SPECIFICATION) => Kind::Specification,
        _ if titled(&[], titles::OTHER) => Kind::Other,
        _ if column(&["AREA"], columns_ru::FULL_AREA) && column(&["NAME", "ROOM"], columns_ru::NAME_OR_ROOM) => Kind::Rooms,
        _ if column(&["FINISH"], columns_ru::FINISH) => Kind::Finishes,
        _ if column(&["NAME", "DESCRIPTION"], columns_ru::NAME) && column(&["QTY", "QUANTITY", "COUNT"], columns_ru::COUNT) => Kind::Specification,
        _ if column(&["SHEET"], columns_ru::SHEET) && column(&["NAME", "TITLE"], columns_ru::NAME) => Kind::Sheets,
        _ => Kind::Other,
    }
}
