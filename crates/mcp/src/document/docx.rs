//! A Word file by hand: the few parts that Word needs, and nothing that it could stumble on.

use std::io::{Cursor, Read, Write};

use zip::write::SimpleFileOptions;
use zip::{ZipArchive, ZipWriter};

use super::{Align, Block, Content, FONT, MARGIN_MM, PAGE_MM, Picture, Table};

const TWIPS: f64 = 1440.0 / 25.4;
const EMU: f64 = 36_000.0;
const HEAD: &str = r#"<?xml version="1.0" encoding="UTF-8" standalone="yes"?>"#;
const W: &str = r#"xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships""#;
const RELS: &str = r#"xmlns="http://schemas.openxmlformats.org/package/2006/relationships""#;
const OFFICE: &str = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

fn twips(mm: f64) -> i64 {
    (mm * TWIPS).round() as i64
}

fn escaped(text: &str) -> String {
    text.replace('&', "&amp;").replace('<', "&lt;").replace('>', "&gt;").replace('"', "&quot;")
}

struct Body {
    xml: String,
    /// Every text that is written, in order, to be read back.
    texts: Vec<String>,
    pictures: Vec<(&'static str, Vec<u8>)>,
    /// Every numbered list counts from one.
    lists: usize,
    tables: usize,
    headings: usize,
    unnamed: usize,
}

impl Body {
    fn run(&mut self, text: &str, bold: bool) {
        for (i, line) in text.split('\n').enumerate() {
            if i > 0 {
                self.xml.push_str("<w:r><w:br/></w:r>");
            }
            for (j, piece) in line.split('\t').enumerate() {
                if j > 0 {
                    self.xml.push_str("<w:r><w:tab/></w:r>");
                }
                if piece.is_empty() {
                    continue;
                }
                let weight = if bold { "<w:rPr><w:b/></w:rPr>" } else { "" };
                self.xml += &format!("<w:r>{weight}<w:t xml:space=\"preserve\">{}</w:t></w:r>", escaped(piece));
                self.texts.push(piece.to_owned());
            }
        }
    }

    fn paragraph(&mut self, properties: &str, text: &str, bold: bool) {
        self.xml += &format!("<w:p><w:pPr>{properties}</w:pPr>");
        self.run(text, bold);
        self.xml.push_str("</w:p>");
    }

    /// A field of Word with what it shows until Word counts it anew.
    fn field(&mut self, instruction: &str, shown: &str) {
        self.xml += &format!("<w:r><w:fldChar w:fldCharType=\"begin\"/></w:r><w:r><w:instrText xml:space=\"preserve\"> {instruction} </w:instrText></w:r><w:r><w:fldChar w:fldCharType=\"separate\"/></w:r>");
        self.run(shown, false);
        self.xml.push_str("<w:r><w:fldChar w:fldCharType=\"end\"/></w:r>");
    }

    /// `Table 1. …`, numbered by Word, so that a person may add more.
    fn caption(&mut self, word: &str, number: usize, text: &str, properties: &str) {
        self.xml += &format!("<w:p><w:pPr><w:pStyle w:val=\"Caption\"/>{properties}</w:pPr>");
        self.run(&format!("{word} "), false);
        self.field(&format!("SEQ {word} \\* ARABIC"), &number.to_string());
        self.run(&format!(". {text}"), false);
        self.xml.push_str("</w:p>");
    }

    /// The names of the headings, each a link to it; page numbers come when Word updates the field.
    fn contents(&mut self, headings: &[(u8, &str)]) {
        self.xml.push_str("<w:p><w:r><w:fldChar w:fldCharType=\"begin\" w:dirty=\"true\"/></w:r><w:r><w:instrText xml:space=\"preserve\"> TOC \\o \"1-3\" \\h \\z \\u </w:instrText></w:r><w:r><w:fldChar w:fldCharType=\"separate\"/></w:r></w:p>");
        for (i, (level, text)) in headings.iter().enumerate() {
            self.xml += &format!("<w:p><w:pPr><w:pStyle w:val=\"TOC{level}\"/></w:pPr><w:hyperlink w:anchor=\"_Toc{}\">", i + 1);
            self.run(text, false);
            self.xml.push_str("</w:hyperlink></w:p>");
        }
        self.xml.push_str("<w:p><w:r><w:fldChar w:fldCharType=\"end\"/></w:r></w:p>");
    }

    fn table(&mut self, t: &Table) {
        if let Some(caption) = &t.caption {
            self.tables += 1;
            self.caption("Table", self.tables, caption, "<w:keepNext/>");
        }
        let total: f64 = t.columns_mm.iter().sum();
        let edge = |name: &str| format!("<w:{name} w:val=\"single\" w:sz=\"4\" w:space=\"0\" w:color=\"000000\"/>");
        let borders: String = ["top", "left", "bottom", "right", "insideH", "insideV"].map(edge).concat();
        self.xml += &format!("<w:tbl><w:tblPr><w:tblW w:w=\"{}\" w:type=\"dxa\"/><w:tblBorders>{borders}</w:tblBorders><w:tblLayout w:type=\"fixed\"/></w:tblPr><w:tblGrid>", twips(total));
        for &w in &t.columns_mm {
            self.xml += &format!("<w:gridCol w:w=\"{}\"/>", twips(w));
        }
        self.xml.push_str("</w:tblGrid>");
        // For each column the cell from above that still goes on: rows left and its width in columns.
        let mut down: Vec<(usize, usize)> = vec![(0, 0); t.columns_mm.len()];
        for (r, row) in t.rows.iter().enumerate() {
            let header = r < t.header_rows;
            self.xml.push_str("<w:tr><w:trPr><w:cantSplit/>");
            if header {
                self.xml.push_str("<w:tblHeader/>");
            }
            self.xml.push_str("</w:trPr>");
            let mut column = 0;
            let mut next = row.iter().peekable();
            while column < t.columns_mm.len() {
                if let Some(cell) = next.next_if(|c| c.column == column) {
                    let merge = if cell.rows > 1 { "<w:vMerge w:val=\"restart\"/>" } else { "" };
                    self.open_cell(&t.columns_mm[column..column + cell.columns], merge);
                    let (text, number) = match &cell.content {
                        Content::Text(s) => (s.clone(), false),
                        Content::Number(n) => (shown(*n, cell.format.as_deref()), true),
                        _ => (String::new(), false),
                    };
                    let usual = if header { Align::Center } else if number { Align::Right } else { Align::Left };
                    let properties = format!("<w:spacing w:after=\"0\" w:line=\"240\" w:lineRule=\"auto\"/>{}", aligned(cell.align.unwrap_or(usual)));
                    self.paragraph(&properties, &text, cell.bold || header);
                    self.xml.push_str("</w:tc>");
                    down[column] = (cell.rows - 1, cell.columns);
                    column += cell.columns;
                } else {
                    let (_, columns) = down[column];
                    self.open_cell(&t.columns_mm[column..column + columns], "<w:vMerge/>");
                    self.xml.push_str("<w:p/></w:tc>");
                    down[column].0 -= 1;
                    column += columns;
                }
            }
            self.xml.push_str("</w:tr>");
        }
        self.xml.push_str("</w:tbl>");
    }

    fn open_cell(&mut self, widths: &[f64], merge: &str) {
        let span = if widths.len() > 1 { format!("<w:gridSpan w:val=\"{}\"/>", widths.len()) } else { String::new() };
        self.xml += &format!("<w:tc><w:tcPr><w:tcW w:w=\"{}\" w:type=\"dxa\"/>{span}{merge}<w:vAlign w:val=\"center\"/></w:tcPr>", twips(widths.iter().sum()));
    }

    fn picture(&mut self, picture: &Picture) {
        let Picture { bytes, kind, pixels, width_mm, align, caption } = picture;
        let (kind, width_mm, align) = (*kind, *width_mm, align.unwrap_or(Align::Center));
        let kept = if caption.is_some() { "<w:keepNext/>" } else { "" };
        self.pictures.push((kind, bytes.to_vec()));
        let n = self.pictures.len();
        let (cx, cy) = ((width_mm * EMU) as i64, (width_mm * f64::from(pixels[1]) / f64::from(pixels[0]) * EMU) as i64);
        self.xml += &format!(
            "<w:p><w:pPr>{kept}{}</w:pPr><w:r><w:drawing><wp:inline distT=\"0\" distB=\"0\" distL=\"0\" distR=\"0\"><wp:extent cx=\"{cx}\" cy=\"{cy}\"/><wp:docPr id=\"{n}\" name=\"Picture {n}\"/>\
<a:graphic xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\"><a:graphicData uri=\"http://schemas.openxmlformats.org/drawingml/2006/picture\">\
<pic:pic xmlns:pic=\"http://schemas.openxmlformats.org/drawingml/2006/picture\"><pic:nvPicPr><pic:cNvPr id=\"{n}\" name=\"image{n}.{kind}\"/><pic:cNvPicPr/></pic:nvPicPr>\
<pic:blipFill><a:blip r:embed=\"img{n}\"/><a:stretch><a:fillRect/></a:stretch></pic:blipFill>\
<pic:spPr><a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"{cx}\" cy=\"{cy}\"/></a:xfrm><a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom></pic:spPr></pic:pic></a:graphicData></a:graphic></wp:inline></w:drawing></w:r></w:p>",
            aligned(align)
        );
        if let Some(text) = caption {
            // Every picture before this one that has a caption took a number.
            let number = self.pictures.len() - self.unnamed;
            self.caption("Figure", number, text, aligned(align));
        } else {
            self.unnamed += 1;
        }
    }
}

/// A number with as many places as the format asks.
fn shown(n: f64, format: Option<&str>) -> String {
    let places = format.and_then(|f| f.split_once('.')).map(|(_, d)| d.chars().take_while(|c| *c == '0').count());
    places.map_or_else(|| n.to_string(), |p| format!("{n:.p$}"))
}

fn aligned(align: Align) -> &'static str {
    match align {
        Align::Left => "<w:jc w:val=\"left\"/>",
        Align::Center => "<w:jc w:val=\"center\"/>",
        Align::Right => "<w:jc w:val=\"right\"/>",
    }
}

fn styles() -> String {
    let heading = |level: u8, size: u8| {
        format!(
            "<w:style w:type=\"paragraph\" w:styleId=\"Heading{level}\"><w:name w:val=\"heading {level}\"/><w:basedOn w:val=\"Normal\"/><w:next w:val=\"Normal\"/><w:qFormat/>\
<w:pPr><w:keepNext/><w:spacing w:before=\"240\" w:after=\"120\"/><w:outlineLvl w:val=\"{}\"/></w:pPr><w:rPr><w:b/><w:sz w:val=\"{size}\"/><w:szCs w:val=\"{size}\"/></w:rPr></w:style>",
            level - 1
        )
    };
    format!(
        "{HEAD}<w:styles {W}><w:docDefaults><w:rPrDefault><w:rPr><w:rFonts w:ascii=\"{FONT}\" w:hAnsi=\"{FONT}\" w:cs=\"{FONT}\" w:eastAsia=\"{FONT}\"/><w:sz w:val=\"24\"/><w:szCs w:val=\"24\"/><w:lang w:val=\"en-US\"/></w:rPr></w:rPrDefault>\
<w:pPrDefault><w:pPr><w:spacing w:after=\"120\"/></w:pPr></w:pPrDefault></w:docDefaults><w:style w:type=\"paragraph\" w:default=\"1\" w:styleId=\"Normal\"><w:name w:val=\"Normal\"/><w:qFormat/></w:style>{}{}{}</w:styles>",
        heading(1, 32),
        heading(2, 28),
        heading(3, 24) + &others()
    )
}

/// The caption, the lines of the table of contents and the header with the footer.
fn others() -> String {
    let style = |id: &str, name: &str, paragraph: &str| format!("<w:style w:type=\"paragraph\" w:styleId=\"{id}\"><w:name w:val=\"{name}\"/><w:basedOn w:val=\"Normal\"/><w:next w:val=\"Normal\"/><w:pPr>{paragraph}</w:pPr></w:style>");
    let contents = |level: u8| style(&format!("TOC{level}"), &format!("toc {level}"), &format!("<w:tabs><w:tab w:val=\"right\" w:leader=\"dot\" w:pos=\"9060\"/></w:tabs><w:spacing w:after=\"40\"/><w:ind w:left=\"{}\"/>", u32::from(level - 1) * 240));
    style("Caption", "caption", "") + &contents(1) + &contents(2) + &contents(3)
}

/// The first is the list with dots; every numbered list has its own number after it.
fn numbering(lists: usize) -> String {
    let level = |format: &str, text: &str| {
        format!("<w:lvl w:ilvl=\"0\"><w:start w:val=\"1\"/><w:numFmt w:val=\"{format}\"/><w:lvlText w:val=\"{text}\"/><w:lvlJc w:val=\"left\"/><w:pPr><w:ind w:left=\"720\" w:hanging=\"360\"/></w:pPr></w:lvl>")
    };
    let mut out = format!("{HEAD}<w:numbering {W}><w:abstractNum w:abstractNumId=\"0\">{}</w:abstractNum><w:abstractNum w:abstractNumId=\"1\">{}</w:abstractNum>", level("bullet", "•"), level("decimal", "%1."));
    out.push_str("<w:num w:numId=\"1\"><w:abstractNumId w:val=\"0\"/></w:num>");
    for i in 0..lists {
        out += &format!("<w:num w:numId=\"{}\"><w:abstractNumId w:val=\"1\"/><w:lvlOverride w:ilvl=\"0\"><w:startOverride w:val=\"1\"/></w:lvlOverride></w:num>", i + 2);
    }
    out + "</w:numbering>"
}

pub fn write(blocks: &[Block], header: Option<&str>, landscape: bool) -> Result<(Vec<u8>, Vec<String>), String> {
    let mut body = Body { xml: String::new(), texts: Vec::new(), pictures: Vec::new(), lists: 0, tables: 0, headings: 0, unnamed: 0 };
    let headings: Vec<(u8, &str)> = blocks.iter().filter_map(|b| if let Block::Heading { level, text } = b { Some((*level, text.as_str())) } else { None }).collect();
    let mut after_table = false;
    for block in blocks {
        // Two tables in a row would be joined into one.
        if after_table && matches!(block, Block::Table(t) if t.caption.is_none()) {
            body.xml.push_str("<w:p/>");
        }
        after_table = matches!(block, Block::Table(_));
        match block {
            Block::Heading { level, text } => {
                body.headings += 1;
                let id = body.headings;
                body.xml += &format!("<w:p><w:pPr><w:pStyle w:val=\"Heading{level}\"/></w:pPr><w:bookmarkStart w:id=\"{id}\" w:name=\"_Toc{id}\"/>");
                body.run(text, false);
                body.xml += &format!("<w:bookmarkEnd w:id=\"{id}\"/></w:p>");
            }
            Block::Contents => body.contents(&headings),
            Block::Text { text, bold, align } => body.paragraph(align.map_or("<w:jc w:val=\"both\"/>", aligned), text, *bold),
            Block::List { items, numbered } => {
                let number = if *numbered {
                    body.lists += 1;
                    body.lists + 1
                } else {
                    1
                };
                for item in items {
                    body.paragraph(&format!("<w:numPr><w:ilvl w:val=\"0\"/><w:numId w:val=\"{number}\"/></w:numPr>"), item, false);
                }
            }
            Block::Table(t) => body.table(t),
            Block::Picture(p) => body.picture(p),
            Block::Sheet(_) => {}
        }
    }
    if after_table {
        body.xml.push_str("<w:p/>");
    }
    let (w, h) = (PAGE_MM[usize::from(landscape)], PAGE_MM[usize::from(!landscape)]);
    let turned = if landscape { " w:orient=\"landscape\"" } else { "" };
    let m = MARGIN_MM;
    let document = format!(
        "{HEAD}<w:document {W} xmlns:wp=\"http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing\"><w:body>{}<w:sectPr>{}<w:footerReference w:type=\"default\" r:id=\"footer\"/><w:pgSz w:w=\"{}\" w:h=\"{}\"{turned}/>\
<w:pgMar w:top=\"{}\" w:right=\"{}\" w:bottom=\"{}\" w:left=\"{}\" w:header=\"708\" w:footer=\"708\" w:gutter=\"0\"/></w:sectPr></w:body></w:document>",
        body.xml,
        if header.is_some() { "<w:headerReference w:type=\"default\" r:id=\"header\"/>" } else { "" },
        twips(w),
        twips(h),
        twips(m.top),
        twips(m.right),
        twips(m.bottom),
        twips(m.left)
    );
    let types = format!(
        "{HEAD}<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>\
<Default Extension=\"xml\" ContentType=\"application/xml\"/><Default Extension=\"png\" ContentType=\"image/png\"/><Default Extension=\"jpeg\" ContentType=\"image/jpeg\"/>\
<Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/>\
<Override PartName=\"/word/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml\"/>\
<Override PartName=\"/word/numbering.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.numbering+xml\"/>\
<Override PartName=\"/word/footer.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.footer+xml\"/>{}</Types>",
        if header.is_some() { "<Override PartName=\"/word/header.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.header+xml\"/>" } else { "" }
    );
    let root = format!("{HEAD}<Relationships {RELS}><Relationship Id=\"rId1\" Type=\"{OFFICE}/officeDocument\" Target=\"word/document.xml\"/></Relationships>");
    let mut links = format!("{HEAD}<Relationships {RELS}><Relationship Id=\"styles\" Type=\"{OFFICE}/styles\" Target=\"styles.xml\"/><Relationship Id=\"numbering\" Type=\"{OFFICE}/numbering\" Target=\"numbering.xml\"/>");
    for (i, (kind, _)) in body.pictures.iter().enumerate() {
        links += &format!("<Relationship Id=\"img{0}\" Type=\"{OFFICE}/image\" Target=\"media/image{0}.{kind}\"/>", i + 1);
    }
    links += &format!("<Relationship Id=\"footer\" Type=\"{OFFICE}/footer\" Target=\"footer.xml\"/>");
    if header.is_some() {
        links += &format!("<Relationship Id=\"header\" Type=\"{OFFICE}/header\" Target=\"header.xml\"/>");
    }
    links.push_str("</Relationships>");
    // The header and the footer are written as the body is, to be read back with it.
    let mut aside = Body { xml: String::new(), texts: Vec::new(), pictures: Vec::new(), lists: 0, tables: 0, headings: 0, unnamed: 0 };
    aside.paragraph(aligned(Align::Right), header.unwrap_or_default(), false);
    let head = format!("{HEAD}<w:hdr {W}>{}</w:hdr>", std::mem::take(&mut aside.xml));
    aside.xml += &format!("<w:p><w:pPr>{}</w:pPr>", aligned(Align::Center));
    aside.field("PAGE", "1");
    let foot = format!("{HEAD}<w:ftr {W}>{}</w:p></w:ftr>", aside.xml);

    let mut zip = ZipWriter::new(Cursor::new(Vec::new()));
    let mut part = |name: &str, bytes: &[u8]| -> Result<(), String> {
        zip.start_file(name, SimpleFileOptions::default()).map_err(|e| e.to_string())?;
        zip.write_all(bytes).map_err(|e| e.to_string())
    };
    part("[Content_Types].xml", types.as_bytes())?;
    part("_rels/.rels", root.as_bytes())?;
    part("word/document.xml", document.as_bytes())?;
    part("word/styles.xml", styles().as_bytes())?;
    part("word/numbering.xml", numbering(body.lists).as_bytes())?;
    part("word/footer.xml", foot.as_bytes())?;
    if header.is_some() {
        part("word/header.xml", head.as_bytes())?;
    }
    part("word/_rels/document.xml.rels", links.as_bytes())?;
    for (i, (kind, bytes)) in body.pictures.iter().enumerate() {
        part(&format!("word/media/image{}.{kind}", i + 1), bytes)?;
    }
    let bytes = zip.finish().map_err(|e| e.to_string())?.into_inner();
    Ok((bytes, body.texts))
}

/// The written file is opened anew: every XML part is well formed and the texts are there in their order.
pub fn verify(bytes: &[u8], texts: &[String]) -> Result<(), String> {
    let mut zip = ZipArchive::new(Cursor::new(bytes)).map_err(|e| e.to_string())?;
    let mut document = String::new();
    for i in 0..zip.len() {
        let mut file = zip.by_index(i).map_err(|e| e.to_string())?;
        let name = file.name().map_err(|e| e.to_string())?.into_owned();
        if !name.ends_with(".xml") && !name.ends_with(".rels") {
            continue;
        }
        let mut xml = String::new();
        file.read_to_string(&mut xml).map_err(|e| e.to_string())?;
        let mut reader = quick_xml::Reader::from_str(&xml);
        loop {
            match reader.read_event() {
                Ok(quick_xml::events::Event::Eof) => break,
                Ok(_) => {}
                Err(e) => return Err(format!("{name}: {e}")),
            }
        }
        if name == "word/document.xml" {
            document = xml;
        }
    }
    let read: Vec<String> = document
        .split("<w:t xml:space=\"preserve\">")
        .skip(1)
        .filter_map(|rest| rest.split_once("</w:t>"))
        .map(|(t, _)| t.replace("&lt;", "<").replace("&gt;", ">").replace("&quot;", "\"").replace("&amp;", "&"))
        .collect();
    if read != texts { Err("the texts in the file are not the ones that were given".to_owned()) } else { Ok(()) }
}
