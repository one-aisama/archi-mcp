//! What the agent sees: names, descriptions, arguments. A new tool is added here and in `server::Archi::call`.

use rmcp::model::{JsonObject, Tool, ToolAnnotations};
use serde_json::{Map, Value, json};

use crate::args::Args;
use crate::guide;
use crate::reply::Refusal;

struct Spec {
    name: &'static str,
    title: &'static str,
    description: &'static str,
    properties: Value,
    required: &'static [&'static str],
    does: Does,
}

#[derive(Clone, Copy, PartialEq)]
enum Does {
    /// Changes nothing.
    Reads,
    /// Changes the model or writes files.
    Changes,
}

/// An empty description is not sent: every tool is read by the agent at the start of each talk.
fn described(mut schema: Value, description: &str) -> Value {
    if !description.is_empty() {
        schema["description"] = description.into();
    }
    schema
}

fn text(description: &str) -> Value {
    described(json!({ "type": "string" }), description)
}

fn number(description: &str) -> Value {
    described(json!({ "type": "number" }), description)
}

fn texts(description: &str) -> Value {
    described(json!({ "type": "array", "items": { "type": "string" } }), description)
}

fn choice(options: &[&str], description: &str) -> Value {
    described(json!({ "type": "string", "enum": options }), description)
}

fn object(properties: Value, required: &[&str], description: &str) -> Value {
    described(json!({ "type": "object", "properties": properties, "required": required, "additionalProperties": false }), description)
}

fn list(items: Value, description: &str) -> Value {
    described(json!({ "type": "array", "minItems": 1, "items": items }), description)
}

fn point_mm(description: &str) -> Value {
    described(json!({ "type": "array", "items": { "type": "number" }, "minItems": 2, "maxItems": 2 }), description)
}

fn area_mm(description: &str) -> Value {
    object(json!({ "min_mm": point_mm(""), "max_mm": point_mm("") }), &["min_mm", "max_mm"], description)
}

fn box_mm() -> Value {
    let point = json!({ "type": "array", "items": { "type": "number" }, "minItems": 3, "maxItems": 3 });
    object(json!({ "min": point, "max": point }), &["min", "max"], "Two opposite corners of a box, mm")
}

/// Fields that both tools of drawings have.
fn layers_of_drawing() -> Value {
    json!({
        "path": text("Full path to a .dwg, .dxf, .pdf or .ifc file on this computer"),
        "area_mm": area_mm("Only this part of the drawing: area_mm of one of parts, or of a window of a sheet. A wall that touches it is read whole"),
        "wall_layers": texts("Layers where the walls are drawn, with all their layers: structure, insulation, finish"),
        "wall_hatches": json!({ "type": "array", "items": object(json!({ "layer": text(""), "pattern": text("The pattern, one of patterns of the layer in the overview") }), &["layer", "pattern"], ""), "description": "When walls lie on a layer with other things and differ only by their hatch: every body with this hatch is a wall" }),
        "opening_layers": texts("Layers of windows and doors"),
        "mm_per_unit": number("How many millimeters are in a unit of the drawing, when the file does not say it or says it wrong"),
        "min_thickness_mm": number("The thinnest wall, 50 by default"),
        "max_thickness_mm": number("The thickest wall, 800 by default"),
        "section": object(json!({
            "path": text("The file with the section, when it is not in the same drawing"),
            "area_mm": area_mm("The place of a section or facade with elevations, area_mm from drawing_read with what: heights"),
        }), &[], "Where to take the height of the walls of this plan from: a section with elevations and floors"),
        "storey": json!({ "type": "integer", "description": "Which story of the section the plan shows, when the plan does not say it: 1 is the floor at zero, -1 the one below it" }),
        "elevation_mm": number("The elevation of the floor of this plan, when it is not written there"),
    })
}

fn specs() -> Vec<Spec> {
    let revit = json!({ "type": "integer", "description": "Number of the Revit from revit_status. Needed only when several are running and document does not tell which one" });
    let document = text("An open Revit file: its title or full path from revit_status");
    let offset = json!({ "type": "integer", "minimum": 0, "description": "How many first items of the list to skip: to go on with a reply that was cut" });
    let sheet = text("A sheet as it is printed, instead of the model: a name from sheets. Coordinates are then millimeters of paper");
    let mut read_drawing = layers_of_drawing();
    read_drawing["offset"] = offset.clone();
    read_drawing["sheet"] = sheet.clone();
    read_drawing["find"] = text("Find texts and values of dimensions with these words or parts of them, in the model and on all sheets");
    read_drawing["layers"] = texts("Layers from which everything drawn is needed exactly: columns, pipes, equipment, furniture");
    read_drawing["blocks"] = texts("Which blocks on the layers from layers to open. Without this field a block is one object");
    read_drawing["what"] = choice(&["tables", "heights"], "tables: tables by rows and columns and the fields of title blocks, on sheets too; heights: elevations, floors and slabs on sections and facades");
    read_drawing["table"] = json!({ "type": "integer", "minimum": 1, "description": "One table whole: its number n from the list of tables" });
    let mut view_drawing = layers_of_drawing();
    view_drawing["sheet"] = sheet;
    view_drawing["layers"] = texts("Which layers to show. Without this field, all that are not turned off");
    view_drawing["zoom_mm"] = area_mm("Show only this place, large; the numbers of walls stay the same as with area_mm");
    let width_px = json!({ "type": "integer", "minimum": 400, "maximum": 4000, "description": "Width of the picture, 1600 by default" });
    view_drawing["width_px"] = width_px.clone();
    vec![
        Spec {
            name: "archi_guide",
            title: "How to use these tools",
            description: "Read this first. How the tools of Archi work together: the order of work in Revit, finding a command and its fields, trial and apply, references between commands, annotation and sheets, your own C# code, drawings, documents, what to do about errors. Without topic, the start and the list of topics.",
            properties: json!({ "topic": choice(&guide::topics(), "One of the topics; start by default") }),
            required: &[],
            does: Does::Reads,
        },
        Spec {
            name: "revit_status",
            title: "What is open in Revit",
            description: "Where to begin: whether Revit is running and free, which files are open, which view is on the screen. With job, the answer of a long job that another tool returned under this number.",
            properties: json!({ "job": text("Number of a long job from the reply of another tool"), "revit": revit }),
            required: &[],
            does: Does::Reads,
        },
        Spec {
            name: "revit_file",
            title: "Revit file",
            description: "new makes an .rvt file from a template and opens it, an existing one is never overwritten; open opens; save saves to disk; close closes a file that is not on the screen. close loses unsaved changes only with discard=true, and that is for the user to decide.",
            properties: json!({
                "action": choice(&["new", "open", "save", "close"], "What to do"),
                "path": text("For new and open: full path to the .rvt file"),
                "template": text("For new: full path to an .rte template. Without this field, the template from the settings of Revit"),
                "document": text("For save and close: title or path of an open file"),
                "discard": json!({ "type": "boolean", "description": "For close: close without saving" }),
                "revit": revit,
            }),
            required: &["action"],
            does: Does::Changes,
        },
        Spec {
            name: "revit_read",
            title: "Read the model",
            description: "Reads an open file. With document alone, an overview: categories, levels, types, rooms, links, warnings. find: anything in the file, chosen by category, kind, type, level, box and parameters; returns parameters, geometry or counts by groups. Names of types for commands: find with types=true. walls: walls in one form, measured in the model: layers, openings, sizes; what was not read is in skipped. schedule: rows of a schedule.",
            properties: json!({
                "document": document,
                "walls": json!({ "anyOf": [{ "const": "all" }, { "type": "array", "items": { "type": "string" } }], "description": "all, or a list of ids: [\"W1\"]" }),
                "find": object(json!({
                    "categories": texts("Categories: as in Revit ('Doors') or the built-in name (OST_Doors)"),
                    "kinds": texts("Kind by the name of its command without .create: wall_type, line_style, fill_pattern. This also finds what has no category in Revit"),
                    "types": json!({ "type": "boolean", "description": "true: look for types and not for elements" }),
                    "type": text("Name of a type"),
                    "level": text("Level"),
                    "box_mm": box_mm(),
                    "where": list(object(json!({
                        "param": text("Parameter of the element or of its type, as in Revit or the built-in name"),
                        "op": choice(&["eq", "ne", "gt", "lt", "contains", "empty", "not_empty"], ""),
                        "value": json!({ "description": "Lengths in mm, areas in m², volumes in m³" }),
                        "unit": text("Another unit of the value"),
                    }), &["param", "op"], ""), "Conditions, all at once"),
                    "return": object(json!({
                        "params": texts("Which parameters to show"),
                        "all": json!({ "type": "boolean", "description": "All parameters of the element" }),
                        "geometry": json!({ "type": "boolean", "description": "Place, angle, bounding box, area, volume" }),
                        "values": json!({ "type": "boolean", "description": "Values under the names of the fields of commands (kind.change in revit_run): what is read can be changed at once" }),
                    }), &[], "What to show besides id, type and level"),
                    "group_by": text("A count instead of a list: category, type, level or a parameter"),
                    "sum": text("Together with group_by: which parameter to add up"),
                    "limit": json!({ "type": "integer", "minimum": 0, "maximum": 1000, "description": "100 by default" }),
                }), &[], "Which elements"),
                "schedule": text("Name of a schedule"),
                "offset": offset,
                "revit": revit,
            }),
            required: &["document"],
            does: Does::Reads,
        },
        Spec {
            name: "revit_commands",
            title: "Find a Revit command",
            description: "The command for a task and its fields. query in words ('ramp', 'put dimensions on the plan', 'count tiles'): the commands that fit, the best first, a line for each. query with a name (wall.create, several through commas): all fields of args. Without query, all names by groups; with group, the commands of that group. Ready jobs (job....) do everything at once: take them before separate steps. Checks (check....) do not change the model.",
            properties: json!({
                "query": text("What has to be done, in plain words, or names of commands"),
                "group": text("Only the commands of this group"),
                "limit": json!({ "type": "integer", "minimum": 1, "maximum": 20, "description": "How many commands to show, 5 by default" }),
                "revit": revit,
            }),
            required: &[],
            does: Does::Reads,
        },
        Spec {
            name: "revit_run",
            title: "Change the Revit model",
            description: "Runs a batch of commands in a Revit file as one action. trial: everything is built, measured and undone, the model stays as it was. apply: it is kept, and one Undo in Revit takes it back. What was built is compared with what was asked for to 0.1 mm; on a difference or an error in any command nothing changes at all. First trial, then apply with the same commands. Repeating the same ids makes no copies. commands: names and fields from revit_commands. The file is not saved to disk: revit_file does that.",
            properties: json!({
                "document": document,
                "title": text("What is being done, in short: this is the name of the action in the undo list of Revit"),
                "mode": choice(&["trial", "apply"], "trial: only try, apply: keep"),
                "phase": text("Phase of everything new, when it is not that of the view on the screen, for example Existing. phase in the reply tells where the new things went"),
                "commands": list(json!({
                    "type": "object",
                    "properties": { "name": { "type": "string" }, "args": { "type": "object" } },
                    "required": ["name", "args"],
                    "additionalProperties": false,
                }), "Commands in order"),
                "revit": revit,
            }),
            required: &["document", "title", "mode", "commands"],
            does: Does::Changes,
        },
        Spec {
            name: "revit_view",
            title: "Picture of the model",
            description: "A picture (PNG) and the path to its file. view: a view, plan, section or sheet of the file as it is, to check dimensions, texts, drafting. Without view, a 3D picture of the whole model: from is the side to look from, box_mm leaves only what is inside of the box and shows the cut layers.",
            properties: json!({
                "document": document,
                "view": text("Name of a view or a sheet"),
                "from": choice(&["southwest", "southeast", "northeast", "northwest", "south", "north", "west", "east", "top"], "Where to look from, southwest by default"),
                "box_mm": box_mm(),
                "width_px": width_px,
                "revit": revit,
            }),
            required: &["document"],
            does: Does::Reads,
        },
        Spec {
            name: "drawing_read",
            title: "Read a drawing",
            description: "Reads a DWG or DXF drawing, a PDF sheet or an IFC model, one thing at a call. path alone: an overview with units, layers, the drawings of the model (parts), sheets, grid lines, texts, dimensions and where a dimension says not what is drawn. wall_layers: walls, openings with their marks and written sizes, rooms, columns; points are in the middle of the thickness; what was not understood is named in unclear, and which walls are exterior is a guess by the outline. what: tables and title blocks, or the elevations of sections. layers: everything on these layers exactly as it is. find: where these words are. PDF: layers are named by pen and color ('pen 0.50', 'fill #c0c0c0'), the scale is measured by the dimensions of the sheet; if that fails, give mm_per_unit. IFC: layers are 'story | Walls', 'story | Rooms', and 'Walls' for all stories; about tells what the file knows of an element.",
            properties: read_drawing,
            required: &["path"],
            does: Does::Reads,
        },
        Spec {
            name: "drawing_view",
            title: "Picture of a drawing",
            description: "A picture (PNG) of a drawing or of a plan from IFC: all of it, a part (area_mm) or a sheet (sheet), with all layers or the named ones; the colors of layers are in colours. With wall_layers it draws the walls and openings it understood on top with their numbers, the street side of exterior walls as a thick blue line, and circles the places it did not understand: this shows whether the reading is right. A PDF sheet (sheet 'Page 1') and a scan are shown as printed.",
            properties: view_drawing,
            required: &["path"],
            does: Does::Reads,
        },
        Spec {
            name: "document",
            title: "Write Word or Excel",
            description: "Writes a note, a schedule or a table as a .docx or .xlsx file from your data and reads it back to compare. blocks go from top to bottom, each has one of: heading (level 1-3), text, list (numbered), table, picture (path to a PNG or JPEG, width_mm), sheet (Excel only: name of a new sheet), contents: true (Word only: table of contents by heading). caption of a table or picture gets a number by itself: 'Table 1. ...' above, 'Figure 1. ...' below; do not write the number. The page number is always at the bottom, header is the line at the top. table: rows are rows of cells, columns_mm the widths, header_rows the rows of the head (1). A cell is a text, a number, null or an object {value or formula, format '0.00', colspan, rowspan, bold, align}; places covered by a merged cell from above are left out. Excel: every heading, paragraph and item of a list is one row, tables follow without empty rows, column 1 is A: count addresses for formulas so; formulas are in English with commas (=SUM(B3:B9)). Word has no formulas. A4, Times New Roman.",
            properties: json!({
                "path": text("Full path of the new .docx or .xlsx file"),
                "blocks": list(json!({ "type": "object" }), "The content in order"),
                "header": text("Header of the pages"),
                "landscape": json!({ "type": "boolean", "description": "Landscape pages" }),
                "replace": json!({ "type": "boolean", "description": "Replace the file if it is already there" }),
            }),
            required: &["path", "blocks"],
            does: Does::Changes,
        },
    ]
}

fn schema(spec: &Spec) -> JsonObject {
    Map::from_iter([
        ("type".to_owned(), json!("object")),
        ("properties".to_owned(), spec.properties.clone()),
        ("required".to_owned(), json!(spec.required)),
        ("additionalProperties".to_owned(), json!(false)),
    ])
}

/// Whether the tool changes nothing.
pub fn reads(tool: &str) -> bool {
    specs().iter().any(|s| s.name == tool && s.does == Does::Reads)
}

pub fn list_tools() -> Vec<Tool> {
    specs()
        .into_iter()
        .map(|spec| {
            let reads = spec.does == Does::Reads;
            let mut hints = ToolAnnotations::with_title(spec.title).read_only(reads).open_world(false);
            if !reads {
                hints = hints.destructive(true).idempotent(false);
            }
            Tool::new(spec.name, spec.description, schema(&spec)).with_title(spec.title).with_annotations(hints)
        })
        .collect()
}

/// Names under which the same thing is asked for: agents carry a name from one tool to another and from other programs.
const ALIKE: [&[&str]; 5] = [
    &["query", "text", "question", "q", "words", "search", "find"],
    &["path", "file", "drawing"],
    &["document", "model", "doc"],
    &["limit", "count", "top"],
    &["topic", "name", "query"],
];

/// The only field of the tool that an unknown name can mean, when it is still free and takes a value of this kind.
fn meant(known: &Map<String, Value>, given: &Map<String, Value>, said: &str) -> Option<String> {
    let kind = match given.get(said)? {
        Value::String(_) => "string",
        Value::Object(_) => "object",
        Value::Number(_) => "integer",
        _ => return None,
    };
    let fits = |name: &&&str| known.get(**name).is_some_and(|field| field["type"] == kind) && !given.contains_key(**name);
    ALIKE.iter().filter(|group| group.contains(&said)).find_map(|group| match group.iter().filter(fits).collect::<Vec<_>>()[..] {
        [one] => Some((*one).to_owned()),
        _ => None,
    })
}

/// Checks the names of the arguments against the schema of the tool.
pub fn args(tool: &str, mut arguments: Map<String, Value>) -> Result<Args, Refusal> {
    if let Some(spec) = specs().into_iter().find(|s| s.name == tool) {
        let known = spec.properties.as_object().expect("properties are an object");
        for said in arguments.keys().filter(|k| !known.contains_key(*k)).cloned().collect::<Vec<_>>() {
            if let Some(name) = meant(known, &arguments, &said) {
                let value = arguments.remove(&said).expect("it is there");
                arguments.insert(name, value);
            }
        }
        if let Some(extra) = arguments.keys().find(|k| !known.contains_key(*k)) {
            let names = known.keys().cloned().collect::<Vec<_>>().join(", ");
            return Err(Refusal::at(format!("There is no field '{extra}'. There are: {names}"), extra));
        }
    }
    Ok(Args::new(arguments))
}
