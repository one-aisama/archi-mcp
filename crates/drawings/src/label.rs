//! What is written at a window or a door: a mark (`W-1`, `D-2`), a standard name with the size in it, a size,
//! heights. Only the words are read here; where they stand is a matter of `labels`.

use archi_core::model::OpeningUse;

use crate::cyrillic;

/// Standard sizes differ by a hundred, so a smaller difference is that of a frame and its opening.
pub const SAME_MM: f64 = 75.0;
/// Lower heights and narrower openings are something else.
const LEAST_MM: f64 = 300.0;
const WIDEST_MM: f64 = 9000.0;
const HIGHEST_MM: f64 = 6000.0;
/// Outer and nominal diameters of pipes, which are written as some doors are.
const PIPES: [f64; 20] = [10.0, 15.0, 16.0, 20.0, 25.0, 26.0, 32.0, 40.0, 50.0, 57.0, 63.0, 65.0, 75.0, 76.0, 80.0, 89.0, 90.0, 100.0, 108.0, 110.0];

/// Two numbers as they are written.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Size {
    /// By the rules of such writing.
    width_mm: f64,
    height_mm: f64,
    /// One of the numbers is called the height.
    named: bool,
    /// Something else is written so too: it is a size only where the opening is drawn so wide.
    weak: bool,
    /// Supposed to be in centimetres.
    guess: bool,
}

impl Size {
    pub fn plain(width_mm: f64, height_mm: f64) -> Self {
        Size { width_mm, height_mm, named: true, weak: false, guess: false }
    }

    /// The width and the height of an opening that is drawn so wide. The numbers change places when only then they fit.
    pub fn at(&self, drawn_mm: f64) -> Option<(f64, f64)> {
        let fits = |width: f64| (width - drawn_mm).abs() <= SAME_MM;
        match () {
            _ if fits(self.width_mm) => Some((self.width_mm, self.height_mm)),
            _ if !self.named && fits(self.height_mm) => Some((self.height_mm, self.width_mm)),
            _ if self.weak => None,
            _ => Some((self.width_mm, self.height_mm)),
        }
    }
}

#[derive(Clone, Debug, PartialEq)]
pub struct Mark {
    pub text: String,
    /// As it is looked for in a schedule.
    pub key: String,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct Said {
    pub mark: Option<Mark>,
    pub usage: Option<OpeningUse>,
    pub size: Option<Size>,
    pub height_mm: Option<f64>,
    /// Of the lower edge above the floor.
    pub bottom_mm: Option<f64>,
    /// It is written so only about windows and doors.
    pub sure: bool,
}

/// How far a mark can be trusted.
#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Trust {
    /// It is always a window or a door.
    Whole,
    /// Only with a size: some marks are given to equipment too.
    WithSize,
    /// Only on a layer or in a schedule of windows and doors: `D1` is also a diameter, a drain, an axis.
    Elsewhere,
}

/// Marks of drawings in English.
const MARKS: &[(&str, OpeningUse, Trust)] = {
    use OpeningUse::{Door, Window};
    use Trust::{Elsewhere, Whole};
    &[("WINDOW", Window, Whole), ("WIN", Window, Whole), ("DOOR", Door, Whole), ("W", Window, Elsewhere), ("D", Door, Elsewhere), ("DR", Door, Elsewhere)]
};

/// The name of a mark, what it marks, how far it is trusted, and whether it numbers a position: a standard name does not.
fn named(letters: &str) -> Option<(OpeningUse, Trust, bool)> {
    let own = MARKS.iter().find(|m| m.0 == letters).map(|m| (m.1, m.2, true));
    own.or_else(|| cyrillic::MARKS.iter().find(|m| m.0 == letters).map(|m| (m.1, m.2, one_of(letters, &cyrillic::POSITIONS))))
}

fn one_of(word: &str, list: &[String]) -> bool {
    list.iter().any(|w| w == word)
}

fn begins_with(word: &str, list: &[String]) -> bool {
    list.iter().any(|w| word.starts_with(w.as_str()))
}

fn holds(text: &str, own: &[&str], list: &[String]) -> bool {
    own.iter().any(|w| text.contains(w)) || list.iter().any(|w| text.contains(w.as_str()))
}

/// Upper case, one kind of a dash, of a space and of a multiplication sign. Letters of the two alphabets that look alike are
/// often typed one for the other.
fn folded(text: &str) -> Vec<char> {
    let one = |c: char| match c {
        '×' | '*' | '·' | '✕' => 'X',
        '–' | '—' | '−' | '‑' => '-',
        c if c.is_whitespace() || c == '_' => ' ',
        c => cyrillic::latin(c),
    };
    text.trim().to_uppercase().chars().map(one).collect()
}

/// A mark without what people write differently: `W - 1`, `w1` and `W-1` are the same.
pub fn key(text: &str) -> String {
    let chars = folded(text);
    let digit = |i: Option<usize>| i.and_then(|i| chars.get(i)).is_some_and(char::is_ascii_digit);
    let kept = |&(i, c): &(usize, &char)| c.is_alphanumeric() || matches!(c, '.' | '-' | '/' | ',') && digit(i.checked_sub(1)) && digit(Some(i + 1));
    chars.iter().enumerate().filter(kept).map(|(_, c)| if *c == ',' { '.' } else { *c }).collect()
}

#[derive(Clone, Copy, Debug, PartialEq)]
struct Number {
    value: f64,
    decimals: usize,
    /// Where it ends.
    to: usize,
}

fn number(chars: &[char], from: usize) -> Option<Number> {
    let digits = |at: usize| chars[at.min(chars.len())..].iter().take_while(|c| c.is_ascii_digit()).count();
    let whole = digits(from);
    if whole == 0 || whole > 6 {
        return None;
    }
    let mut to = from + whole;
    let decimals = if matches!(chars.get(to), Some('.' | ',')) { digits(to + 1) } else { 0 };
    if decimals > 0 {
        to += 1 + decimals;
    }
    let text: String = chars[from..to].iter().map(|&c| if c == ',' { '.' } else { c }).collect();
    Some(Number { value: text.parse().ok()?, decimals, to })
}

fn spaces(chars: &[char], from: usize) -> usize {
    from + chars[from.min(chars.len())..].iter().take_while(|c| **c == ' ').count()
}

/// Letters that stand there by themselves, not as a beginning of a longer word or of a name such as `M3`.
fn word(chars: &[char], from: usize, word: &str) -> Option<usize> {
    let to = from + word.chars().count();
    let here = chars.get(from..to).is_some_and(|c| c.iter().copied().eq(word.chars()));
    (here && !chars.get(to).is_some_and(|c| c.is_alphanumeric())).then_some(to)
}

/// The unit written after a number, in millimetres, and where it ends.
fn unit(chars: &[char], from: usize) -> (Option<f64>, usize) {
    let at = spaces(chars, from);
    let named = [("MM", 1.0), ("CM", 10.0), ("M", 1000.0)].into_iter().find_map(|(name, mm)| Some((mm, word(chars, at, name)?)));
    named.map_or((None, from), |(mm, to)| (Some(mm), to))
}

/// `(h)` or `h` after a number.
fn high(chars: &[char], from: usize) -> Option<usize> {
    let at = spaces(chars, from);
    if chars.get(at) == Some(&'(') { word(chars, at + 1, "H").filter(|&to| chars.get(to) == Some(&')')).map(|to| to + 1) } else { word(chars, at, "H") }
}

/// A size and the place where it begins and ends. `standard` is the writing of the standards, where the height stands first.
fn size(chars: &[char], from: usize, standard: bool) -> Option<(Size, usize, usize)> {
    let mut at = from;
    while at < chars.len() {
        if !chars[at].is_ascii_digit() {
            at += 1;
            continue;
        }
        let first = number(chars, at)?;
        // A letter just before belongs to the number: `B2`, `M150`; the name of a door does not.
        let before = at.checked_sub(1).map(|i| chars[i]);
        if (at == from || before.is_none_or(|c| !c.is_alphabetic() || c == 'H' || c == 'X'))
            && !is_norm(&chars[..at])
            && let Some((size, to)) = pair(chars, first, before == Some('H'), standard)
        {
            return Some((size, at, to));
        }
        at = first.to;
    }
    None
}

/// `EN 14351-1` is not a size.
fn is_norm(before: &[char]) -> bool {
    let text: String = before.iter().collect();
    let text = text.trim_end_matches([' ', '.', 'P']);
    ["EN", "DIN", "ISO", "BS", "ASTM", "NF"].iter().any(|n| text.ends_with(n)) || cyrillic::NORMS.iter().any(|n| text.ends_with(n.as_str()))
}

fn pair(chars: &[char], first: Number, high_before: bool, standard: bool) -> Option<(Size, usize)> {
    let (mut unit_a, mut at) = unit(chars, first.to);
    let mut high_first = high_before;
    if let Some(to) = high(chars, at) {
        (high_first, at) = (true, to);
        if unit_a.is_none() {
            (unit_a, at) = unit(chars, at);
        }
    }
    // `900W x 2100H`.
    let mut wide_first = false;
    if let Some(to) = word(chars, spaces(chars, at), "W") {
        (wide_first, at) = (true, to);
    }
    at = spaces(chars, at);
    let by = *chars.get(at).filter(|c| matches!(c, 'X' | '-' | '/'))?;
    at = spaces(chars, at + 1);
    let mut high_second = false;
    if chars.get(at) == Some(&'H') {
        (high_second, at) = (true, spaces(chars, at + 1));
        if chars.get(at) == Some(&'=') {
            at = spaces(chars, at + 1);
        }
    }
    let second = number(chars, at)?;
    let (unit_b, mut to) = unit(chars, second.to);
    if let Some(end) = high(chars, to) {
        (high_second, to) = (true, end);
    } else if let Some(end) = word(chars, spaces(chars, to), "W") {
        (high_first, to) = (true, end);
    }
    high_second |= wide_first;
    let all = |low: f64, high: f64| [first, second].iter().all(|n| (low..=high).contains(&n.value));
    let whole = first.decimals + second.decimals == 0;
    let halves = [first, second].iter().all(|n| n.decimals <= 1 && (n.value * 2.0).fract() == 0.0);
    let given = unit_b.or(unit_a);
    let (mm, dm) = match given {
        Some(mm) => (mm, false),
        None if all(LEAST_MM, WIDEST_MM) && whole => (1.0, false),
        None if all(4.0, 36.0) && halves => (100.0, true),
        None if all(0.3, 9.0) && !whole => (1000.0, false),
        None if all(40.0, 300.0) && whole => (10.0, false),
        None => return None,
    };
    // The names of sections repeat themselves: `10-10`.
    if by == '-' && first == (Number { to: first.to, ..second }) && !standard {
        return None;
    }
    let (a, b) = (first.value * mm, second.value * mm);
    // The standards of marks put the height first: `21-9`, `1840-1220`, `21 x 9`.
    let height_first = high_first || !high_second && (by == '-' || standard && dm);
    let (width_mm, height_mm) = if height_first { (b, a) } else { (a, b) };
    let real = (LEAST_MM..=WIDEST_MM).contains(&width_mm) && (LEAST_MM..=HIGHEST_MM).contains(&height_mm);
    let named = high_first != high_second;
    let weak = !named && !(standard && (dm || mm == 1.0));
    real.then_some((Size { width_mm, height_mm, named, weak, guess: mm == 10.0 && given.is_none() }, to))
}

enum Token {
    Word(String),
    Number(Number),
    Sign(char),
}

fn tokens(chars: &[char]) -> Vec<Token> {
    let mut out = Vec::new();
    let mut at = 0;
    while at < chars.len() {
        let c = chars[at];
        if let Some(n) = number(chars, at) {
            at = n.to;
            out.push(Token::Number(n));
        } else if c.is_alphabetic() {
            let word: String = chars[at..].iter().take_while(|c| c.is_alphabetic()).collect();
            at += word.chars().count();
            out.push(Token::Word(word));
        } else {
            at += 1;
            if c != ' ' {
                out.push(Token::Sign(c));
            }
        }
    }
    out
}

/// The beginnings of words that name an opening.
const OPENINGS: [&str; 5] = ["OPENING", "WINDOW", "DOOR", "GATE", "GLAZ"];

fn is_opening(word: &str) -> bool {
    OPENINGS.iter().any(|o| word.starts_with(o)) || begins_with(word, &cyrillic::OPENINGS)
}

/// The height of an opening and of its lower edge: `opening h = 2070`, `window h = 1500, sill 850`. `named` is so when a mark
/// stands before.
fn heights(chars: &[char], named: bool) -> (Option<f64>, Option<f64>) {
    #[derive(Clone, Copy, PartialEq)]
    enum Of {
        Height,
        Bottom,
    }
    let tokens = tokens(chars);
    let (mut height, mut bottom) = (None, None);
    let mut at = 0;
    while at < tokens.len() {
        let is_low = |w: &str| w == "SILL" || w == "BOTTOM" || begins_with(w, &cyrillic::BOTTOM);
        let begins = |t: &Token| match t {
            Token::Word(w) if w == "H" || w == "HEIGHT" || w == "HIGH" || begins_with(w, &cyrillic::HEIGHT) => Some(None),
            Token::Word(w) if is_low(w) => Some(Some(Of::Bottom)),
            _ => None,
        };
        // The head of a window is measured from the floor: it is no height of the opening.
        if matches!(&tokens[at], Token::Word(w) if w == "HEAD") {
            at += 2;
            continue;
        }
        let Some(mut of) = begins(&tokens[at]) else {
            at += 1;
            continue;
        };
        // `h = 900 … on the door frame` is about something else.
        let named = named || tokens[..at].iter().any(|t| matches!(t, Token::Word(w) if is_opening(w)));
        at += 1;
        let (mut words, mut equals, mut below) = (0, false, false);
        while let Some(token) = tokens.get(at) {
            match token {
                // `sill height 900` goes on about the sill.
                Token::Word(w) if words < 3 && (begins(token) != Some(None) || w == "HEIGHT" && of == Some(Of::Bottom)) => {
                    words += 1;
                    if one_of(w, &cyrillic::UNDER) || is_low(w) {
                        of = Some(Of::Bottom);
                    } else if of.is_none() && is_opening(w) {
                        of = Some(Of::Height);
                    }
                }
                Token::Sign('=') => equals = true,
                Token::Sign('-') => below |= equals,
                Token::Sign(':' | '.' | '+') => {}
                Token::Number(n) => {
                    let unit = match tokens.get(at + 1) {
                        Some(Token::Word(w)) => [("MM", 1.0), ("CM", 10.0), ("M", 1000.0)].iter().find(|u| u.0 == w).map(|u| u.1),
                        _ => None,
                    };
                    let mm = unit.or(match n.value {
                        0.0 => Some(1.0),
                        v if v >= LEAST_MM => Some(1.0),
                        v if v < 10.0 && n.decimals > 0 => Some(1000.0),
                        _ => None,
                    });
                    if let Some(mm) = mm.map(|mm| mm * n.value).filter(|_| !below && (named || of == Some(Of::Height))) {
                        match of.unwrap_or(if height.is_some() { Of::Bottom } else { Of::Height }) {
                            Of::Height if (LEAST_MM..=HIGHEST_MM).contains(&mm) => height = height.or(Some(mm)),
                            Of::Bottom if mm <= HIGHEST_MM => bottom = bottom.or(Some(mm)),
                            _ => {}
                        }
                    }
                    at += 1;
                    break;
                }
                _ => break,
            }
            at += 1;
        }
    }
    (height, bottom)
}

/// The mark at the beginning of the text, and the size in it or after it.
fn mark(text: &str, chars: &[char]) -> Option<(Mark, OpeningUse, Trust, Option<Size>)> {
    let letters: String = chars.iter().take_while(|c| c.is_alphabetic()).collect();
    let (usage, trust, position) = named(&letters)?;
    let after = letters.chars().count();
    let gap = chars[after..].iter().take(3).take_while(|c| matches!(c, ' ' | '-' | '.' | '№')).count();
    let start = after + gap;
    let marked = |to: usize| {
        let text: String = text.trim().chars().take(to).collect();
        Mark { key: key(&text), text: text.trim_end().to_owned() }
    };
    // A position is numbered, a standard name is not; one mark may be both.
    let standard = !position;
    let sized = size(chars, start, standard).filter(|(_, from, _)| trust != Trust::Elsewhere && (*from == start || standard && *from <= start + 12));
    if let Some((mut size, from, mut to)) = sized
        && (from == start || !chars.get(start).is_some_and(char::is_ascii_digit))
    {
        // `Window 1200x1500` has a size and no mark.
        if matches!(letters.as_str(), "WINDOW" | "DOOR") {
            return None;
        }
        // Letters of the hand: `21-9L`.
        let hand = chars[to..].iter().take_while(|c| c.is_alphabetic()).count();
        to += if hand <= 2 { hand } else { 0 };
        size.weak |= !standard;
        return Some((marked(to), usage, trust, Some(size)));
    }
    let mut to = start;
    let first = number(chars, start).filter(|n| n.to - start <= 3 + if n.decimals > 0 { n.decimals + 1 } else { 0 })?;
    to = to.max(first.to);
    while matches!(chars.get(to), Some('.' | '-' | '/' | ','))
        && let Some(next) = number(chars, to + 1).filter(|n| n.value < 1000.0)
    {
        to = next.to;
    }
    let single = to == first.to && first.decimals == 0;
    let dashed = chars.get(after) == Some(&'-');
    let pipe = one_of(&letters, &cyrillic::PIPES) && single && !dashed && PIPES.contains(&first.value);
    if pipe || first.value == 0.0 || first.value >= 100.0 && one_of(&letters, &cyrillic::DIAMETERS) {
        return None;
    }
    let tail: String = chars[to..].iter().take_while(|c| c.is_alphabetic()).collect();
    match tail.chars().count() {
        0 => {}
        _ if matches!(tail.as_str(), "M" | "MM" | "CM") || one_of(&tail, &cyrillic::PIECES) => return None,
        n @ 1..=2 => to += n,
        _ => return None,
    }
    let rest = &chars[spaces(chars, to)..];
    let steel = rest.first() == Some(&'A') && rest.get(1).is_some_and(char::is_ascii_digit);
    let another = matches!(rest.first(), Some(',' | ';' | '+' | '/' | '&')) && rest.get(spaces(rest, 1)).is_some_and(|c| c.is_alphabetic());
    if steel || another || rest.first() == Some(&'=') {
        return None;
    }
    let after = size(chars, to, standard).map(|(size, ..)| Size { weak: size.guess, ..size });
    Some((marked(to), usage, trust, after))
}

/// What is done to an opening that is there: such words name no opening of the plan.
const WORKS: [&str; 10] = ["REMOVE", "DEMOLISH", "FILL", "INFILL", "CLOSE", "BLOCK", "BRICK", "RELOCATE", "MOVE", "AT"];

/// A size in a cell of a schedule: a number alone is not one.
pub fn size_in(text: &str) -> Option<Size> {
    size(&folded(text), 0, false).map(|(size, ..)| Size { weak: false, ..size })
}

/// None when the text is about something else. `known` is a layer or a schedule of windows and doors.
pub fn read(text: &str, known: bool) -> Option<Said> {
    let chars = folded(text);
    if chars.is_empty() || chars.len() > 200 {
        return None;
    }
    let whole: String = chars.iter().collect();
    let has = |own: &[&str], list: &[String]| holds(&whole, own, list);
    let by_words = match (has(&["WINDOW", "GLAZ"], &cyrillic::WINDOWS), has(&["DOOR", "GATE"], &cyrillic::DOORS)) {
        (true, false) => Some(OpeningUse::Window),
        (false, true) => Some(OpeningUse::Door),
        _ => None,
    };
    let trusted = mark(text, &chars).filter(|(_, _, trust, size)| match trust {
        Trust::Whole => true,
        Trust::WithSize => size.is_some(),
        Trust::Elsewhere => known,
    });
    let (height_mm, bottom_mm) = heights(&chars, trusted.is_some());
    if let Some((mark, usage, _, size)) = trusted {
        return Some(Said { mark: Some(mark), usage: by_words.or(Some(usage)), size, height_mm, bottom_mm, sure: true });
    }
    // A hatch is called a door too.
    let worded = has(&OPENINGS, &cyrillic::OPENINGS) && !has(&["HATCH"], &cyrillic::HATCHWAY);
    let size = size(&chars, 0, false).map(|s| Size { weak: s.0.weak && !worded, ..s.0 });
    let is_plastic = whole.starts_with("PVC") || whole.starts_with("UPVC") || begins_with(&whole, &cyrillic::PLASTIC);
    let plastic = is_plastic && chars.len() <= 40 && !has(&["PIPE", "MEMBRANE", "DUCT"], &cyrillic::NOT_FRAMES);
    if !worded && !plastic {
        // The numbers alone.
        let bare = chars.iter().all(|c| !c.is_alphabetic() || matches!(c, 'X' | 'H' | 'M' | 'W'));
        return size.filter(|size| bare && !size.guess).map(|size| Said { size: Some(size), ..Said::default() });
    }
    // `Front door`, but not `Door frame` and not `Remove door`.
    let words: Vec<&str> = whole.split(|c: char| !c.is_alphabetic()).filter(|w| !w.is_empty()).collect();
    let subject = words.iter().position(|w| one_of(w, &cyrillic::SUBJECTS));
    let told_which = |w: &&str| cyrillic::ENDINGS.iter().any(|e| w.ends_with(e.as_str()));
    // `Window 1510x1460(h)` is named by what stands before the size.
    let before = whole.split(|c: char| c.is_ascii_digit()).next().unwrap_or_default();
    let last = before.split(|c: char| !c.is_alphabetic()).rfind(|w| !w.is_empty());
    let own = last.is_some_and(|w| matches!(w, "WINDOW" | "DOOR" | "OPENING" | "GATE")) && !words.iter().any(|w| WORKS.contains(w));
    let named = words.len() <= 4 && (own || subject.is_some_and(|at| words[..at].iter().all(told_which)));
    let size = size.filter(|size| named || !size.guess);
    let sized = size.is_some() || height_mm.is_some();
    if !sized && bottom_mm.is_none() && !named && !plastic {
        return None;
    }
    let mark = plastic.then(|| Mark { text: text.trim().to_owned(), key: key(text) });
    Some(Said { mark, usage: by_words, size, height_mm, bottom_mm, sure: worded && sized && chars.len() <= 60 })
}

#[cfg(test)]
mod tests {
    use super::*;
    use OpeningUse::{Door, Window};

    #[test]
    fn marks_of_windows_and_doors() {
        for (text, usage, key) in [("W-1", Window, "W1"), ("w - 3.5", Window, "W3.5"), ("W3a", Window, "W3A"), ("D-2", Door, "D2"), ("D101", Door, "D101"), ("DR 12", Door, "DR12"), ("D-2-1", Door, "D2-1"), ("W-1 (2)", Window, "W1")] {
            let said = read(text, true).unwrap_or_else(|| panic!("{text} is not read"));
            assert_eq!((said.usage, said.mark.map(|m| m.key), said.sure), (Some(usage), Some(key.to_owned()), true), "{text}");
            assert_eq!(read(text, false), None, "{text}: anywhere else it may be a diameter or an axis");
        }
        assert_eq!(read("Door 7", false).unwrap().mark.unwrap().key, "DOOR7");
        for other in ["D=25", "D25mm", "D16 A400", "D-1, D-2", "Kitchen", "1", "3600", "±0.000"] {
            assert_eq!(read(other, true), None, "{other}");
        }
    }

    #[test]
    fn sizes_are_written_in_many_ways() {
        for (text, drawn, size) in [
            ("W-1 1500x1400", 1500.0, (1500.0, 1400.0)),
            ("W-1 1500x1400", 1400.0, (1400.0, 1500.0)),
            ("Window 1510x1460(h)", 1300.0, (1510.0, 1460.0)),
            ("door 0.9x2.1", 900.0, (900.0, 2100.0)),
            ("door 2.1*0.9 m", 900.0, (900.0, 2100.0)),
            ("door 900W x 2100H", 600.0, (900.0, 2100.0)),
            ("door 2100H x 900W", 600.0, (900.0, 2100.0)),
            ("uPVC 1500×1400", 1500.0, (1500.0, 1400.0)),
            ("1500/1400", 1500.0, (1500.0, 1400.0)),
        ] {
            let got = read(text, true).and_then(|s| s.size).and_then(|s| s.at(drawn));
            assert_eq!(got.unwrap_or_default(), size, "{text}");
        }
        assert!(read("10-10", false).is_none() && read("40*40*4", false).is_none() && read("Ceramic tile 300x600mm", false).is_none());
        assert!(size_in("EN 14351-1").is_none());
    }

    #[test]
    fn heights_are_read_only_where_an_opening_is_named() {
        let of = |text: &str| read(text, true).map(|s| (s.height_mm, s.bottom_mm, s.usage));
        assert_eq!(of("opening h = 2070"), Some((Some(2070.0), None, None)));
        assert_eq!(of("window h = 1500, sill 850"), Some((Some(1500.0), Some(850.0), Some(Window))));
        assert_eq!(of("Window, sill height 0.9 m"), Some((None, Some(900.0), Some(Window))));
        assert_eq!(of("W-3 h=1500"), Some((Some(1500.0), None, Some(Window))));
        assert_eq!(of("Window, head height 2100, sill 900"), Some((None, Some(900.0), Some(Window))));
        assert_eq!(of("Front door"), Some((None, None, Some(Door))));
        for other in ["h=2500mm", "h = 300 (socket) above the floor", "Door frame", "Remove door", "widen the opening to 1000mm"] {
            assert_eq!(of(other), None, "{other}");
        }
    }
}
