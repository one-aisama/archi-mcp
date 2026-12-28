//! Text as a person sees it: without Unicode escapes, control sequences and MTEXT formatting.

/// Names and single-line texts.
pub fn plain(raw: &str) -> String {
    let mut out = String::new();
    let mut rest = unicode(raw);
    for (code, symbol) in [("%%c", "⌀"), ("%%C", "⌀"), ("%%d", "°"), ("%%D", "°"), ("%%p", "±"), ("%%P", "±"), ("%%u", ""), ("%%U", ""), ("%%o", ""), ("%%O", ""), ("%%%", "%")] {
        rest = rest.replace(code, symbol);
    }
    out.push_str(rest.trim());
    out
}

fn unicode(raw: &str) -> String {
    let mut out = String::new();
    let mut rest = raw;
    while let Some(at) = rest.find("\\U+") {
        out.push_str(&rest[..at]);
        let decoded = rest.get(at + 3..at + 7).and_then(|hex| u32::from_str_radix(hex, 16).ok()).and_then(char::from_u32);
        match decoded {
            Some(c) => {
                out.push(c);
                rest = &rest[at + 7..];
            }
            None => {
                out.push_str("\\U+");
                rest = &rest[at + 3..];
            }
        }
    }
    out.push_str(rest);
    out
}

pub fn mtext(raw: &str) -> String {
    let source = unicode(raw);
    let mut chars = source.chars();
    let mut out = String::new();
    while let Some(c) = chars.next() {
        match c {
            '{' | '}' => {}
            '\\' => match chars.next() {
                Some('P' | 'N' | 'X' | '~') => out.push(' '),
                Some(literal @ ('\\' | '{' | '}')) => out.push(literal),
                Some('L' | 'l' | 'O' | 'o' | 'K' | 'k') | None => {}
                // Stacked text such as a fraction.
                Some('S') => out.extend(chars.by_ref().take_while(|&c| c != ';').map(|c| if c == '^' || c == '#' { '/' } else { c })),
                Some('f' | 'F' | 'H' | 'W' | 'C' | 'c' | 'T' | 'Q' | 'A' | 'p') => {
                    chars.by_ref().find(|&c| c == ';');
                }
                Some(other) => out.extend(['\\', other]),
            },
            '^' => match chars.next() {
                Some('I' | 'J' | 'M') => out.push(' '),
                Some(' ') | None => out.push('^'),
                Some(other) => out.extend(['^', other]),
            },
            _ => out.push(c),
        }
    }
    plain(&out)
}
