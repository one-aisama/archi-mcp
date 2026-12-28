//! The numbers written on the dimension lines against what is drawn there.

use serde::Serialize;

use crate::objects::Dimension;

/// Drawings are never exact to the last digit.
const LOOSE_MM: f64 = 0.6;
/// So many dimensions that differ in the same proportion belong to a detail drawn in another scale.
const DETAIL: usize = 3;

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Dimensions {
    /// Linear ones with a number on them.
    pub total: usize,
    /// The number is not the length that is drawn; the largest differences first.
    pub differ: Vec<Differs>,
}

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Differs {
    pub at_mm: [f64; 2],
    pub layer: String,
    pub written: String,
    pub measured_mm: f64,
}

struct Number {
    value: f64,
    /// What the last written digit stands for; round numbers are often rounded to five or ten.
    step: f64,
}

/// Feet and inches as American drawings write them: `12' - 6 1/2"`, `14'`, `6 7/8"`. In millimetres.
pub fn feet_mm(text: &str) -> Option<f64> {
    let text = text.trim().replace(['’', '′'], "'").replace(['”', '″'], "\"");
    let (feet, rest) = match text.split_once('\'') {
        Some((feet, rest)) => (feet.trim().parse::<u32>().ok()?, rest.trim().trim_start_matches('-').trim()),
        None if text.ends_with('"') => (0, text.as_str()),
        None => return None,
    };
    let mut inches = 0.0;
    if !rest.is_empty() {
        for part in rest.strip_suffix('"')?.split_whitespace() {
            inches += match part.split_once('/') {
                Some((over, under)) => f64::from(over.parse::<u32>().ok()?) / f64::from(under.parse::<u32>().ok().filter(|u| *u > 0)?),
                None => f64::from(part.parse::<u32>().ok()?),
            };
        }
    }
    let mm = f64::from(feet) * 304.8 + inches * 25.4;
    (mm > 0.0).then_some(mm)
}

/// Only what is a number and nothing else: `3600`, `3 600`, `3,60`, `12' - 6"`.
fn number(text: &str) -> Option<Number> {
    if let Some(value) = feet_mm(text) {
        // Written to an eighth of an inch at the finest that is usual.
        return Some(Number { value, step: 25.4 / 8.0 });
    }
    let text: String = text.chars().filter(|c| !c.is_whitespace()).map(|c| if c == ',' { '.' } else { c }).collect();
    if text.is_empty() || !text.chars().all(|c| c.is_ascii_digit() || c == '.') {
        return None;
    }
    let value: f64 = text.parse().ok().filter(|v| *v > 0.0)?;
    let step = match text.split_once('.') {
        Some((_, decimals)) => 0.1_f64.powi(decimals.len() as i32),
        None if value % 10.0 == 0.0 => 10.0,
        None if value % 5.0 == 0.0 => 5.0,
        None => 1.0,
    };
    Some(Number { value, step })
}

/// The number and what its last digit stands for.
pub fn value(text: &str) -> Option<(f64, f64)> {
    number(text).map(|n| (n.value, n.step))
}

/// `mm` is the unit of the drawing: people also write the numbers in it, and in centimetres or metres. The second part
/// tells about details that are drawn in another scale.
pub fn check(all: &[(String, Dimension)], mm: f64) -> (Dimensions, Vec<String>) {
    let mut total = 0;
    let mut odd: Vec<(f64, &(String, Dimension))> = Vec::new();
    for one in all {
        let measured = one.1.measured_mm;
        let Some(n) = number(&one.1.written).filter(|_| measured > 0.0) else { continue };
        total += 1;
        if ![1.0, 10.0, 1000.0, mm].iter().any(|unit| (n.value * unit - measured).abs() <= n.step * unit / 2.0 + LOOSE_MM) {
            odd.push((n.value / measured, one));
        }
    }
    let alike = |a: f64, b: f64| (a / b - 1.0).abs() < 0.005;
    let usual = |ratio: f64| [1.0, 10.0, 1000.0, mm].iter().any(|unit| (ratio * unit - 1.0).abs() < 0.3);
    let mut remarks = Vec::new();
    while let Some(&(ratio, _)) = odd.iter().find(|(r, _)| !usual(*r) && odd.iter().filter(|(other, _)| alike(*other, *r)).count() >= DETAIL) {
        let before = odd.len();
        odd.retain(|(other, _)| !alike(*other, ratio));
        let count = before - odd.len();
        remarks.push(format!("a part of the drawing is drawn to another scale: the written length is {} of the drawn one, there are {count} such dimensions. Take lengths there only from the written numbers", (ratio * 1e4).round() / 1e4));
    }
    let far = |(ratio, one): &(f64, &(String, Dimension))| {
        let unit = [1.0, 10.0, 1000.0, mm].into_iter().min_by(|a, b| (ratio * a).ln().abs().total_cmp(&(ratio * b).ln().abs())).unwrap_or(1.0);
        (ratio * unit - 1.0).abs() * one.1.measured_mm
    };
    odd.sort_by(|a, b| far(b).total_cmp(&far(a)));
    let differ = odd.into_iter().map(|(_, (layer, d))| Differs { at_mm: d.at_mm, layer: layer.clone(), written: d.written.clone(), measured_mm: d.measured_mm });
    (Dimensions { total, differ: differ.collect() }, remarks)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn one(written: &str, measured_mm: f64) -> (String, Dimension) {
        ("Dimensions".into(), Dimension { from_mm: [0.0; 2], to_mm: [measured_mm, 0.0], at_mm: [measured_mm / 2.0, 0.0], measured_mm, written: written.into() })
    }

    #[test]
    fn rounding_and_other_units_are_no_difference() {
        let same = [one("3600", 3596.0), one("3 600", 3600.0), one("3,60", 3604.0), one("360", 3600.0), one("2745", 2743.03), one("∅12", 5.0), one("", 70.0), one("2x300", 600.0)];
        let (found, remarks) = check(&same, 1.0);
        assert_eq!((found.total, found.differ.len(), remarks.len()), (5, 0, 0), "{found:?}");
        let inches = check(&[one("10", 254.0)], 25.4).0;
        assert!(inches.differ.is_empty());
    }

    #[test]
    fn feet_and_inches_are_read() {
        for (written, mm) in [("12' - 6 1/2\"", 3822.7), ("14'", 4267.2), ("6 7/8\"", 174.625), ("2' - 0\"", 609.6)] {
            assert!((feet_mm(written).unwrap() - mm).abs() < 0.01, "{written}");
        }
        for other in ["3600", "A'", "5'x7'", "\"A\"", ""] {
            assert_eq!(feet_mm(other), None, "{other}");
        }
    }

    #[test]
    fn a_number_that_is_not_the_drawn_length_is_told_and_the_worst_comes_first() {
        let (found, remarks) = check(&[one("32", 35.47), one("1970", 2120.0), one("4000", 4002.4)], 1.0);
        let told: Vec<_> = found.differ.iter().map(|d| (d.written.as_str(), d.measured_mm)).collect();
        assert_eq!((found.total, told), (3, vec![("1970", 2120.0), ("32", 35.47)]));
        assert!(remarks.is_empty());
    }

    #[test]
    fn a_detail_in_another_scale_is_told_once() {
        let (found, remarks) = check(&[one("30", 525.89), one("45", 788.83), one("40", 701.18), one("3000", 3000.0)], 1.0);
        assert!(found.differ.is_empty(), "{found:?}");
        assert_eq!(remarks.len(), 1);
        assert!(remarks[0].contains("the written length is 0.057 of the drawn one, there are 3 such dimensions"), "{remarks:?}");
    }
}
