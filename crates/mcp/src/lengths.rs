//! Lengths in feet and inches, written as text where a command wants millimeters: `12' 6"`, `-3' 4 1/2"`, `10.5'`, `8 in`.

use archi_drawings::feet_mm;
use serde_json::{Value, json};

/// Fields that hold lengths though their names do not end with `_mm`.
const PLACES: [&str; 5] = ["at", "min", "max", "eye", "points"];

fn mm(text: &str) -> Option<f64> {
    let text = text.trim();
    let (sign, text) = text.strip_prefix(['-', '−']).map_or((1.0, text), |rest| (-1.0, rest.trim_start()));
    let whole = || {
        let (number, unit) = [("'", 304.8), ("ft", 304.8), ("\"", 25.4), ("in", 25.4)].iter().find_map(|(mark, mm)| Some((text.strip_suffix(mark)?, mm)))?;
        number.trim_end().parse::<f64>().ok().filter(|n| n.is_finite() && *n >= 0.0).map(|n| n * unit)
    };
    // To a ten-thousandth of a millimeter: 0.1 + 0.2 is not to be seen in the model.
    feet_mm(text).or_else(whole).map(|n| (sign * n * 1e4).round() / 1e4)
}

/// Turns such texts into millimeters all through the fields of a command. A text that is no length stays: the add-in names the field and refuses it.
pub fn to_mm(value: &mut Value) {
    inside(value, false);
}

fn inside(value: &mut Value, length: bool) {
    match value {
        Value::Object(map) => map.iter_mut().for_each(|(name, v)| inside(v, name.ends_with("_mm") || name.contains("_mm_") || PLACES.contains(&name.as_str()))),
        Value::Array(list) => list.iter_mut().for_each(|v| inside(v, length)),
        Value::String(text) if length => {
            if let Some(n) = mm(text) {
                *value = json!(n);
            }
        }
        _ => {}
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn feet_and_inches_become_millimeters() {
        for (text, is) in [("12' 6\"", 3810.0), ("12'-6\"", 3810.0), ("-3' 4 1/2\"", -1028.7), ("10.5'", 3200.4), ("8 in", 203.2), ("9 ft", 2743.2), ("0'", 0.0), ("3/4\"", 19.05), ("6\"", 152.4)] {
            assert_eq!(mm(text), Some(is), "{text}");
        }
        for text in ["", "'", "3000", "W1", "ft", "-", "1e999'", "12' x"] {
            assert_eq!(mm(text), None, "{text}");
        }
    }

    #[test]
    fn only_lengths_are_touched() {
        let mut asked = json!({"name": "Door 3' 0\"", "height_mm": "9'", "start_mm": ["0'", "10' 6\"", 0], "openings": [{"width_mm": "3' 0\"", "mark": "3'"}], "top_mm": "roof", "lean_deg": "5'"});
        to_mm(&mut asked);
        assert_eq!(asked, json!({"name": "Door 3' 0\"", "height_mm": 2743.2, "start_mm": [0.0, 3200.4, 0], "openings": [{"width_mm": 914.4, "mark": "3'"}], "top_mm": "roof", "lean_deg": "5'"}));
    }
}
