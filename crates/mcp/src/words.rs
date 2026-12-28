//! Words of a text by their stems, so that any form of a word finds any other form of it.

use std::sync::LazyLock;

use frostem::{Algorithm, Stemmer};

/// One place in a text with everything it may be found by.
#[derive(Clone, Debug, PartialEq)]
pub struct Word {
    /// Where the word stands in the text, in bytes.
    pub start: usize,
    pub end: usize,
    pub forms: Vec<String>,
}

static ENGLISH: LazyLock<Stemmer> = LazyLock::new(|| Stemmer::new(Algorithm::English));

/// Spellings of one word, and words that people write both together and apart: the way they are stored.
const SPELLED: &[(&str, &str)] = &[("colour", "color"), ("metre", "meter"), ("centre", "center"), ("grey", "gray"), ("storey", "story"), ("mould", "mold"), ("aluminium", "aluminum"), ("modelling", "modeling"), ("levelled", "leveled"), ("labelled", "labeled")];

pub fn stem(word: &str) -> String {
    let mut small = word.to_lowercase();
    if let Some(bare) = small.strip_suffix("'s") {
        small.truncate(bare.len());
    }
    for (other, usual) in SPELLED {
        if let Some(rest) = small.strip_prefix(other) {
            small = format!("{usual}{rest}");
        }
    }
    ENGLISH.stem(&small).into_owned()
}

pub fn words(text: &str) -> Vec<Word> {
    let mut out: Vec<Word> = Vec::new();
    let mut chars = text.char_indices().peekable();
    while let Some((start, first)) = chars.find(|(_, c)| c.is_alphanumeric()) {
        let mut end = start + first.len_utf8();
        while let Some(&(at, c)) = chars.peek() {
            let next = text[at + c.len_utf8()..].chars().next();
            // A sign counts only between two digits, and an apostrophe only inside a word.
            let inside = c.is_alphanumeric()
                || matches!(c, '.' | ',') && text[..at].ends_with(|p: char| p.is_ascii_digit()) && next.is_some_and(|n| n.is_ascii_digit())
                || c == '\'' && next.is_some_and(char::is_alphabetic) && text[..at].ends_with(char::is_alphabetic);
            if !inside {
                break;
            }
            end = at + c.len_utf8();
            chars.next();
        }
        out.push(Word { start, end, forms: vec![stem(&text[start..end])] });
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn forms_and_spellings_of_a_word_meet() {
        for (a, b) in [("walls", "wall"), ("dimensioning", "dimensions"), ("Colours", "color"), ("wall's", "walls"), ("storeys", "stories"), ("centre", "center")] {
            assert_eq!(stem(a), stem(b), "{a} {b}");
        }
        let said: Vec<String> = words("Cut a 2.5 m opening, then tag it").into_iter().map(|w| w.forms[0].clone()).collect();
        assert_eq!(said, ["cut", "a", "2.5", "m", "open", "then", "tag", "it"]);
    }
}
