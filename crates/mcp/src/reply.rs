//! Every answer has the same shape: data, `missing`, `next`, and never more than [`LIMIT`] bytes of text.

use std::path::Path;
use std::sync::atomic::{AtomicU32, Ordering};

use base64::Engine;
use rmcp::model::{CallToolResult, ContentBlock};
use serde_json::{Map, Value, json};

pub const LIMIT: usize = 20_000;
/// Longest list of hints.
const HINTS: usize = 12;
/// A list or a text smaller than this is never shortened.
const SMALL: usize = 1_000;
/// An item larger than this is shortened inside and not dropped whole.
const LARGE: usize = LIMIT / 4;

#[derive(Default)]
pub struct Reply {
    pub data: Map<String, Value>,
    pub missing: Vec<String>,
    pub next: Vec<String>,
    /// PNG shown next to the text.
    pub image: Option<Vec<u8>>,
    pub refused: bool,
    pub paged: Option<Paged>,
}

/// The list that argument `offset` continues.
#[derive(Clone, Copy)]
pub struct Paged {
    pub path: &'static str,
    pub skipped: usize,
    pub total: usize,
}

impl Paged {
    /// How to go on, told by what is really shown.
    fn next(&self, data: &Map<String, Value>) -> Option<String> {
        let mut steps = self.path.trim_start_matches('/').split('/');
        let first = data.get(steps.next()?)?;
        let shown = steps.try_fold(first, |v, step| v.get(step))?.as_array()?.len();
        let (from, end) = (self.skipped, self.skipped + shown);
        if from >= self.total {
            return (from > 0).then(|| format!("There are {} in all: offset={from} is past the end of the list", self.total));
        }
        if shown == 0 {
            return Some(format!("Item {} of {} does not fit into a reply, it is in the file cut.file; the next one: the same call with offset={}", from + 1, self.total, from + 1));
        }
        (end < self.total).then(|| format!("Shown are {}–{end} of {}; for the next ones, the same call with offset={end}", from + 1, self.total))
    }
}

impl Reply {
    pub fn new(data: Value) -> Self {
        let data = match data {
            Value::Object(map) => map,
            other => Map::from_iter([("result".to_owned(), other)]),
        };
        Self { data, ..Self::default() }
    }

    /// Questions of Revit that were answered without a person are pointed at in every reply.
    pub fn with_questions(mut self) -> Self {
        if self.data.contains_key("asked_by_revit") {
            self.next("Revit asked questions that were answered without the user: show them asked_by_revit");
        }
        self
    }

    pub fn missing(&mut self, text: impl Into<String>) {
        self.missing.push(text.into());
    }

    pub fn next(&mut self, text: impl Into<String>) {
        self.next.push(text.into());
    }

    pub fn finish(mut self, out: &Path) -> CallToolResult {
        self.data.values_mut().for_each(tidy);
        let image = self.image.take();
        let refused = self.refused;
        let value = self.fit(out);
        let mut content = Vec::new();
        if let Some(png) = image {
            content.push(ContentBlock::image(base64::engine::general_purpose::STANDARD.encode(png), "image/png"));
        }
        content.push(ContentBlock::text(value.to_string()));
        let mut result = if refused { CallToolResult::error(content) } else { CallToolResult::success(content) };
        result.structured_content = Some(value);
        result
    }

    fn assemble(&self, data: &Map<String, Value>) -> Value {
        let mut value = data.clone();
        let more = self.paged.and_then(|p| p.next(data));
        value.insert("missing".to_owned(), json!(self.missing));
        value.insert("next".to_owned(), more.iter().chain(&self.next).cloned().collect());
        Value::Object(value)
    }

    /// Shortens the reply if needed. The whole of it is then saved to a file and the cut is told.
    fn fit(mut self, out: &Path) -> Value {
        let full = self.assemble(&self.data);
        if full.to_string().len() <= LIMIT {
            return full;
        }
        let file = save(out, &full);
        for hints in [&mut self.missing, &mut self.next] {
            if hints.len() > HINTS {
                let left = hints.len() - HINTS;
                hints.truncate(HINTS);
                hints.push(format!("And {left} more, in the file with the whole reply"));
            }
            hints.iter_mut().for_each(|h| shorten(h, 600));
        }
        let mut data = Value::Object(std::mem::take(&mut self.data));
        let mut left = Map::new();
        let whole = |data: &Value, left: &Map<String, Value>, r: &Self| {
            let mut v = data.clone();
            v["cut"] = note(&file, left);
            r.assemble(v.as_object().expect("an object"))
        };
        loop {
            let value = whole(&data, &left, &self);
            let now = value.to_string().len();
            if now <= LIMIT {
                return value;
            }
            // Lists lose their ends first, then long texts are cut; a list is emptied last.
            let ends = longest_list(&data, "", 2);
            if ends.is_none()
                && let Some(text) = longest(&mut data)
            {
                let keep = text.len().saturating_sub(now - LIMIT + 50).max(SMALL);
                shorten(text, keep);
                left.insert("long_texts".into(), json!("shortened"));
                continue;
            }
            let Some((path, bytes)) = ends.or_else(|| longest_list(&data, "", 1)) else { break };
            let list = data.pointer_mut(&path).and_then(Value::as_array_mut).expect("just seen");
            let count = list.len();
            // About as many items as the excess is worth, but not more than half: another list may be as long as this one.
            let drop = ((now - LIMIT) * count).div_ceil(bytes).clamp(1, count.div_ceil(2));
            list.truncate(count - drop);
            let name = path.trim_start_matches('/').replace('/', ".");
            let before = left.get(&name).and_then(|l| l["left"].as_u64()).unwrap_or(0);
            left.insert(name, json!({"shown": count - drop, "left": before + drop as u64}));
        }
        // Something that is neither a list nor a text is too long: keep only the hints and the file.
        let mut value = json!({"cut": note(&file, &left), "missing": self.missing, "next": ["The reply is too long: read the file cut.file by parts"]});
        if self.refused {
            value["error"] = data["error"].clone();
            value["error"]["details"] = Value::Null;
            value["error"].as_object_mut().map(|error| error.remove("also_refused"));
        }
        value
    }
}

/// Takes away the noise at the end of computed numbers: 1.4428800000000002 is 1.44288.
fn tidy(node: &mut Value) {
    match node {
        Value::Number(n) if n.is_f64() => *node = n.as_f64().and_then(|v| format!("{v:.11e}").parse::<f64>().ok()).into(),
        Value::Array(items) => items.iter_mut().for_each(tidy),
        Value::Object(map) => map.values_mut().for_each(tidy),
        _ => {}
    }
}

/// The list that makes the reply long, of at least so many items: a JSON pointer to it and its bytes. A list inside of an item comes
/// before the list of such items when the item is too large to be dropped whole. So no tool has to say which lists its reply may have.
fn longest_list(node: &Value, at: &str, least: usize) -> Option<(String, usize)> {
    let (inside, from): (Vec<(String, &Value)>, usize) = match node {
        Value::Array(items) => (items.iter().enumerate().map(|(i, v)| (i.to_string(), v)).collect(), if items.len() < least { SMALL } else { LARGE }),
        Value::Object(map) => (map.iter().map(|(name, v)| (name.replace('~', "~0").replace('/', "~1"), v)).collect(), SMALL),
        _ => return None,
    };
    inside
        .into_iter()
        .filter_map(|(step, v)| {
            let (at, bytes) = (format!("{at}/{step}"), v.to_string().len());
            if bytes < from {
                return None;
            }
            longest_list(v, &at, least).or_else(|| v.as_array().filter(|a| a.len() >= least).map(|_| (at, bytes)))
        })
        .max_by_key(|found| found.1)
}

/// The longest text that may still be shortened.
fn longest(node: &mut Value) -> Option<&mut String> {
    match node {
        // What was cut already ends with a note about it.
        Value::String(s) => (s.len() > SMALL + 60).then_some(s),
        Value::Array(items) => items.iter_mut().filter_map(longest).max_by_key(|s| s.len()),
        Value::Object(map) => map.values_mut().filter_map(longest).max_by_key(|s| s.len()),
        _ => None,
    }
}

fn note(file: &Result<String, String>, left: &Map<String, Value>) -> Value {
    match file {
        Ok(path) => json!({"lists": left, "file": path, "how": "the whole reply is in the file"}),
        Err(why) => json!({"lists": left, "how": format!("the whole reply could not be saved: {why}")}),
    }
}

fn save(out: &Path, value: &Value) -> Result<String, String> {
    let path = out.join("replies").join(unique_name("json"));
    std::fs::create_dir_all(out.join("replies")).and_then(|()| std::fs::write(&path, value.to_string())).map_err(|e| e.to_string())?;
    Ok(path.display().to_string())
}

pub fn unique_name(extension: &str) -> String {
    static COUNTER: AtomicU32 = AtomicU32::new(0);
    let time = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map_or(0, |d| d.as_millis());
    format!("{time}-{}-{}.{extension}", std::process::id(), COUNTER.fetch_add(1, Ordering::Relaxed))
}

/// A new file for a picture.
pub fn picture_file(out: &Path) -> std::path::PathBuf {
    out.join("views").join(unique_name("png"))
}

/// Cuts a long text at a character boundary and says so.
pub fn shorten(text: &mut String, bytes: usize) {
    if text.len() > bytes {
        let end = (0..=bytes).rev().find(|i| text.is_char_boundary(*i)).unwrap_or(0);
        let left = text[end..].chars().count();
        text.truncate(end);
        text.push_str(&format!("… ({left} more characters)"));
    }
}

/// A tool error: what, why, where, and what to do.
#[derive(Debug)]
pub struct Refusal {
    pub code: String,
    pub message: String,
    pub place: Option<String>,
    /// Boxed to keep the error small.
    pub details: Option<Box<Value>>,
    /// The other refusals of the same request.
    pub others: Option<Box<Value>>,
    pub next: Vec<String>,
}

impl Refusal {
    pub fn new(code: impl Into<String>, message: impl Into<String>) -> Self {
        Self { code: code.into(), message: message.into(), place: None, details: None, others: None, next: Vec::new() }
    }

    /// A wrong argument of a tool.
    pub fn at(message: impl Into<String>, place: &str) -> Self {
        Self { place: Some(place.to_owned()), ..Self::new("bad_args", message) }
    }

    pub fn next(mut self, text: impl Into<String>) -> Self {
        self.next.push(text.into());
        self
    }

    pub fn details(mut self, details: Value) -> Self {
        self.details = Some(Box::new(details));
        self
    }
}

impl From<Refusal> for Reply {
    fn from(r: Refusal) -> Self {
        let mut error = json!({"code": r.code, "message": r.message});
        if let Some(place) = r.place {
            error["where"] = json!(place);
        }
        if let Some(details) = r.details {
            error["details"] = *details;
        }
        if let Some(others) = r.others {
            error["also_refused"] = *others;
        }
        Self { data: Map::from_iter([("error".to_owned(), error)]), next: r.next, refused: true, ..Self::default() }
    }
}

/// Groups unknown values: `fields` are pairs of element id and field; `told` puts one field of several elements into words.
pub fn unknown_values(fields: &[(String, String)], told: impl Fn(&str, &[&str], &str) -> String) -> Vec<String> {
    let mut groups: Vec<(&str, Vec<&str>)> = Vec::new();
    for (id, field) in fields {
        match groups.iter_mut().find(|(f, _)| f == field) {
            Some((_, ids)) => {
                if !ids.contains(&id.as_str()) {
                    ids.push(id);
                }
            }
            None => groups.push((field, vec![id])),
        }
    }
    groups.into_iter().map(|(field, ids)| format!("Not known: {}", told(in_words(field), &ids, field))).collect()
}

/// The first of many numbers.
pub fn few(ids: &[&str]) -> String {
    first(ids, 8)
}

pub fn first(names: &[&str], most: usize) -> String {
    let more = if names.len() > most { format!(" and {} more", names.len() - most) } else { String::new() };
    names[..names.len().min(most)].join(", ") + &more
}

fn in_words(field: &str) -> &str {
    match field.rsplit('.').next().unwrap_or(field) {
        "height_mm" => "height",
        "bottom_mm" => "bottom",
        "outside" => "street side",
        "external" => "whether the wall is exterior",
        "material" => "material of a layer",
        "thickness_mm" => "thickness of a layer",
        "use" => "use of an opening: window, door or a plain opening",
        _ => "value",
    }
}

/// Every `null` among the elements, as (id of the nearest element, field).
pub fn nulls(node: &Value, id: &str, field: &str, out: &mut Vec<(String, String)>) {
    match node {
        Value::Null => out.push((id.to_owned(), field.to_owned())),
        Value::Array(items) => items.iter().for_each(|v| nulls(v, id, field, out)),
        Value::Object(map) => {
            let own = map.get("id").and_then(Value::as_str);
            for (name, value) in map {
                let path = if own.is_some() || field.is_empty() { name.clone() } else { format!("{field}.{name}") };
                nulls(value, own.unwrap_or(id), &path, out);
            }
        }
        _ => {}
    }
}
