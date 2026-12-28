//! The shared data form. Lengths are millimetres and the unit stands in the field name.
//! Axes: X to the right, Y up the plan, Z up. It is a language between the parts, not a second copy of the building.
//! A value nobody knows yet is `null`; every part that needs it says so instead of guessing.

use std::collections::{BTreeMap, BTreeSet};

use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};

use crate::source::{From, Source};

pub const FORMAT: &str = "archi.model/1";
/// Sizes closer than this are the same size.
pub const TOLERANCE_MM: f64 = 0.1;

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Model {
    pub format: String,
    #[serde(default)]
    pub sources: BTreeMap<String, Source>,
    #[serde(default)]
    pub levels: Vec<Level>,
    #[serde(default)]
    pub walls: Vec<Wall>,
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Level {
    pub id: String,
    pub name: String,
    pub elevation_mm: f64,
    #[serde(default)]
    pub from: From,
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Wall {
    pub id: String,
    pub level: String,
    pub external: Option<bool>,
    pub start_mm: [f64; 2],
    pub end_mm: [f64; 2],
    /// A wall along an arc: how far its middle stands off the straight line between the ends, plus to the left of
    /// someone going from the start to the end. The same as in Revit's `wall.create`.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub bulge_mm: Option<f64>,
    /// Which plane of the wall runs through the start and end points.
    pub line: WallLine,
    /// Side of the street (of the first layer) when looking from the start to the end.
    pub outside: Option<Side>,
    /// Bottom of the wall above its level.
    pub bottom_mm: Option<f64>,
    pub height_mm: Option<f64>,
    /// How thick the wall is drawn: a half of it on each side of the start and end points. Only a drawing says it.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub drawn_mm: Option<f64>,
    /// From the street inwards.
    #[serde(default)]
    pub layers: Vec<Layer>,
    #[serde(default)]
    pub openings: Vec<Opening>,
    #[serde(default)]
    pub from: From,
}

/// Angles in radians, counterclockwise from the x axis.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Arc {
    pub center_mm: [f64; 2],
    pub radius_mm: f64,
    pub start: f64,
    pub sweep: f64,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum WallLine {
    Outside,
    CoreOutside,
    CoreCenter,
    Center,
    CoreInside,
    Inside,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Side {
    Left,
    Right,
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Layer {
    /// Material card in the knowledge base.
    pub material: Option<String>,
    pub role: LayerRole,
    pub thickness_mm: Option<f64>,
    #[serde(default)]
    pub from: From,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum LayerRole {
    Finish,
    Insulation,
    /// The core of the wall.
    Bearing,
    Membrane,
    Air,
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Opening {
    pub id: String,
    #[serde(rename = "use")]
    pub usage: Option<OpeningUse>,
    /// From the start of the wall to the nearest edge of the opening.
    pub left_mm: f64,
    pub width_mm: f64,
    /// Bottom of the opening above the wall's level.
    pub bottom_mm: Option<f64>,
    pub height_mm: Option<f64>,
    #[serde(default)]
    pub from: From,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum OpeningUse {
    Window,
    Door,
    Void,
}

/// What is wrong and exactly where, e.g. `walls[0].height_mm`.
#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
pub struct Problem {
    pub at: String,
    pub message: String,
}

impl Problem {
    pub fn new(at: impl Into<String>, message: impl Into<String>) -> Self {
        Self { at: at.into(), message: message.into() }
    }

    /// All of them in one line.
    pub fn list(all: Vec<Self>) -> String {
        all.iter().map(ToString::to_string).collect::<Vec<_>>().join("; ")
    }
}

impl std::fmt::Display for Problem {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "{}: {}", self.at, self.message)
    }
}

impl Wall {
    /// Along the arc, when the wall goes by one.
    pub fn length_mm(&self) -> f64 {
        let chord = (self.end_mm[0] - self.start_mm[0]).hypot(self.end_mm[1] - self.start_mm[1]);
        self.arc().map_or(chord, |a| a.radius_mm * a.sweep.abs())
    }

    /// The circle of a wall that goes by one.
    pub fn arc(&self) -> Option<Arc> {
        let (way, bulge) = ([0, 1].map(|k| self.end_mm[k] - self.start_mm[k]), self.bulge_mm.filter(|b| b.abs() > 0.01)?);
        let chord = way[0].hypot(way[1]);
        if chord <= 0.0 {
            return None;
        }
        let radius = (chord * chord / 4.0 + bulge * bulge) / (2.0 * bulge.abs());
        // From the middle of the chord to the centre, to the left of the way.
        let aside = (bulge.abs() - radius) * bulge.signum();
        let center = [(self.start_mm[0] + self.end_mm[0]) / 2.0 - way[1] / chord * aside, (self.start_mm[1] + self.end_mm[1]) / 2.0 + way[0] / chord * aside];
        let start = (self.start_mm[1] - center[1]).atan2(self.start_mm[0] - center[0]);
        // A wall that bulges to the left goes clockwise.
        let sweep = -2.0 * (chord / 2.0).atan2(radius - bulge.abs()) * bulge.signum();
        Some(Arc { center_mm: center, radius_mm: radius, start, sweep })
    }

    /// The point so far along the wall and so far to the left of its line.
    pub fn point_mm(&self, along: f64, left: f64) -> [f64; 2] {
        let (from, to) = (self.start_mm, self.end_mm);
        match self.arc() {
            Some(a) => {
                let angle = a.start + a.sweep.signum() * along / a.radius_mm;
                let radius = a.radius_mm - left * a.sweep.signum();
                [a.center_mm[0] + radius * angle.cos(), a.center_mm[1] + radius * angle.sin()]
            }
            None => {
                let long = (to[0] - from[0]).hypot(to[1] - from[1]);
                let u = [(to[0] - from[0]) / long, (to[1] - from[1]) / long];
                [from[0] + u[0] * along - u[1] * left, from[1] + u[1] * along + u[0] * left]
            }
        }
    }

    /// Full thickness, when every layer is known.
    pub fn thickness_mm(&self) -> Option<f64> {
        self.faces_mm().map(|f| f[f.len() - 1])
    }

    /// Distances of all faces from the outer one, the outer one first, when every layer is known.
    pub fn faces_mm(&self) -> Option<Vec<f64>> {
        let mut faces = vec![0.0];
        for l in &self.layers {
            faces.push(faces[faces.len() - 1] + l.thickness_mm?);
        }
        (!self.layers.is_empty()).then_some(faces)
    }

    /// The faces of the core among those of [`Self::faces_mm`]: from the first bearing layer to the last one.
    pub fn core(&self) -> (usize, usize) {
        let bearing = |l: &Layer| l.role == LayerRole::Bearing;
        (self.layers.iter().position(bearing).unwrap_or(0), self.layers.iter().rposition(bearing).map_or(self.layers.len(), |i| i + 1))
    }

    /// How far from the outer face such a line runs.
    pub fn line_at_mm(&self, line: WallLine, faces: &[f64]) -> f64 {
        let ((from, to), whole) = (self.core(), faces[faces.len() - 1]);
        match line {
            WallLine::Outside => 0.0,
            WallLine::CoreOutside => faces[from],
            WallLine::CoreCenter => (faces[from] + faces[to]) / 2.0,
            WallLine::Center => whole / 2.0,
            WallLine::CoreInside => faces[to],
            WallLine::Inside => whole,
        }
    }

    /// Side of the first layer. An inner wall that is the same from both sides has no need of it.
    pub fn first_side(&self) -> Option<Side> {
        let what = |l: &Layer| (l.material.clone(), l.role, l.thickness_mm);
        let same = || self.layers.iter().map(what).eq(self.layers.iter().rev().map(what));
        self.outside.or_else(|| (self.external == Some(false) && same()).then_some(Side::Left))
    }
}

impl Model {
    /// Reads a model and checks it; an unknown field or a missing one is an error, not a guess.
    pub fn from_json(text: &str) -> Result<Self, Vec<Problem>> {
        let model: Self = serde_json::from_str(text).map_err(|e| vec![Problem::new("", e.to_string())])?;
        let problems = model.problems();
        if problems.is_empty() { Ok(model) } else { Err(problems) }
    }

    /// Where the value of a field came from.
    pub fn source_of(&self, from: &From, field: &str) -> Option<Source> {
        from.get(field).or_else(|| from.get("*")).and_then(|key| self.sources.get(key)).cloned()
    }

    /// Values that nobody has given yet, as the number of the element and its field.
    pub fn missing(&self) -> Vec<(String, String)> {
        let mut out = Vec::new();
        nulls(&self.tree(), "", &mut out);
        let needless = |(id, field): &(String, String)| field == "outside" && self.walls.iter().any(|w| &w.id == id && w.first_side().is_some());
        out.iter().map(|path| self.place(path)).filter(|p| !needless(p)).collect()
    }

    /// Numbers of the levels, the walls and the openings, in the order of the model.
    fn numbers(&self) -> [Vec<&str>; 3] {
        let openings = self.walls.iter().flat_map(|w| &w.openings).map(|o| o.id.as_str());
        [self.levels.iter().map(|l| l.id.as_str()).collect(), self.walls.iter().map(|w| w.id.as_str()).collect(), openings.collect()]
    }

    /// Elements by their numbers in as few words as possible: `W1,W3..W5`.
    pub fn span<S: AsRef<str>>(&self, ids: &[S]) -> String {
        let wanted: BTreeSet<&str> = ids.iter().map(AsRef::as_ref).collect();
        let mut parts = Vec::new();
        for kind in self.numbers() {
            for run in kind.split(|id| !wanted.contains(id)) {
                match run {
                    [first, _, .., last] => parts.push(format!("{first}..{last}")),
                    few => parts.extend(few.iter().map(|id| (*id).to_owned())),
                }
            }
        }
        parts.join(",")
    }

    fn tree(&self) -> Value {
        serde_json::to_value(self).expect("the model is plain data")
    }

    /// `walls[0].openings[1].height_mm` as the number of the element and its field.
    fn place(&self, path: &str) -> (String, String) {
        let inside = |text: &str, list: &str| -> Option<(usize, String)> {
            let (index, field) = text.strip_prefix(list)?.strip_prefix('[')?.split_once("].")?;
            Some((index.parse().ok()?, field.to_owned()))
        };
        if let Some((i, field)) = inside(path, "levels") {
            return (self.levels[i].id.clone(), field);
        }
        let Some((i, field)) = inside(path, "walls") else { return (String::new(), path.to_owned()) };
        match inside(&field, "openings") {
            Some((j, field)) => (self.walls[i].openings[j].id.clone(), field),
            None => (self.walls[i].id.clone(), field),
        }
    }

    pub fn problems(&self) -> Vec<Problem> {
        let mut out = Vec::new();
        if self.format != FORMAT {
            out.push(Problem::new("format", format!("{FORMAT} was expected")));
        }
        let mut ids = BTreeSet::new();
        let mut unique = |at: String, id: &str, out: &mut Vec<Problem>| {
            if id.is_empty() || !ids.insert(id.to_owned()) {
                out.push(Problem::new(at, format!("the id '{id}' is empty or repeated")));
            }
        };
        for (i, l) in self.levels.iter().enumerate() {
            unique(format!("levels[{i}].id"), &l.id, &mut out);
        }
        for (i, w) in self.walls.iter().enumerate() {
            let at = format!("walls[{i}]");
            unique(format!("{at}.id"), &w.id, &mut out);
            if !self.levels.iter().any(|l| l.id == w.level) {
                out.push(Problem::new(format!("{at}.level"), format!("there is no level '{}'", w.level)));
            }
            for (j, o) in w.openings.iter().enumerate() {
                unique(format!("{at}.openings[{j}].id"), &o.id, &mut out);
            }
            w.geometry(&at, &mut out);
        }
        signed(&self.tree(), "", &mut |at, fields, from| {
            for (name, key) in from {
                if name != "*" && !fields.contains_key(name) {
                    out.push(Problem::new(format!("{at}.from.{name}"), "a source is given for a field that is not there"));
                }
                if !key.as_str().is_some_and(|k| self.sources.contains_key(k)) {
                    out.push(Problem::new(format!("{at}.from.{name}"), format!("the source {key} is not in the list sources")));
                }
            }
            let silent = values(fields).filter(|(name, _)| !from.contains_key(*name) && !from.contains_key("*"));
            out.extend(silent.map(|(name, _)| Problem::new(format!("{at}.{name}"), "the value has no source")));
        });
        out
    }
}

impl Wall {
    fn geometry(&self, at: &str, out: &mut Vec<Problem>) {
        let mut need = |ok: bool, field: &str, message: &str| {
            if !ok {
                out.push(Problem::new(format!("{at}.{field}"), message));
            }
        };
        need(self.length_mm() > 1.0, "end_mm", "the length of a wall has to be more than zero");
        need(self.height_mm.is_none_or(|h| h > 0.0), "height_mm", "the height has to be more than zero");
        for (j, l) in self.layers.iter().enumerate() {
            let ok = l.thickness_mm.is_none_or(|t| if l.role == LayerRole::Membrane { t == 0.0 } else { t > 0.0 });
            need(ok, &format!("layers[{j}].thickness_mm"), "the thickness of a layer has to be more than zero, that of a membrane is zero");
        }
        need(self.layers.is_empty() || self.layers.iter().any(|l| l.role == LayerRole::Bearing), "layers", "there is no structural layer");
        for (j, o) in self.openings.iter().enumerate() {
            let field = format!("openings[{j}]");
            need(o.width_mm > 0.0 && o.height_mm.is_none_or(|h| h > 0.0), &field, "the width and height of an opening have to be more than zero");
            need(o.left_mm >= -TOLERANCE_MM && o.left_mm + o.width_mm <= self.length_mm() + TOLERANCE_MM, &field, "the opening goes past the length of the wall");
            if let (Some(bottom), Some(height), Some(low), Some(tall)) = (o.bottom_mm, o.height_mm, self.bottom_mm, self.height_mm) {
                need(bottom >= low - TOLERANCE_MM && bottom + height <= low + tall + TOLERANCE_MM, &field, "the opening goes past the height of the wall");
            }
            for p in &self.openings[..j] {
                need(!o.overlaps(p), &field, &format!("the opening overlaps '{}'", p.id));
            }
        }
    }
}

impl Opening {
    /// Openings with unknown heights are compared by the plan only.
    fn overlaps(&self, other: &Opening) -> bool {
        let cross = |a: f64, a_size: f64, b: f64, b_size: f64| a < b + b_size - TOLERANCE_MM && b < a + a_size - TOLERANCE_MM;
        let vertical = match (self.bottom_mm, self.height_mm, other.bottom_mm, other.height_mm) {
            (Some(a), Some(ah), Some(b), Some(bh)) => cross(a, ah, b, bh),
            _ => true,
        };
        vertical && cross(self.left_mm, self.width_mm, other.left_mm, other.width_mm)
    }
}

fn nulls(node: &Value, at: &str, out: &mut Vec<String>) {
    match node {
        Value::Null => out.push(at.to_owned()),
        Value::Array(items) => items.iter().enumerate().for_each(|(i, v)| nulls(v, &format!("{at}[{i}]"), out)),
        Value::Object(fields) => fields.iter().for_each(|(k, v)| nulls(v, &if at.is_empty() { k.clone() } else { format!("{at}.{k}") }, out)),
        _ => {}
    }
}

type Fields = Map<String, Value>;

/// Goes through every object that says where its values come from.
fn signed<'a>(node: &'a Value, at: &str, see: &mut dyn FnMut(&str, &'a Fields, &'a Fields)) {
    match node {
        Value::Array(items) => items.iter().enumerate().for_each(|(i, v)| signed(v, &format!("{at}[{i}]"), see)),
        Value::Object(fields) => {
            if let Some(Value::Object(from)) = fields.get("from") {
                see(at, fields, from);
            }
            fields.iter().filter(|(k, _)| *k != "from").for_each(|(k, v)| signed(v, &if at.is_empty() { k.clone() } else { format!("{at}.{k}") }, see));
        }
        _ => {}
    }
}

/// Fields of an object that need a source.
fn values(fields: &Fields) -> impl Iterator<Item = (&String, &Value)> {
    fields.iter().filter(|(name, v)| !matches!(name.as_str(), "id" | "name" | "from") && !v.is_null() && !is_list_of_objects(v))
}

fn is_list_of_objects(value: &Value) -> bool {
    value.as_array().is_some_and(|a| a.iter().all(Value::is_object))
}

#[cfg(test)]
mod tests {
    use super::*;

    const WALL: &str = include_str!("../../../testbed/examples/wall.json");

    fn broken(change: impl Fn(&mut Value)) -> Vec<String> {
        let mut v: Value = serde_json::from_str(WALL).unwrap();
        change(&mut v);
        Model::from_json(&v.to_string()).expect_err("must be refused").iter().map(|p| p.to_string()).collect()
    }

    #[test]
    fn the_documented_example_is_valid() {
        let m = Model::from_json(WALL).unwrap_or_else(|p| panic!("{p:?}"));
        assert_eq!((m.walls[0].length_mm(), m.walls[0].thickness_mm()), (6000.0, Some(333.0)));
        assert!(m.missing().is_empty());
        let again = Model::from_json(&serde_json::to_string(&m).unwrap()).unwrap();
        assert_eq!(m, again, "writing and reading back changes nothing");
    }

    #[test]
    fn a_value_without_a_source_is_refused() {
        let p = broken(|v| {
            v["walls"][0]["from"].as_object_mut().unwrap().remove("*");
        });
        assert!(p.iter().any(|m| m.starts_with("walls[0].start_mm: the value has no source")), "{p:?}");
        assert!(!p.iter().any(|m| m.contains("height_mm")), "the height has its own source: {p:?}");
    }

    #[test]
    fn an_unknown_source_is_refused() {
        let p = broken(|v| v["walls"][0]["layers"][1]["from"]["*"] = "nobody".into());
        assert_eq!(p.len(), 1);
        assert!(p[0].starts_with("walls[0].layers[1].from.*"), "{p:?}");
    }

    #[test]
    fn a_misspelt_field_is_refused() {
        let p = broken(|v| v["walls"][0]["heigth_mm"] = 3000.into());
        assert!(p[0].contains("heigth_mm"), "{p:?}");
    }

    #[test]
    fn impossible_geometry_is_refused() {
        assert!(broken(|v| v["walls"][0]["openings"][0]["left_mm"] = 5000.into())[0].contains("past the length"));
        assert!(broken(|v| v["walls"][0]["openings"][0]["height_mm"] = 2500.into())[0].contains("past the height"));
        assert!(broken(|v| v["walls"][0]["layers"][2]["thickness_mm"] = 0.into())[0].contains("thickness of a layer"));
        assert!(broken(|v| v["walls"][0]["level"] = "L9".into())[0].contains("there is no level 'L9'"));
        let two = broken(|v| {
            let mut o = v["walls"][0]["openings"][0].clone();
            o["id"] = "O2".into();
            o["left_mm"] = 3000.into();
            v["walls"][0]["openings"].as_array_mut().unwrap().push(o);
        });
        assert!(two[0].contains("overlaps 'O1'"), "{two:?}");
    }

    #[test]
    fn unknown_values_are_named_and_need_no_source() {
        let mut v: Value = serde_json::from_str(WALL).unwrap();
        v["walls"][0]["height_mm"] = Value::Null;
        v["walls"][0]["from"].as_object_mut().unwrap().remove("height_mm");
        v["walls"][0]["layers"][1]["thickness_mm"] = Value::Null;
        let m = Model::from_json(&v.to_string()).unwrap_or_else(|p| panic!("{p:?}"));
        assert_eq!(m.missing(), [("W1", "height_mm"), ("W1", "layers[1].thickness_mm")].map(|(id, field)| (id.to_owned(), field.to_owned())));
        assert_eq!(m.walls[0].thickness_mm(), None);
    }

    #[test]
    fn an_inner_wall_needs_a_side_only_when_its_sides_differ() {
        let missing = |change: &dyn Fn(&mut Value)| {
            let mut v: Value = serde_json::from_str(WALL).unwrap();
            v["walls"][0]["outside"] = Value::Null;
            change(&mut v["walls"][0]);
            Model::from_json(&v.to_string()).unwrap_or_else(|p| panic!("{p:?}")).missing().len()
        };
        let one = |w: &mut Value| w["layers"] = Value::Array(vec![w["layers"][2].clone()]);
        assert_eq!(missing(&one), 1, "an external wall");
        assert_eq!(missing(&|w| w["external"] = false.into()), 1, "plaster on one side and insulation on the other");
        assert_eq!(missing(&|w| { one(w); w["external"] = false.into() }), 0);
    }

    #[test]
    fn repeated_ids_are_refused() {
        assert!(broken(|v| v["walls"][0]["openings"][0]["id"] = "W1".into())[0].contains("repeated"));
    }
}
