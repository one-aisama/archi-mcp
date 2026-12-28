//! `document`: a note, a schedule or a table as a Word or an Excel file from a plain description, in one style.
//! The written file is read back and compared before it is told to be done.

mod docx;
mod xlsx;

use std::path::Path;

use serde::Deserialize;
use serde_json::{Value, json};

use crate::args::Args;
use crate::reply::{Refusal, Reply};
use crate::server::aside;

pub const FONT: &str = "Times New Roman";
/// A4 and its margins, millimetres: left is wider, for binding.
pub const PAGE_MM: [f64; 2] = [210.0, 297.0];
pub const MARGIN_MM: Margins = Margins { left: 25.0, right: 15.0, top: 20.0, bottom: 20.0 };
const MAX_BLOCKS: usize = 2000;
const MAX_COLUMNS: usize = 60;
const MAX_CELLS: usize = 100_000;

pub struct Margins {
    pub left: f64,
    pub right: f64,
    pub top: f64,
    pub bottom: f64,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Raw {
    heading: Option<String>,
    level: Option<u8>,
    text: Option<String>,
    list: Option<Vec<String>>,
    numbered: Option<bool>,
    table: Option<RawTable>,
    picture: Option<String>,
    width_mm: Option<f64>,
    sheet: Option<String>,
    contents: Option<bool>,
    caption: Option<String>,
    bold: Option<bool>,
    align: Option<Align>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct RawTable {
    columns_mm: Option<Vec<f64>>,
    rows: Vec<Vec<Value>>,
    header_rows: Option<usize>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct RawCell {
    value: Option<Value>,
    formula: Option<String>,
    format: Option<String>,
    colspan: Option<usize>,
    rowspan: Option<usize>,
    bold: Option<bool>,
    align: Option<Align>,
}

#[derive(Clone, Copy, Debug, PartialEq, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Align {
    Left,
    Center,
    Right,
}

pub enum Content {
    Empty,
    Text(String),
    Number(f64),
    Formula(String),
}

pub struct Cell {
    pub column: usize,
    pub columns: usize,
    pub rows: usize,
    pub content: Content,
    /// The Excel way: `0.00`.
    pub format: Option<String>,
    pub bold: bool,
    pub align: Option<Align>,
}

pub struct Table {
    pub columns_mm: Vec<f64>,
    /// The cells that begin in each row; places taken by a cell from above are not listed.
    pub rows: Vec<Vec<Cell>>,
    pub header_rows: usize,
    /// Above the table, after its number.
    pub caption: Option<String>,
}

pub struct Picture {
    pub bytes: Vec<u8>,
    pub kind: &'static str,
    pub pixels: [u32; 2],
    pub width_mm: f64,
    pub align: Option<Align>,
    /// Under the picture, after its number.
    pub caption: Option<String>,
}

pub enum Block {
    Heading { level: u8, text: String },
    /// The table of contents, by the headings.
    Contents,
    Text { text: String, bold: bool, align: Option<Align> },
    List { items: Vec<String>, numbered: bool },
    Table(Table),
    Picture(Picture),
    Sheet(String),
}

pub async fn write(mut args: Args) -> Result<Reply, Refusal> {
    let path = args.required_path("path")?;
    let landscape = args.flag("landscape")?;
    let replace = args.flag("replace")?;
    let header = args.text("header")?;
    let blocks: Vec<Raw> = args.read("blocks")?.ok_or_else(|| Refusal::at("The field 'blocks' is missing", "blocks"))?;
    aside(move || made(&path, header, blocks, landscape, replace)).await
}

fn made(path: &str, header: Option<String>, raw: Vec<Raw>, landscape: bool, replace: bool) -> Result<Reply, Refusal> {
    let target = Path::new(path);
    let excel = match target.extension().and_then(|e| e.to_str()).map(str::to_lowercase).as_deref() {
        Some("docx") => false,
        Some("xlsx") => true,
        _ => return Err(Refusal::at("The field 'path' has to be a Word file (.docx) or an Excel file (.xlsx)", "path")),
    };
    if target.exists() && !replace {
        return Err(Refusal::at(format!("The file is already there: {path}. To replace it, set replace"), "replace"));
    }
    if raw.is_empty() || raw.len() > MAX_BLOCKS {
        return Err(Refusal::at(format!("There have to be from 1 to {MAX_BLOCKS} blocks"), "blocks"));
    }
    let text_mm = PAGE_MM[usize::from(landscape)] - MARGIN_MM.left - MARGIN_MM.right;
    let mut cells = 0;
    let blocks = raw.into_iter().enumerate().map(|(i, b)| block(b, excel, text_mm).map_err(|e| Refusal::at(format!("blocks[{i}]: {e}"), "blocks"))).collect::<Result<Vec<_>, _>>()?;
    for b in &blocks {
        if let Block::Table(t) = b {
            cells += t.columns_mm.len() * t.rows.len();
        }
    }
    if cells > MAX_CELLS {
        return Err(Refusal::at(format!("Too many cells: {cells}, the limit is {MAX_CELLS}"), "blocks"));
    }
    let header = header.map(clean).transpose().map_err(|e| Refusal::at(format!("header: {e}"), "header"))?;
    if blocks.iter().any(|b| matches!(b, Block::Contents)) && !blocks.iter().any(|b| matches!(b, Block::Heading { .. })) {
        return Err(Refusal::at("The table of contents is made of headings, and there are no heading blocks", "blocks"));
    }
    let failed = |e: String| Refusal::new("internal", format!("The file could not be made: {e}"));
    let (bytes, data) = if excel {
        let (bytes, places) = xlsx::write(&blocks, header.as_deref(), landscape).map_err(|e| Refusal::at(e, "blocks"))?;
        xlsx::verify(&bytes, &places).map_err(failed)?;
        (bytes, json!({ "tables": places.tables, "checked_cells": places.cells.len() }))
    } else {
        let (bytes, texts) = docx::write(&blocks, header.as_deref(), landscape).map_err(failed)?;
        docx::verify(&bytes, &texts).map_err(failed)?;
        (bytes, json!({ "checked_texts": texts.len() }))
    };
    if let Some(folder) = target.parent() {
        std::fs::create_dir_all(folder).map_err(|e| Refusal::at(format!("The folder could not be created: {e}"), "path"))?;
    }
    std::fs::write(target, &bytes).map_err(|e| Refusal::at(format!("The file could not be written (is it open in another program?): {e}"), "path"))?;
    let mut data = data;
    data["path"] = json!(path);
    data["bytes"] = bytes.len().into();
    let mut reply = Reply::new(data);
    if excel {
        reply.next("Excel counts the formulas when the file is opened: this program did not calculate them. Check the numbers of the formulas in the file itself");
    } else if blocks.iter().any(|b| matches!(b, Block::Contents)) {
        reply.next("Word counts the page numbers of the table of contents: when the file is opened it asks whether to update the fields, answer Yes");
    }
    Ok(reply)
}

fn clean(text: String) -> Result<String, String> {
    match text.chars().find(|&c| c.is_control() && !matches!(c, '\n' | '\t' | '\r')) {
        Some(c) => Err(format!("the text has a control character with the code {}", u32::from(c))),
        None => Ok(text.replace("\r\n", "\n").replace('\r', "\n")),
    }
}

fn block(b: Raw, excel: bool, text_mm: f64) -> Result<Block, String> {
    let kinds = [b.heading.is_some(), b.text.is_some(), b.list.is_some(), b.table.is_some(), b.picture.is_some(), b.sheet.is_some(), b.contents.is_some()];
    if kinds.iter().filter(|&&k| k).count() != 1 {
        return Err("exactly one of these is needed: heading, text, list, table, picture, sheet, contents".to_owned());
    }
    if b.level.is_some() && b.heading.is_none() || b.numbered.is_some() && b.list.is_none() || b.width_mm.is_some() && b.picture.is_none() {
        return Err("level goes only with heading, numbered with list, width_mm with picture".to_owned());
    }
    if b.caption.is_some() && b.table.is_none() && b.picture.is_none() {
        return Err("caption goes only with table and picture".to_owned());
    }
    let caption = b.caption.map(clean).transpose()?;
    if let Some(contents) = b.contents {
        return match (contents, excel) {
            (true, false) => Ok(Block::Contents),
            (true, true) => Err("contents is only for Word".to_owned()),
            (false, _) => Err("contents is true, or there is no such block".to_owned()),
        };
    }
    let (bold, align) = (b.bold.unwrap_or(false), b.align);
    if let Some(text) = b.heading {
        let level = b.level.unwrap_or(1);
        if !(1..=3).contains(&level) {
            return Err("level is from 1 to 3".to_owned());
        }
        return Ok(Block::Heading { level, text: clean(text)? });
    }
    if let Some(text) = b.text {
        return Ok(Block::Text { text: clean(text)?, bold, align });
    }
    if let Some(items) = b.list {
        return Ok(Block::List { items: items.into_iter().map(clean).collect::<Result<_, _>>()?, numbered: b.numbered.unwrap_or(false) });
    }
    if let Some(t) = b.table {
        return table(t, excel, text_mm).map(|t| Block::Table(Table { caption, ..t }));
    }
    if let Some(path) = b.picture {
        return picture(&path, b.width_mm, align, text_mm).map(|p| Block::Picture(Picture { caption, ..p }));
    }
    let name = clean(b.sheet.unwrap_or_default())?;
    if !excel {
        return Err("sheet is only for Excel".to_owned());
    }
    if name.is_empty() || name.chars().count() > 31 || name.contains(['[', ']', ':', '*', '?', '/', '\\']) {
        return Err("the name of a sheet has from 1 to 31 characters and none of [ ] : * ? / \\".to_owned());
    }
    Ok(Block::Sheet(name))
}

fn table(t: RawTable, excel: bool, text_mm: f64) -> Result<Table, String> {
    // Places taken by cells from the rows above.
    let mut taken: Vec<usize> = Vec::new();
    let mut width = 0;
    let mut rows = Vec::with_capacity(t.rows.len());
    let count = t.rows.len();
    for (r, row) in t.rows.into_iter().enumerate() {
        let mut column = 0;
        let mut cells = Vec::new();
        for value in row {
            while taken.get(column).is_some_and(|&n| n > 0) {
                column += 1;
            }
            let mut cell = cell(value, excel).map_err(|e| format!("row {}: {e}", r + 1))?;
            cell.column = column;
            if r + cell.rows > count || column + cell.columns > MAX_COLUMNS {
                return Err(format!("row {}: a merged cell goes past the table, or there are more than {MAX_COLUMNS} columns", r + 1));
            }
            if (column..column + cell.columns).any(|c| taken.get(c).is_some_and(|&n| n > 0)) {
                return Err(format!("row {}: merged cells overlap", r + 1));
            }
            if taken.len() < column + cell.columns {
                taken.resize(column + cell.columns, 0);
            }
            taken[column..column + cell.columns].fill(cell.rows);
            column += cell.columns;
            cells.push(cell);
        }
        let covered = taken.iter().rposition(|&n| n > 0).map_or(0, |i| i + 1);
        if r == 0 {
            width = covered;
        }
        if covered != width || taken[..covered].contains(&0) {
            return Err(format!("row {}: the cells together with the merged ones have to fill all {width} columns of the first row", r + 1));
        }
        taken.iter_mut().for_each(|n| *n = n.saturating_sub(1));
        rows.push(cells);
    }
    if width == 0 {
        return Err("the table is empty".to_owned());
    }
    let columns_mm = match t.columns_mm {
        Some(w) if w.len() == width && w.iter().all(|v| v.is_finite() && *v >= 3.0) => w,
        Some(_) => return Err(format!("columns_mm needs {width} numbers not less than 3")),
        None => vec![text_mm / width as f64; width],
    };
    let total: f64 = columns_mm.iter().sum();
    if !excel && total > text_mm + 0.5 {
        return Err(format!("the table is {total:.0} mm wide and does not fit the page ({text_mm:.0} mm): make the columns narrower or set landscape"));
    }
    let header_rows = t.header_rows.unwrap_or(1).min(rows.len());
    Ok(Table { columns_mm, rows, header_rows, caption: None })
}

fn cell(value: Value, excel: bool) -> Result<Cell, String> {
    let raw = if value.is_object() {
        serde_json::from_value::<RawCell>(value).map_err(|e| format!("the cell is not understood: {e}"))?
    } else {
        RawCell { value: Some(value), formula: None, format: None, colspan: None, rowspan: None, bold: None, align: None }
    };
    let content = match (raw.value, raw.formula) {
        (Some(_), Some(_)) => return Err("the cell has both value and formula".to_owned()),
        (None, Some(f)) if excel => Content::Formula(formula(f)?),
        (None, Some(_)) => return Err("formulas are only for Excel: in Word write the number".to_owned()),
        (None | Some(Value::Null), None) => Content::Empty,
        (Some(Value::Number(n)), None) => Content::Number(n.as_f64().ok_or("the number cannot be read")?),
        (Some(Value::String(s)), None) => Content::Text(clean(s)?),
        (Some(other), None) => return Err(format!("the value of a cell is a string, a number or null, not {other}")),
    };
    let (columns, rows) = (raw.colspan.unwrap_or(1), raw.rowspan.unwrap_or(1));
    if columns == 0 || rows == 0 {
        return Err("colspan and rowspan begin with 1".to_owned());
    }
    Ok(Cell { column: 0, columns, rows, content, format: raw.format, bold: raw.bold.unwrap_or(false), align: raw.align })
}

/// A file keeps formulas in English with commas; what Excel shows in another language would spoil it.
fn formula(text: String) -> Result<String, String> {
    let text = clean(text)?;
    let body = text.trim().strip_prefix('=').ok_or("a formula begins with =")?;
    let (mut quoted, mut depth) = (false, 0_i32);
    let mut name = String::new();
    for c in body.chars() {
        match c {
            '"' | '\'' => quoted = !quoted,
            _ if quoted => continue,
            '(' => {
                if !name.is_ascii() {
                    return Err(format!("function '{name}': names of functions are written in English (SUM, ROUND, IF)"));
                }
                depth += 1;
            }
            ')' => depth -= 1,
            ';' => return Err("arguments of functions are separated by a comma and not by a semicolon".to_owned()),
            _ => {}
        }
        if c.is_alphabetic() || c == '.' { name.push(c) } else { name.clear() }
        if depth < 0 {
            return Err("the formula has an extra closing bracket".to_owned());
        }
    }
    if quoted || depth != 0 || body.trim().is_empty() {
        return Err("the formula is not finished: check the brackets and quotes".to_owned());
    }
    // The writer marks newer functions itself, but leaves alone a formula in which one is already marked.
    Ok(text.trim().replace("_xlfn.", "").replace("_xlws.", ""))
}

fn picture(path: &str, width_mm: Option<f64>, align: Option<Align>, text_mm: f64) -> Result<Picture, String> {
    let path = crate::args::local(path.to_owned(), "picture").map_err(|_| "picture needs the full path to a PNG or JPEG on this computer".to_owned())?;
    let bytes = std::fs::read(&path).map_err(|e| format!("the picture could not be opened: {path}: {e}"))?;
    let (kind, pixels) = measure(&bytes).ok_or_else(|| format!("this is neither PNG nor JPEG: {path}"))?;
    // At 150 dots in an inch, but not wider than the text.
    let width = width_mm.unwrap_or_else(|| (f64::from(pixels[0]) / 150.0 * 25.4).min(text_mm));
    if !(width.is_finite() && (5.0..=text_mm + 0.5).contains(&width)) {
        return Err(format!("width_mm is from 5 to {text_mm:.0}"));
    }
    Ok(Picture { bytes, kind, pixels, width_mm: width, align, caption: None })
}

/// The kind of a picture and its size.
fn measure(bytes: &[u8]) -> Option<(&'static str, [u32; 2])> {
    if bytes.starts_with(b"\x89PNG\r\n\x1a\n") {
        let number = |at: usize| Some(u32::from_be_bytes(bytes.get(at..at + 4)?.try_into().ok()?));
        return Some(("png", [number(16)?, number(20)?])).filter(|p| p.1.iter().all(|&v| v > 0));
    }
    if !bytes.starts_with(&[0xFF, 0xD8]) {
        return None;
    }
    let mut at = 2;
    loop {
        let (mark, long) = (*bytes.get(at + 1)?, u16::from_be_bytes([*bytes.get(at + 2)?, *bytes.get(at + 3)?]));
        // Start of frame, but not the tables that share its range.
        if (0xC0..=0xCF).contains(&mark) && ![0xC4, 0xC8, 0xCC].contains(&mark) {
            let number = |i: usize| Some(u32::from(u16::from_be_bytes([*bytes.get(i)?, *bytes.get(i + 1)?])));
            return Some(("jpeg", [number(at + 7)?, number(at + 5)?])).filter(|p| p.1.iter().all(|&v| v > 0));
        }
        at += 2 + usize::from(long);
    }
}
