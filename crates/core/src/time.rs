//! Days as they are written everywhere in the system: YYYY-MM-DD, by Greenwich.

use std::time::{SystemTime, UNIX_EPOCH};

pub fn today() -> String {
    now()[..10].to_owned()
}

/// For the journal: `2026-12-23T04:05:06Z`.
pub fn now() -> String {
    moment(SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |d| d.as_secs()))
}

fn moment(seconds: u64) -> String {
    let (d, s) = (day(seconds / 86_400), seconds % 86_400);
    format!("{d}T{:02}:{:02}:{:02}Z", s / 3600, s / 60 % 60, s % 60)
}

/// The date by the number of days since 1970-01-01, counted in 400-year cycles that begin on the first of March.
pub fn day(since_1970: u64) -> String {
    let days = since_1970 + 719_468;
    let (cycle, day) = (days / 146_097, days % 146_097);
    let year = (day - day / 1_460 + day / 36_524 - day / 146_096) / 365;
    let day = day - (365 * year + year / 4 - year / 100);
    let month = (5 * day + 2) / 153;
    let (d, m) = (day - (153 * month + 2) / 5 + 1, if month < 10 { month + 3 } else { month - 9 });
    format!("{:04}-{m:02}-{d:02}", year + cycle * 400 + u64::from(m <= 2))
}

pub fn is_day(text: &str) -> bool {
    let parts: Vec<&str> = text.split('-').collect();
    let number = |s: &str, len: usize| (s.len() == len && s.bytes().all(|b| b.is_ascii_digit())).then(|| s.parse::<u32>().ok()).flatten();
    let [y, m, d] = parts[..] else { return false };
    let (Some(y), Some(m), Some(d)) = (number(y, 4), number(m, 2), number(d, 2)) else { return false };
    let leap = y % 4 == 0 && (y % 100 != 0 || y % 400 == 0);
    let days = match m {
        2 => 28 + u32::from(leap),
        4 | 6 | 9 | 11 => 30,
        1..=12 => 31,
        _ => 0,
    };
    (1..=days).contains(&d)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn days_are_counted_right() {
        for (n, wanted) in [(0, "1970-01-01"), (58, "1970-02-28"), (59, "1970-03-01"), (11_016, "2000-02-29"), (11_017, "2000-03-01"), (20_819, "2027-01-01"), (20_810, "2026-12-23"), (47_540, "2100-02-28"), (47_541, "2100-03-01")] {
            assert_eq!(day(n), wanted);
            assert!(is_day(wanted));
        }
        assert_eq!(moment(20_810 * 86_400 + 4 * 3600 + 5 * 60 + 6), "2026-12-23T04:05:06Z");
        assert!(["2026-02-29", "2026-13-01", "2026-1-01", "23.12.2026", ""].iter().all(|d| !is_day(d)));
    }
}
