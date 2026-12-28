//! `drawing_read`: an overview of a drawing, its walls, all that lies on chosen layers, tables, heights, or where some words
//! stand. `drawing_view`: a picture of it.

mod papers;

use std::collections::BTreeMap;

use archi_core::model::{Layer, Opening, Wall};
use archi_drawings::{Axis, Extents, Marked, PictureRequest, Request, Scope, Shape, Unclear, find, objects, overview, picture, read_plan};
use serde_json::{Value, json};

pub use papers::section;

use crate::args::Args;
use crate::reply::{Paged, Refusal, Reply, picture_file, unknown_values};
use crate::server::{Archi, aside};

/// Places of one remark that are listed; the others are on the picture.
const PLACES: usize = 10;

/// What a call of `drawing_read` asks for.
enum Job {
    Overview,
    Find(String),
    Walls(Box<Request>),
    Objects { layers: Vec<String>, blocks: Vec<String> },
    /// All of them, or the one with this number.
    Tables(Option<usize>),
    Heights,
}

pub async fn read(mut args: Args) -> Result<Reply, Refusal> {
    let path = file(args.required_path("path")?, "path")?;
    let offset = args.offset()?;
    let scope = Scope { area_mm: args.read("area_mm")?, sheet: args.text("sheet")?, mm_per_unit: args.read("mm_per_unit")? };
    let job = job(&mut args, &scope)?;
    aside(move || match &job {
        Job::Overview => describe(&path, &scope, offset),
        Job::Find(words) => texts(&path, words, &scope, offset),
        Job::Walls(request) => walls(&path, request, offset),
        Job::Objects { layers, blocks } => exactly(&path, layers, blocks, &scope, offset),
        Job::Tables(number) => papers::papers(&path, *number, &scope, offset),
        Job::Heights => papers::levels(&path, &scope),
    })
    .await
}

fn job(args: &mut Args, scope: &Scope) -> Result<Job, Refusal> {
    let (words, layers, blocks) = (args.text("find")?, args.texts("layers")?.unwrap_or_default(), args.texts("blocks")?.unwrap_or_default());
    let walls = Request { area_mm: scope.area_mm, mm_per_unit: scope.mm_per_unit, ..request(args)? };
    let table = args.whole("table", 1, 100_000)?.map(|n| n as usize);
    let what = match args.text("what")?.as_deref() {
        None if table.is_some() => Some(Job::Tables(table)),
        None => None,
        Some("tables") => Some(Job::Tables(table)),
        Some("heights") => Some(Job::Heights),
        Some(other) => return Err(Refusal::at(format!("The field 'what' has to be tables or heights, not '{other}'"), "what")),
    };
    if [words.is_some(), !layers.is_empty(), has_layers(&walls), what.is_some()].into_iter().filter(|&asked| asked).count() > 1 {
        return Err(Refusal::at("One thing per call: find looks for texts, wall_layers reads walls, layers gives exactly everything on the layers, what gives tables or level marks", "layers"));
    }
    if let Some(job) = what {
        return Ok(job);
    }
    if !blocks.is_empty() && layers.is_empty() {
        return Err(Refusal::at("The field 'blocks' opens blocks on the layers from layers: name the layers", "layers"));
    }
    if has_layers(&walls) && scope.sheet.is_some() {
        return Err(Refusal::at("Walls are read in the model and not on a sheet: in place of sheet give area_mm from the window of this sheet", "sheet"));
    }
    Ok(match words {
        Some(words) => Job::Find(words),
        None if has_layers(&walls) => Job::Walls(Box::new(walls)),
        None if !layers.is_empty() => Job::Objects { layers, blocks },
        None => Job::Overview,
    })
}

fn request(args: &mut Args) -> Result<Request, Refusal> {
    let usual = Request::default();
    Ok(Request {
        wall_layers: args.texts("wall_layers")?.unwrap_or_default(),
        wall_hatches: args.read("wall_hatches")?.unwrap_or_default(),
        opening_layers: args.texts("opening_layers")?.unwrap_or_default(),
        min_thickness_mm: args.read("min_thickness_mm")?.unwrap_or(usual.min_thickness_mm),
        max_thickness_mm: args.read("max_thickness_mm")?.unwrap_or(usual.max_thickness_mm),
        elevation_mm: args.read("elevation_mm")?,
        storey: args.read("storey")?,
        section: section(args.read("section")?, "section")?,
        ..usual
    })
}

fn has_layers(request: &Request) -> bool {
    !request.wall_layers.is_empty() || !request.wall_hatches.is_empty() || !request.opening_layers.is_empty()
}

/// The drawing as a picture; with layers of walls also what was recognised in it.
pub async fn view(archi: &Archi, mut args: Args) -> Result<Reply, Refusal> {
    let path = file(args.required_path("path")?, "path")?;
    let (area_mm, mm_per_unit): (Option<Extents>, _) = (args.read("area_mm")?, args.read("mm_per_unit")?);
    let walls = Request { area_mm, mm_per_unit, ..request(&mut args)? };
    let mut request = PictureRequest {
        layers: args.texts("layers")?.unwrap_or_default(),
        area_mm: args.read("zoom_mm")?.or(area_mm),
        sheet: args.text("sheet")?,
        mm_per_unit,
        ..PictureRequest::default()
    };
    if let Some(width) = args.whole("width_px", 400, 4000)? {
        request.width_px = width as u32;
    }
    request.walls = has_layers(&walls).then_some(walls);
    let file = picture_file(&archi.out);
    aside(move || {
        let mut drawn = picture(&path, &request).map_err(|e| refused(e.message))?;
        let png = std::mem::take(&mut drawn.png);
        let mut data = json!({ "width_px": drawn.width_px, "height_px": drawn.height_px, "area_mm": drawn.area_mm, "mm_per_px": drawn.mm_per_px, "colours": drawn.colours });
        if request.walls.is_some() {
            (data["walls"], data["unclear"]) = (drawn.walls.into(), remarks(&drawn.unclear));
        }
        let mut reply = Reply::new(data);
        reply.missing = drawn.notes;
        match std::fs::create_dir_all(file.parent().expect("a folder")).and_then(|()| std::fs::write(&file, &png)) {
            Ok(()) => drop(reply.data.insert("path".into(), json!(file))),
            Err(e) => reply.missing(format!("The picture file was not saved: {e}")),
        }
        if request.walls.is_some() {
            reply.next("Blue is the walls that were understood, orange the openings, green the rooms with their areas, purple the columns, with the same numbers as in drawing_read with the same area_mm; a thick blue line is the street side; the number at a red circle is the remark n in unclear. Compare with the lines of the drawing");
        } else if request.sheet.is_none() {
            reply.next("To see which walls and openings are understood, repeat with wall_layers and opening_layers");
        }
        reply.next("For a larger view make the same call with zoom_mm. Take sizes from drawing_read and not from the picture");
        reply.image = Some(png);
        Ok(reply)
    })
    .await
}

/// The path of a drawing that is there.
pub fn file(path: String, field: &str) -> Result<String, Refusal> {
    let name = path.to_lowercase();
    if ![".dwg", ".dxf", ".pdf", ".ifc"].iter().any(|e| name.ends_with(e)) && !known_content(&path) {
        return Err(Refusal::at("DWG, DXF, PDF and IFC files are read", field).next("Ask for another kind of drawing to be saved in one of these formats"));
    }
    if !std::path::Path::new(&path).is_file() {
        return Err(Refusal { code: "not_found".into(), ..Refusal::at(format!("There is no such file: {path}"), field) });
    }
    Ok(path)
}

/// A drawing under a foreign name is known by how it begins.
fn known_content(path: &str) -> bool {
    use std::io::Read;
    let mut head = [0; 64];
    let Ok(read) = std::fs::File::open(path).and_then(|mut f| f.read(&mut head)) else { return false };
    let head = &head[..read];
    [&b"AC1"[..], b"%PDF-", b"ISO-10303-21;"].iter().any(|start| head.starts_with(start))
}

pub fn refused(message: String) -> Refusal {
    Refusal::new("unreadable", message).next("drawing_read with only path shows the layers, sheets and units")
}

fn skip(list: &mut Value, offset: usize) -> usize {
    let Some(items) = list.as_array_mut() else { return 0 };
    let total = items.len();
    items.drain(..offset.min(total));
    total
}

/// Shows a list of the reply from the given element on and tells how long it is.
pub fn page(reply: &mut Reply, name: &'static str, offset: usize) {
    let total = reply.data.get_mut(name).map_or(0, |list| skip(list, offset));
    reply.data.insert(format!("{name}_total"), total.into());
    reply.paged = Some(Paged { path: name, skipped: offset, total });
}

fn sentence(text: &str) -> String {
    let mut letters = text.chars();
    letters.next().map_or_else(String::new, |first| first.to_uppercase().chain(letters).collect())
}

fn describe(path: &str, scope: &Scope, offset: usize) -> Result<Reply, Refusal> {
    let mut seen = overview(path, scope).map_err(|e| refused(e.message))?;
    let (all, several, printed) = (seen.layers.len(), !seen.parts.is_empty(), seen.parts.iter().any(|p| p.sheet.is_some()));
    seen.layers.retain(|l| l.lines + l.texts + l.blocks + l.hatches > 0);
    let mut data = json!(seen);
    let fields = data.as_object_mut().expect("an object");
    fields.remove("notes");
    fields.insert("layers_empty".into(), (all - seen.layers.len()).into());
    let mut reply = Reply::new(data);
    if several {
        // Texts and axes of different drawings mean nothing together.
        for (name, count) in [("texts", seen.texts.len()), ("axes", seen.axes.len())] {
            reply.data.remove(name);
            reply.data.insert(format!("{name}_total"), count.into());
        }
        if printed {
            // They say all of it.
            reply.data.remove("sheets");
            reply.next("The drawings (parts) are the pages of the file: scale 100 is 1:100. Name the area_mm of the one you need: then its texts and axes are shown and only its walls are read; the page as it is printed is its name in the field sheet");
        } else {
            reply.next("The model holds several separate drawings (parts): name the area_mm of the one you need, then its texts and axes are shown and only its walls are read");
        }
        page(&mut reply, "parts", offset);
    } else {
        page(&mut reply, "texts", offset);
    }
    reply.missing.extend(seen.notes.iter().map(|n| sentence(n)));
    if seen.scan {
        let drawn = picture(path, &PictureRequest::default()).map_err(|e| refused(e.message))?;
        reply.image = Some(drawn.png);
        reply.missing("This is a scan: the file has no drawing lines, the picture below is its first page. The program does not read walls, sizes or texts from it: whatever you see on the picture is your reading and not a measurement");
        return Ok(reply);
    }
    if !seen.units.declared {
        reply.missing("The file does not name the drawing units: find out how many millimetres are in one unit (mm_per_unit)");
    }
    if seen.extents.is_none() {
        reply.missing(if scope.area_mm.is_some() { "There is nothing in this area" } else { "The drawing has no geometry" });
    }
    if !seen.dimensions.differ.is_empty() {
        reply.missing(format!("Dimensions that say something else than what is drawn: {} of {}, they are in dimensions.differ. The user decides which number is right", seen.dimensions.differ.len(), seen.dimensions.total));
    }
    let by_pen = seen.layers.iter().any(|l| l.name.starts_with("pen "));
    reply.next(if by_pen {
        "Layers without names are called by their pen. One place shows which pen draws the walls: drawing_read with all pens in layers and area_mm around a piece of wall with an opening. Put the pen of the wall faces into wall_layers, the pen of jambs, windows and doors into opening_layers; the hatch of walls is recognised by itself"
    } else {
        "The names of the layers show where walls, windows and doors are, or the user will say; then call drawing_read with wall_layers and opening_layers. Walls on a common layer that differ only by their hatch (patterns) go into wall_hatches"
    });
    if !seen.tables.is_empty() {
        let named: Vec<String> = seen.tables.iter().take(PLACES).map(|t| if t.title.is_empty() { papers::called(t.kind).to_owned() } else { format!("'{}'", t.title) }).collect();
        reply.next(format!("The drawing has tables: {}. drawing_read with what: tables gives their rows and the title blocks", named.join(", ")));
    }
    if !seen.broken_chains.is_empty() {
        reply.missing(format!("Chains of dimensions whose sum differs from the overall dimension: {}, they are in broken_chains", seen.broken_chains.len()));
    }
    reply.next("drawing_read with layers gives everything else exactly: columns, pipes, equipment");
    if !seen.sheets.is_empty() && !printed {
        reply.next("The field sheet shows a sheet as it is printed; windows.area_mm is what its windows show, it can be used as area_mm");
    }
    Ok(reply)
}

fn texts(path: &str, words: &str, scope: &Scope, offset: usize) -> Result<Reply, Refusal> {
    let found = find(path, words, scope).map_err(|e| refused(e.message))?;
    let mut reply = Reply::new(json!({ "texts": found }));
    if found.is_empty() {
        reply.missing(format!("No text has '{words}' in it. Try a part of a word, or one word in place of several"));
    } else {
        reply.next("To see what is around a text, call drawing_read or drawing_view with area_mm around its at_mm");
    }
    page(&mut reply, "texts", offset);
    Ok(reply)
}

fn exactly(path: &str, layers: &[String], blocks: &[String], scope: &Scope, offset: usize) -> Result<Reply, Refusal> {
    let read = objects(path, layers, blocks, scope).map_err(|e| refused(e.message))?;
    let mut counts: BTreeMap<String, usize> = BTreeMap::new();
    let mut inside: BTreeMap<&str, usize> = BTreeMap::new();
    for o in &read.objects {
        let kind = match &o.shape {
            Shape::Block { name, inside: held, .. } => {
                if *held > 0 {
                    inside.insert(name, *held);
                }
                format!("block '{name}'")
            }
            other => json!(other)["kind"].as_str().unwrap_or_default().to_owned(),
        };
        *counts.entry(kind).or_default() += 1;
    }
    let mut reply = Reply::new(json!({ "counts": counts, "objects": read.objects }));
    if read.objects.is_empty() {
        reply.missing("There is nothing on these layers");
    }
    reply.missing.extend(read.notes.iter().map(|n| sentence(n)));
    if !inside.is_empty() {
        let named: Vec<String> = inside.iter().take(PLACES).map(|(name, count)| format!("'{name}': {count}")).collect();
        reply.next(format!("Inside blocks there are objects of these layers: {}. To get them one by one, name the blocks in blocks", named.join(", ")));
    }
    page(&mut reply, "objects", offset);
    Ok(reply)
}

fn walls(path: &str, request: &Request, offset: usize) -> Result<Reply, Refusal> {
    let plan = read_plan(path, request).map_err(|e| refused(e.message))?;
    let reading = &plan.reading;
    let mut data = json!({ "walls": reading.model.walls.iter().map(|w| short(w, &plan.openings)).collect::<Vec<_>>() });
    if offset == 0 {
        data["unclear"] = remarks(&reading.unclear);
        if !reading.doors.is_empty() {
            data["doors"] = json!(reading.doors);
        }
        let samples: BTreeMap<&String, &Option<String>> = reading.model.sources.iter().filter(|(k, _)| is_sample(k)).map(|(k, s)| (k, &s.note)).collect();
        if !samples.is_empty() {
            data["samples"] = json!(samples);
        }
    }
    let mut reply = Reply::new(data);
    let m = &reading.model;
    let of = |what: &str| m.missing().into_iter().filter(|(_, field)| field == what).collect::<Vec<_>>();
    reply.missing = unknown_values(&[of("use"), of("external")].concat(), |what, ids, _| format!("{what} — {}", m.span(ids)));
    if reading.model.walls.is_empty() {
        reply.missing("No walls were found on these layers");
    } else {
        if offset == 0 {
            papers::beside_walls(&plan, &mut reply);
        }
        if m.walls.iter().any(|w| w.external.is_some()) {
            reply.next("Exterior walls and the street side (external, outside) are a guess from the closed outline of the plan: check them on the picture");
        }
        reply.next("Compare the walls with the picture, drawing_view with the same fields, and their lengths with the dimensions and texts of the drawing");
        reply.next.extend(zero(&reading.axes).map(|(names, at)| format!("A handy zero for the model: {names}, at {} on the drawing", json!(at))));
    }
    let places: usize = reading.unclear.iter().map(|u| u.at_mm.len()).sum();
    if !reading.unclear.is_empty() {
        reply.missing(format!("Unclear on the drawing: {} remarks, {places} places. They are in unclear, settle them with the user before you build", reading.unclear.len()));
    }
    page(&mut reply, "walls", offset);
    Ok(reply)
}

/// Whether a source is a sample of the legend of the drawing.
fn is_sample(key: &str) -> bool {
    key.starts_with("legend")
}

/// A wall as the plan shows it, without what a plan never says, and what is written at its openings.
fn short(w: &Wall, written: &[Marked]) -> Value {
    let thick = w.thickness_mm().map(|t| (t * 100.0).round() / 100.0);
    let mut out = json!({ "id": w.id, "start_mm": w.start_mm, "end_mm": w.end_mm, "length_mm": w.length_mm().round(), "thickness_mm": thick });
    if let Some(bulge) = w.bulge_mm {
        out["bulge_mm"] = bulge.into();
    }
    // A wall with a profile or a sweep is wider than its layers: both are told.
    if let (Some(body), Some(layers)) = (w.drawn_mm, w.thickness_mm())
        && (body - layers).abs() > 1.0
    {
        out["body_mm"] = body.into();
    }
    let sample = |l: &Layer| l.from.get("material").filter(|k| is_sample(k)).cloned();
    if let [one] = w.layers.as_slice() {
        if let Some(key) = sample(one) {
            out["sample"] = key.into();
        }
    } else {
        let layer = |l: &Layer| {
            let mut out = json!({ "role": l.role, "thickness_mm": l.thickness_mm });
            if let Some(key) = sample(l) {
                out["sample"] = key.into();
            }
            out
        };
        out["layers"] = w.layers.iter().map(layer).collect();
    }
    if w.external.is_some() {
        out["external"] = json!(w.external);
    }
    if w.outside.is_some() {
        out["outside"] = json!(w.outside);
    }
    if !w.openings.is_empty() {
        let opening = |o: &Opening| {
            let mut out = json!({ "id": o.id, "left_mm": o.left_mm, "width_mm": o.width_mm });
            if o.usage.is_some() {
                out["use"] = json!(o.usage);
            }
            papers::marked(&mut out, o, written);
            out
        };
        out["openings"] = w.openings.iter().map(opening).collect();
    }
    out
}

/// Numbered as on the picture, each with some of its places.
fn remarks(unclear: &[Unclear]) -> Value {
    let one = |(i, u): (usize, &Unclear)| {
        let mut out = json!(u);
        out["n"] = (i + 1).into();
        if u.at_mm.len() > PLACES {
            (out["at_mm"], out["places"]) = (json!(u.at_mm[..PLACES]), u.at_mm.len().into());
        }
        out
    };
    unclear.iter().enumerate().map(one).collect()
}

/// Where the first axis with a number crosses the first one with a letter: a point that every plan of a building has.
pub fn zero(axes: &[Axis]) -> Option<(String, [f64; 2])> {
    let name = |a: &Axis| a.name.chars().take_while(|c| c.is_alphanumeric()).collect::<String>();
    let first = |numbered: bool| axes.iter().filter(|a| name(a).starts_with(|c: char| c.is_ascii_digit()) == numbered).min_by_key(|a| (name(a).parse::<u32>().unwrap_or(0), name(a)));
    let (one, a) = (first(true)?, first(false)?);
    let way = |x: &Axis| [x.to_mm[0] - x.from_mm[0], x.to_mm[1] - x.from_mm[1]];
    let (u, v) = (way(one), way(a));
    let turn = u[0] * v[1] - u[1] * v[0];
    if turn.abs() < 1e-3 * u[0].hypot(u[1]) * v[0].hypot(v[1]) {
        return None;
    }
    let between = [a.from_mm[0] - one.from_mm[0], a.from_mm[1] - one.from_mm[1]];
    let t = (between[0] * v[1] - between[1] * v[0]) / turn;
    Some((format!("the crossing of the axes {} and {}", one.name, a.name), [0, 1].map(|k| ((one.from_mm[k] + u[k] * t) * 100.0).round() / 100.0)))
}
