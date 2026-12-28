//! An Excel file: blocks go down the sheet one row after another, so that the address of every cell is known before.

use std::io::Cursor;

use calamine::{Data, Reader, Xlsx};
use rust_xlsxwriter::{Format, FormatAlign, FormatBorder, Formula, Image, Workbook, Worksheet, XlsxError};
use serde::Serialize;

use super::{Align, Block, Content, FONT, MARGIN_MM, Picture, Table};

/// Height of a usual row, millimetres, and width of a digit of the usual font.
const ROW_MM: f64 = 5.3;
const DIGIT_MM: f64 = 1.95;
const TEXT_SIZE: f64 = 11.0;
const MAX_WIDTH_CHARS: f64 = 250.0;

#[derive(Serialize)]
pub struct Place {
    sheet: String,
    /// Where its first cell stands: `A3`.
    at: String,
    rows: usize,
    columns: usize,
}

pub struct Expected {
    sheet: String,
    row: u32,
    column: u16,
    what: Wanted,
}

enum Wanted {
    Text(String),
    Number(f64),
    Formula(String),
}

#[derive(Default)]
pub struct Places {
    pub tables: Vec<Place>,
    pub cells: Vec<Expected>,
}

fn address(row: u32, column: u16) -> String {
    let mut letters = String::new();
    let mut n = u32::from(column) + 1;
    while n > 0 {
        letters.insert(0, char::from(b'A' + ((n - 1) % 26) as u8));
        n = (n - 1) / 26;
    }
    format!("{letters}{}", row + 1)
}

fn plain() -> Format {
    Format::new().set_font_name(FONT).set_font_size(TEXT_SIZE)
}

struct Page {
    sheet: Worksheet,
    name: String,
    row: u32,
    /// The widest that each column is asked to be, millimetres.
    widths: Vec<f64>,
}

impl Page {
    fn new(name: &str, header: Option<&str>, landscape: bool) -> Result<Self, XlsxError> {
        let mut sheet = Worksheet::new();
        sheet.set_name(name)?;
        // A viewer that does not compute shows nothing rather than a false zero.
        sheet.set_formula_result_default("");
        let inches = |mm: f64| mm / 25.4;
        let m = MARGIN_MM;
        sheet.set_paper_size(9);
        sheet.set_margins(inches(m.left), inches(m.right), inches(m.top), inches(m.bottom), 0.3, 0.3);
        sheet.set_print_fit_to_pages(1, 0);
        // `&` begins a code of Excel.
        if let Some(text) = header {
            sheet.set_header(format!("&R{}", text.replace('&', "&&")));
        }
        sheet.set_footer("&CPage &P of &N");
        if landscape {
            sheet.set_landscape();
        }
        Ok(Page { sheet, name: name.to_owned(), row: 0, widths: Vec::new() })
    }

    fn line(&mut self, text: &str, format: &Format, cells: &mut Vec<Expected>) -> Result<(), XlsxError> {
        self.sheet.write_string_with_format(self.row, 0, text, format)?;
        cells.push(Expected { sheet: self.name.clone(), row: self.row, column: 0, what: Wanted::Text(text.to_owned()) });
        self.row += 1;
        Ok(())
    }

    fn table(&mut self, t: &Table, places: &mut Places) -> Result<(), XlsxError> {
        places.tables.push(Place { sheet: self.name.clone(), at: address(self.row, 0), rows: t.rows.len(), columns: t.columns_mm.len() });
        if self.widths.len() < t.columns_mm.len() {
            self.widths.resize(t.columns_mm.len(), 0.0);
        }
        for (have, &want) in self.widths.iter_mut().zip(&t.columns_mm) {
            *have = have.max(want);
        }
        let first = self.row;
        for (r, row) in t.rows.iter().enumerate() {
            let header = r < t.header_rows;
            let at = first + r as u32;
            for cell in row {
                let column = cell.column as u16;
                let number = matches!(cell.content, Content::Number(_) | Content::Formula(_));
                let usual = if header { Align::Center } else if number { Align::Right } else { Align::Left };
                let align = match cell.align.unwrap_or(usual) {
                    Align::Left => FormatAlign::Left,
                    Align::Center => FormatAlign::Center,
                    Align::Right => FormatAlign::Right,
                };
                let mut format = plain().set_border(FormatBorder::Thin).set_align(align).set_align(FormatAlign::VerticalCenter).set_text_wrap();
                if header || cell.bold {
                    format = format.set_bold();
                }
                if let Some(f) = &cell.format {
                    format = format.set_num_format(f);
                }
                if cell.columns > 1 || cell.rows > 1 {
                    self.sheet.merge_range(at, column, at + cell.rows as u32 - 1, column + cell.columns as u16 - 1, "", &format)?;
                }
                let what = match &cell.content {
                    Content::Empty => {
                        if cell.columns == 1 && cell.rows == 1 {
                            self.sheet.write_blank(at, column, &format)?;
                        }
                        None
                    }
                    Content::Text(s) => {
                        self.sheet.write_string_with_format(at, column, s, &format)?;
                        Some(Wanted::Text(s.clone()))
                    }
                    Content::Number(n) => {
                        self.sheet.write_number_with_format(at, column, *n, &format)?;
                        Some(Wanted::Number(*n))
                    }
                    Content::Formula(f) => {
                        self.sheet.write_formula_with_format(at, column, Formula::new(f), &format)?;
                        Some(Wanted::Formula(f.trim_start_matches('=').to_owned()))
                    }
                };
                places.cells.extend(what.map(|what| Expected { sheet: self.name.clone(), row: at, column, what }));
            }
        }
        self.row += t.rows.len() as u32;
        Ok(())
    }

    fn finish(mut self, book: &mut Workbook) -> Result<(), XlsxError> {
        for (i, mm) in self.widths.iter().enumerate() {
            self.sheet.set_column_width(i as u16, (mm / DIGIT_MM).min(MAX_WIDTH_CHARS))?;
        }
        book.push_worksheet(self.sheet);
        Ok(())
    }
}

fn filled(blocks: &[Block], header: Option<&str>, landscape: bool, places: &mut Places) -> Result<Vec<u8>, XlsxError> {
    let mut book = Workbook::new();
    let mut page: Option<Page> = None;
    let (mut tables, mut pictures) = (0, 0);
    for block in blocks {
        if let Block::Sheet(name) = block {
            if let Some(done) = page.take() {
                done.finish(&mut book)?;
            }
            page = Some(Page::new(name, header, landscape)?);
            continue;
        }
        let page = match &mut page {
            Some(p) => p,
            empty => empty.insert(Page::new("Sheet1", header, landscape)?),
        };
        match block {
            Block::Heading { level, text } => {
                let size = [14.0, 12.0, TEXT_SIZE][usize::from(*level) - 1];
                page.line(text, &plain().set_bold().set_font_size(size), &mut places.cells)?;
            }
            Block::Text { text, bold, .. } => {
                let format = if *bold { plain().set_bold() } else { plain() };
                page.line(text, &format, &mut places.cells)?;
            }
            Block::List { items, numbered } => {
                for (i, item) in items.iter().enumerate() {
                    let mark = if *numbered { format!("{}.", i + 1) } else { "•".to_owned() };
                    page.line(&format!("{mark} {item}"), &plain(), &mut places.cells)?;
                }
            }
            Block::Table(t) => {
                if let Some(caption) = &t.caption {
                    tables += 1;
                    page.line(&format!("Table {tables}. {caption}"), &plain(), &mut places.cells)?;
                }
                page.table(t, places)?;
            }
            Block::Picture(Picture { bytes, pixels, width_mm, caption, .. }) => {
                let height_mm = width_mm * f64::from(pixels[1]) / f64::from(pixels[0]);
                // Pixels of the screen, 96 in an inch.
                let px = |mm: f64| (mm / 25.4 * 96.0).round() as u32;
                let image = Image::new_from_buffer(bytes)?.set_scale_to_size(px(*width_mm), px(height_mm), false);
                page.sheet.insert_image(page.row, 0, &image)?;
                page.row += (height_mm / ROW_MM).ceil() as u32;
                if let Some(caption) = caption {
                    pictures += 1;
                    page.line(&format!("Figure {pictures}. {caption}"), &plain(), &mut places.cells)?;
                }
            }
            Block::Sheet(_) | Block::Contents => {}
        }
    }
    if let Some(done) = page {
        done.finish(&mut book)?;
    }
    book.save_to_buffer()
}

pub fn write(blocks: &[Block], header: Option<&str>, landscape: bool) -> Result<(Vec<u8>, Places), String> {
    let mut places = Places::default();
    let bytes = filled(blocks, header, landscape, &mut places).map_err(|e| format!("Excel does not take this: {e}"))?;
    Ok((bytes, places))
}

/// Without the marks that newer functions get in the file.
fn unmarked(formula: &str) -> String {
    formula.replace("_xlfn.", "").replace("_xlws.", "")
}

/// The written file is opened anew and every cell is compared with what was asked.
pub fn verify(bytes: &[u8], places: &Places) -> Result<(), String> {
    let mut book: Xlsx<_> = Xlsx::new(Cursor::new(bytes)).map_err(|e| e.to_string())?;
    for name in book.sheet_names() {
        let values = book.worksheet_range(&name).map_err(|e| e.to_string())?;
        let formulas = book.worksheet_formula(&name).map_err(|e| e.to_string())?;
        for cell in places.cells.iter().filter(|c| c.sheet == name) {
            let at = (cell.row, u32::from(cell.column));
            let same = match &cell.what {
                Wanted::Text(t) => matches!(values.get_value(at), Some(Data::String(s)) if s == t),
                Wanted::Number(n) => matches!(values.get_value(at), Some(Data::Float(v)) if v == n),
                Wanted::Formula(f) => formulas.get_value(at).is_some_and(|have| unmarked(have) == unmarked(f)),
            };
            if !same {
                return Err(format!("on the sheet '{name}' the cell {} is not the one that was given", address(cell.row, cell.column)));
            }
        }
    }
    Ok(())
}
