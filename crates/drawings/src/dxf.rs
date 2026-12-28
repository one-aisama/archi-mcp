//! ASCII DXF into groups. Read here rather than by a library, so that no entity can be skipped unnoticed.

use std::collections::BTreeMap;

use encoding_rs::Encoding;
use opendwg::Version;

use crate::ReadError;
use crate::file::{Block, Document, Entity, Layer, Printing, Sheet, Value, damaged, ORIGINAL};
use crate::{cached, text};

type Pair<'a> = (i32, &'a str);

pub fn read(bytes: &[u8]) -> Result<Document, ReadError> {
    if bytes.starts_with(b"AutoCAD Binary DXF") {
        return Err(ReadError::new("This is a binary DXF. Save the drawing as DWG or as a text (ASCII) DXF."));
    }
    let (content, assumed) = decode(bytes)?;
    let version = header_bytes(bytes, "$ACADVER").and_then(|v| Version::from_magic(v.as_bytes().try_into().ok()?).ok()).unwrap_or(Version::R2018);
    let page = header_bytes(bytes, "$DWGCODEPAGE").map_or(CP1251, |p| page_number(&p.to_ascii_uppercase()));
    let mut document = parse(&pairs(&content)?, (version, page))?;
    document.assumed_code_page = assumed;
    Ok(document)
}

/// What the pictures kept with objects depend on: the version of the format and the number of the code page in it.
type Origin = (Version, u16);

const CP1251: u16 = 29;

fn page_number(name: &str) -> u16 {
    match name.trim_start_matches("ANSI_") {
        "DOS866" => 27,
        "1250" => 28,
        "1251" => CP1251,
        "1253" => 32,
        "1254" => 33,
        "1255" => 34,
        "1256" => 35,
        "1257" => 36,
        "874" => 37,
        "932" => 38,
        "936" => 39,
        "949" => 40,
        "950" => 41,
        "1258" => 44,
        _ => 30,
    }
}

/// The value of a header variable, looked up in the raw bytes (both are plain ASCII).
fn header_bytes(bytes: &[u8], name: &str) -> Option<String> {
    let mut lines = bytes.split(|&b| b == b'\n').map(|l| l.trim_ascii());
    lines.find(|l| *l == name.as_bytes())?;
    lines.next()?;
    lines.next().map(|l| String::from_utf8_lossy(l).into_owned())
}

fn decode(bytes: &[u8]) -> Result<(String, bool), ReadError> {
    let bytes = bytes.strip_prefix(b"\xEF\xBB\xBF").unwrap_or(bytes);
    // Some programs write UTF-8 into old versions; cp1251 Russian text is practically never valid UTF-8.
    if let Ok(text) = std::str::from_utf8(bytes) {
        return Ok((text.to_owned(), false));
    }
    let version = header_bytes(bytes, "$ACADVER").unwrap_or_default();
    if version.as_str() >= "AC1021" {
        return Err(damaged("the text does not read as UTF-8"));
    }
    let page = header_bytes(bytes, "$DWGCODEPAGE").map(|p| p.to_ascii_uppercase());
    let assumed = page.is_none();
    let label = match page.as_deref() {
        None => "windows-1251".to_owned(),
        Some("DOS866") => "ibm866".to_owned(),
        Some(p) => match p.strip_prefix("ANSI_") {
            Some("932") => "shift_jis".to_owned(),
            Some("936") => "gbk".to_owned(),
            Some(n) => format!("windows-{n}"),
            None => p.to_owned(),
        },
    };
    let encoding = Encoding::for_label(label.as_bytes())
        .ok_or_else(|| ReadError::new(format!("Unknown code page of the drawing: {label}.")))?;
    let (text, broken) = encoding.decode_without_bom_handling(bytes);
    if broken {
        return Err(damaged("the text does not read in the code page of the drawing"));
    }
    Ok((text.into_owned(), assumed))
}

fn pairs(content: &str) -> Result<Vec<Pair<'_>>, ReadError> {
    let mut lines = content.split('\n').map(|l| l.trim_end_matches('\r'));
    let mut out = Vec::new();
    loop {
        let Some(code) = lines.next() else { return Err(damaged("there is no end of file, it is cut off")) };
        let code: i32 = code.trim().parse().map_err(|_| damaged(&format!("'{}' stands in place of a group code", code.trim().chars().take(30).collect::<String>())))?;
        let Some(value) = lines.next() else { return Err(damaged("the file is cut off")) };
        if code == 0 && value.trim() == "EOF" {
            return Ok(out);
        }
        if code != 999 {
            out.push((code, value));
        }
    }
}

/// The code of the layers frozen in one window of a sheet: handles in a DXF, here their names.
pub const FROZEN_HERE: i32 = 341;

fn parse(pairs: &[Pair], origin: Origin) -> Result<Document, ReadError> {
    let mut document = Document::default();
    // Names of layers and of blocks by their handles; the tabs of the sheets.
    let mut named: BTreeMap<String, String> = BTreeMap::new();
    let mut originals: Vec<(String, String)> = Vec::new();
    let mut tabs: Vec<Entity> = Vec::new();
    let mut rest = pairs;
    let mut sections = 0;
    while let Some((first, tail)) = rest.split_first() {
        if !(first.0 == 0 && first.1.trim() == "SECTION") {
            return Err(damaged("the beginning of a section was expected"));
        }
        let end = tail.iter().position(|p| p.0 == 0 && p.1.trim() == "ENDSEC").ok_or_else(|| damaged("a section is not closed"))?;
        let body = &tail[..end];
        let name = body.first().filter(|p| p.0 == 2).ok_or_else(|| damaged("a section without a name"))?.1.trim();
        let body = &body[1..];
        match name {
            "HEADER" => {
                let unit = body.windows(2).find(|w| w[0].0 == 9 && w[0].1.trim() == "$INSUNITS");
                document.unit = unit.and_then(|w| w[1].1.trim().parse().ok()).unwrap_or(0);
            }
            "TABLES" => {
                for e in split(body).filter(|e| e.kind == "LAYER" || e.kind == "BLOCK_RECORD") {
                    let Some(name) = e.text(2).map(text::plain) else { continue };
                    if let Some(handle) = e.text(5) {
                        named.insert(handle.trim().to_owned(), name.clone());
                    }
                    if e.kind == "LAYER" {
                        document.layers.push(Layer { name, off: e.flags(62) < 0, frozen: e.flags(70) & 1 == 1 });
                    } else {
                        let mut kept = e.pairs.iter().skip_while(|p| !(p.0 == 1001 && p.1.to_string().trim() == ORIGINAL)).skip(1).take_while(|p| p.0 != 1001);
                        originals.extend(kept.find(|p| p.0 == 1005).map(|p| (name.to_lowercase(), p.1.to_string().trim().to_owned())));
                    }
                }
            }
            "BLOCKS" => blocks(split(body), origin, &mut document.blocks)?,
            "ENTITIES" => document.entities = nest(split(body), origin),
            "OBJECTS" => {
                for e in split(body) {
                    match e.kind.as_str() {
                        "MLINESTYLE" => {
                            if let Some(name) = e.text(2) {
                                document.caps.insert(text::plain(name).to_lowercase(), [16, 256].map(|bit| e.flags(70) & bit != 0));
                            }
                        }
                        "LAYOUT" => tabs.push(e),
                        _ => {}
                    }
                }
            }
            _ => {}
        }
        sections += 1;
        rest = &tail[end + 1..];
    }
    if sections == 0 {
        return Err(damaged("it has no sections at all"));
    }
    document.known_as = originals.into_iter().filter_map(|(name, original)| Some((name, named.get(&original)?.clone()))).collect();
    sheets(&mut document, tabs, &named);
    Ok(document)
}

fn sheets(document: &mut Document, tabs: Vec<Entity>, named: &BTreeMap<String, String>) {
    // The settings of printing come first in a LAYOUT and use the same codes.
    let halves = |mut tab: Entity| {
        let own = tab.pairs.iter().position(|p| p.0 == 100 && p.1.to_string().trim() == "AcDbLayout");
        let own = tab.pairs.split_off(own.unwrap_or(0));
        (printing(&tab), Entity { pairs: own, ..tab })
    };
    let mut tabs: Vec<(Printing, Entity)> = tabs.into_iter().map(halves).collect();
    tabs.sort_by_key(|(_, t)| t.flags(71));
    // The objects of the sheet that was open stand among those of the model.
    let (open, model) = std::mem::take(&mut document.entities).into_iter().partition(|e| e.flags(67) == 1);
    document.entities = model;
    let mut open: Vec<Entity> = open;
    for (printing, tab) in &tabs {
        let block = tab.text(330).and_then(|h| named.get(h.trim())).map(|n| n.to_lowercase()).unwrap_or_default();
        if !block.starts_with("*paper_space") {
            continue;
        }
        let mut entities = document.blocks.remove(&block).map(|b| b.entities).unwrap_or_default();
        if block == "*paper_space" {
            entities.append(&mut open);
        }
        entities.retain(|e| !(e.kind == "VIEWPORT" && e.flags(69) == 1));
        for e in entities.iter_mut().filter(|e| e.kind == "VIEWPORT") {
            for (_, value) in e.pairs.iter_mut().filter(|p| p.0 == 331 || p.0 == FROZEN_HERE) {
                if let Some(name) = named.get(value.to_string().trim()) {
                    *value = name.as_str().into();
                }
            }
            e.pairs.iter_mut().filter(|p| p.0 == 331).for_each(|p| p.0 = FROZEN_HERE);
        }
        if !entities.is_empty() {
            document.sheets.push(Sheet::new(text::plain(tab.text(1).unwrap_or_default()), printing, entities));
        }
    }
}

fn printing(settings: &Entity) -> Printing {
    let number = |code: i32| settings.number(code).ok().flatten().unwrap_or(0.0);
    Printing {
        margins: [40, 41, 42, 43].map(number),
        size: [44, 45].map(number),
        origin: [46, 47].map(number),
        turned: settings.flags(73),
        inches: settings.flags(72) == 0,
        scale: [142, 143].map(number),
        whole: settings.flags(74) == 5,
    }
}

fn split<'a>(body: &'a [Pair<'a>]) -> impl Iterator<Item = Entity> + 'a {
    let mut rest = body;
    std::iter::from_fn(move || {
        while rest.first().is_some_and(|p| p.0 != 0) {
            rest = &rest[1..];
        }
        let (first, tail) = rest.split_first()?;
        let end = tail.iter().position(|p| p.0 == 0).unwrap_or(tail.len());
        rest = &tail[end..];
        let pairs = tail[..end].iter().map(|p| (p.0, Value::from(p.1))).collect();
        Some(Entity { kind: first.1.trim().to_owned(), pairs, children: Vec::new() })
    })
}

/// Puts vertices and attributes inside their owner and takes complex objects apart.
fn nest(flat: impl Iterator<Item = Entity>, origin: Origin) -> Vec<Entity> {
    let mut out: Vec<Entity> = Vec::new();
    let mut open = false;
    for e in flat {
        match e.kind.as_str() {
            "SEQEND" => open = false,
            "VERTEX" | "ATTRIB" if open => {
                if let Some(owner) = out.last_mut() {
                    owner.children.push(e);
                }
            }
            _ => {
                open = e.kind == "POLYLINE" || (e.kind == "INSERT" && e.flags(66) == 1);
                out.push(apart(e, origin));
            }
        }
    }
    out
}

fn apart(mut e: Entity, (version, page): Origin) -> Entity {
    match e.kind.as_str() {
        "ARC_DIMENSION" | "LARGE_RADIAL_DIMENSION" => e.kind = "DIMENSION".to_owned(),
        "MULTILEADER" | "MLEADER" => e.children = leader(&e),
        // A table is drawn by its own block, put at its corner.
        "ACAD_TABLE" if e.text(2).is_some_and(|n| !n.is_empty()) => {
            let along = [e.number(11), e.number(21)].map(|v| v.ok().flatten());
            let turn = if let [Some(x), Some(y)] = along { y.atan2(x).to_degrees() } else { 0.0 };
            let keep = |p: &(i32, Value)| matches!(p.0, 8 | 10 | 20 | 60 | 210 | 220 | 230);
            let mut insert = Entity::new("INSERT").with(2, e.text(2).unwrap_or_default()).with(50, turn);
            let mut seen = Vec::new();
            for p in e.pairs.iter().filter(|p| keep(p)) {
                if !seen.contains(&p.0) {
                    seen.push(p.0);
                    insert.pairs.push(p.clone());
                }
            }
            return insert;
        }
        "LINE" | "LWPOLYLINE" | "POLYLINE" | "ARC" | "CIRCLE" | "ELLIPSE" | "SPLINE" | "TEXT" | "MTEXT" | "INSERT" | "DIMENSION" | "HATCH" | "MLINE" => {}
        _ => {
            if let Some(bytes) = graphics(&e) {
                e.children = cached::entities(&bytes, version, page).unwrap_or_default();
            }
        }
    }
    e
}

/// The picture kept with an object: the length, then the bytes in hexadecimal lines.
fn graphics(e: &Entity) -> Option<Vec<u8>> {
    let start = e.pairs.windows(2).position(|w| matches!(w[0].0, 92 | 160) && w[1].0 == 310)?;
    let mut out = Vec::new();
    for (_, value) in e.pairs[start + 1..].iter().take_while(|p| p.0 == 310) {
        let Value::Text(hex) = value else { return None };
        let hex = hex.trim().as_bytes();
        for pair in hex.chunks(2) {
            out.push(u8::from_str_radix(std::str::from_utf8(pair).ok()?, 16).ok()?);
        }
    }
    Some(out)
}

/// The words and the lines of a multileader. Its data stands in named braces inside one another.
fn leader(e: &Entity) -> Vec<Entity> {
    #[derive(PartialEq)]
    enum In {
        Outside,
        Context,
        Leader,
        Line,
    }
    let mut place = In::Outside;
    let mut text: BTreeMap<i32, Value> = BTreeMap::new();
    let mut lines: Vec<Vec<f64>> = Vec::new();
    let mut shelf: BTreeMap<i32, f64> = BTreeMap::new();
    let mut out = Vec::new();
    // The lines of one leader end where its shelf begins.
    let mut close = |lines: &mut Vec<Vec<f64>>, shelf: &mut BTreeMap<i32, f64>| {
        let end = shelf.get(&10).zip(shelf.get(&20)).map(|(x, y)| [*x, *y]);
        for line in lines.drain(..) {
            let points = line.as_chunks().0.iter().copied().chain(end);
            out.push(points.fold(Entity::new("LEADER"), |e, p| e.at(10, &p)));
        }
        if let (Some(end), Some(x), Some(y), Some(long)) = (end, shelf.get(&11), shelf.get(&21), shelf.get(&40)) {
            out.push(Entity::new("LEADER").at(10, &end).at(10, &[end[0] + x * long, end[1] + y * long]));
        }
        shelf.clear();
    };
    for (code, value) in &e.pairs {
        let word = match value {
            Value::Text(t) => t.trim(),
            Value::Number(_) => "",
        };
        match (code, word) {
            (300, "CONTEXT_DATA{") => place = In::Context,
            (302, "LEADER{") => place = In::Leader,
            (304, "LEADER_LINE{") => {
                place = In::Line;
                lines.push(Vec::new());
            }
            (305, "}") => place = In::Leader,
            (303, "}") => {
                close(&mut lines, &mut shelf);
                place = In::Context;
            }
            (301, "}") => place = In::Outside,
            _ => match place {
                In::Context => drop(text.entry(*code).or_insert_with(|| value.clone())),
                In::Leader => drop(value.number().map(|v| shelf.entry(*code).or_insert(v))),
                In::Line if matches!(code, 10 | 20) => {
                    if let (Some(line), Some(v)) = (lines.last_mut(), value.number()) {
                        line.push(v);
                    }
                }
                _ => {}
            },
        }
    }
    let number = |code: i32| text.get(&code).and_then(Value::number);
    if let (Some(Value::Text(words)), Some(x), Some(y)) = (text.get(&304), number(12), number(22)) {
        out.push(words_of_leader(words, [x, y], [number(13).unwrap_or(1.0), number(23).unwrap_or(0.0)], number(41).unwrap_or(0.0), number(171).unwrap_or(1.0)));
    }
    out
}

/// The text of a multileader hangs from its top, by the left end, the middle or the right end.
pub fn words_of_leader(words: &str, at: [f64; 2], along: [f64; 2], height: f64, side: f64) -> Entity {
    Entity::new("MTEXT").with(1, words).at(10, &at).at(11, &along).with(40, height).with(71, side.clamp(1.0, 3.0))
}

fn blocks(flat: impl Iterator<Item = Entity>, origin: Origin, out: &mut BTreeMap<String, Block>) -> Result<(), ReadError> {
    let mut current: Option<(String, Block, Vec<Entity>)> = None;
    for e in flat {
        match e.kind.as_str() {
            "BLOCK" => {
                let name = text::plain(e.text(2).ok_or_else(|| damaged("a block without a name"))?);
                let base = [e.or(10, 0.0)?, e.or(20, 0.0)?];
                let external = e.flags(70) & (4 | 8) != 0;
                current = Some((name.to_lowercase(), Block { base, external, entities: Vec::new() }, Vec::new()));
            }
            "ENDBLK" => {
                if let Some((name, mut block, inner)) = current.take() {
                    block.entities = nest(inner.into_iter(), origin);
                    out.insert(name, block);
                }
            }
            _ => {
                if let Some((_, _, inner)) = &mut current {
                    inner.push(e);
                }
            }
        }
    }
    if current.is_some() {
        return Err(damaged("a block is not closed"));
    }
    Ok(())
}
