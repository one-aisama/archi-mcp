//! What a drawing says beside its walls: tables and stamps, heights on sections.

use archi_core::model::Opening;
use archi_drawings::{Height, Marked, Plan, Scope, SectionPlace, TableKind, heights, tables};
use serde_json::{Value, json};

use super::{file, page, refused, sentence};
use crate::args::local;
use crate::reply::{Refusal, Reply};

/// Rows of each table that are shown when several are listed.
const ROWS: usize = 3;
/// Openings that are named in one hint.
const NAMED: usize = 12;

/// All the tables in short with the stamps, or one of them with all its rows.
pub fn papers(path: &str, number: Option<usize>, scope: &Scope, offset: usize) -> Result<Reply, Refusal> {
    let mut found = tables(path, scope).map_err(|e| refused(e.message))?;
    let all = found.tables.len();
    let one = number.or((all == 1).then_some(1));
    let mut reply = if let Some(n) = one.filter(|_| all > 0) {
        let table = found.tables.get(n - 1).ok_or_else(|| Refusal::at(format!("The drawing has {all} tables, there is no number {n}"), "table"))?;
        let mut reply = Reply::new(json!(table));
        reply.data.insert("n".into(), n.into());
        if offset == 0 && number.is_none() {
            reply.data.insert("stamps".into(), json!(found.stamps));
        }
        page(&mut reply, "rows", offset);
        reply
    } else {
        let short = |(i, t): (usize, &mut archi_drawings::Table)| {
            let rows = t.rows.len();
            t.rows.truncate(ROWS);
            let mut out = json!(t);
            (out["n"], out["rows_total"]) = ((i + 1).into(), rows.into());
            out
        };
        let mut reply = Reply::new(json!({ "tables": found.tables.iter_mut().enumerate().map(short).collect::<Vec<_>>(), "stamps": found.stamps }));
        page(&mut reply, "tables", offset);
        if all > 0 {
            reply.next("For all rows of a table make the same call with table: its number n");
        }
        reply
    };
    if all == 0 && found.stamps.is_empty() {
        reply.missing("No tables or title blocks are visible: a table is recognised by the lines around its cells");
    }
    if one.is_some() || all > 0 {
        reply.next("'↑' in a row is the same cell as above. Compare the numbers of a schedule with the plan: drawing_read with wall_layers does it by itself for marks and rooms");
    }
    reply.missing.extend(found.notes.iter().map(|n| sentence(n)));
    Ok(reply)
}

pub fn levels(path: &str, scope: &Scope) -> Result<Reply, Refusal> {
    let found = heights(path, scope).map_err(|e| refused(e.message))?;
    let floors = |levels: &[Height]| levels.iter().filter(|l| l.slab.is_some()).count();
    let slabs = found.sections.iter().any(|s| floors(&s.levels) > 0);
    let mut reply = Reply::new(json!({ "sections": found.sections }));
    if found.sections.is_empty() {
        reply.missing("No sections or elevations with level marks are visible: at least three marks are needed that agree with the heights on the drawing");
    } else {
        reply.next("y_mm is where the level lies on the drawing, floor_mm goes from the mark to the top of the slab. For the heights of the walls of a plan call drawing_read with wall_layers and with section holding the area_mm of this section");
        if !slabs {
            reply.missing("No slabs are visible under the level marks: ask the user for the thickness");
        }
    }
    reply.missing.extend(found.notes.iter().map(|n| sentence(n)));
    Ok(reply)
}

/// The section of a request, with a file that is there.
pub fn section(place: Option<SectionPlace>, field: &str) -> Result<Option<SectionPlace>, Refusal> {
    let Some(place) = place else { return Ok(None) };
    let field = format!("{field}.path");
    let path = place.path.map(|p| file(local(p.display().to_string(), &field)?, &field)).transpose()?;
    Ok(Some(SectionPlace { path: path.map(Into::into), ..place }))
}

/// What is written about an opening, added to what is drawn.
pub fn marked(out: &mut Value, o: &Opening, written: &[Marked]) {
    for (field, value) in [("height_mm", o.height_mm), ("bottom_mm", o.bottom_mm)] {
        if value.is_some() {
            out[field] = json!(value);
        }
    }
    let Some(said) = written.iter().find(|m| m.opening == o.id) else { return };
    if let Some(mark) = &said.mark {
        out["mark"] = json!(mark);
    }
    if said.width_mm.is_some_and(|w| (w - o.width_mm).abs() > 1.0) {
        out["written_width_mm"] = json!(said.width_mm);
    }
    if !said.written.is_empty() {
        out["written"] = json!(said.written);
    }
}

/// The rooms, the level and what of the heights is not known.
pub fn beside_walls(plan: &Plan, reply: &mut Reply) {
    let model = &plan.reading.model;
    let rooms = &plan.reading.rooms;
    if !rooms.is_empty() {
        reply.data.insert("rooms".into(), json!(rooms));
        let nameless = rooms.iter().filter(|r| r.name.is_none()).count();
        if nameless > 0 {
            reply.missing(format!("Rooms without a name: {nameless} of {}", rooms.len()));
        }
        reply.next("Rooms (rooms) are places closed by walls: area_m2 is between the walls on the drawing (absent when the walls around the text are not closed), written_m2 is the written one, outline_mm the corners along the walls, at_mm a point inside");
    }
    if let Some(level) = model.levels.first().filter(|l| l.elevation_mm != 0.0 || !model.sources.get("level").is_some_and(|s| s.is_assumption())) {
        reply.data.insert("level".into(), json!({ "name": level.name, "elevation_mm": level.elevation_mm }));
    }
    let height = model.walls.first().and_then(|w| w.height_mm);
    if let (Some(mm), Some(source)) = (height, model.sources.get("section")) {
        reply.data.insert("walls_height_mm".into(), json!(mm));
        reply.next(format!("The height of the walls, {mm} mm, comes from the section: {}", source.note.as_deref().unwrap_or_default()));
    } else {
        reply.missing("The plan does not say how high the walls are: name a section in the field section or ask the user");
    }
    if !plan.reading.columns.is_empty() {
        reply.data.insert("columns".into(), json!(plan.reading.columns));
        reply.next("Columns (columns): at_mm is the middle, size_mm goes along the first side and across it, turned_deg is the turn of the first side from the X axis.");
    }
    if reply.data.contains_key("samples") {
        reply.next("The legend of the drawing says what the walls are made of (samples; sample at a wall or a layer): choose the material by these words. Where there is no sample, the user decides");
    } else {
        reply.missing("The plan does not say what the walls are made of: the user decides");
    }
    let low: Vec<&str> = model.walls.iter().flat_map(|w| &w.openings).filter(|o| o.height_mm.is_none()).map(|o| o.id.as_str()).collect();
    if !low.is_empty() {
        let more = low.len().saturating_sub(NAMED);
        let named = low[..low.len() - more].join(", ") + &if more > 0 { format!(" and {more} more") } else { String::new() };
        reply.missing(format!("The height is written neither at the opening nor in the schedule: {named}"));
    }
}

/// The words of a kind of a table for an overview.
pub fn called(kind: TableKind) -> &'static str {
    match kind {
        TableKind::Rooms => "room schedule",
        TableKind::Openings => "schedule of openings",
        TableKind::Finishes => "finish schedule",
        TableKind::Floors => "floor schedule",
        TableKind::Lintels => "lintels",
        TableKind::Specification => "specification",
        TableKind::Sheets => "list of drawings",
        TableKind::References => "list of reference documents",
        TableKind::Legend => "legend",
        TableKind::Other => "table",
    }
}
