//! The text of an IFC file (ISO 10303-21): numbered entities with their attributes.

use std::collections::HashMap;

/// Deeper lists are met only in spoilt files.
const MAX_DEPTH: usize = 64;

#[derive(Clone, Debug, PartialEq)]
pub enum Val {
    /// `$` and `*`.
    Null,
    Number(f64),
    Text(String),
    /// `.T.`, `.POSITIVE.`.
    Name(String),
    Ref(u64),
    List(Vec<Val>),
    /// `IFCARCINDEX((1,2,3))`: the three points of an arc of a curve, unlike a line through them.
    Arc(Vec<Val>),
}

impl Val {
    pub fn number(&self) -> Option<f64> {
        match self {
            Val::Number(v) => Some(*v),
            _ => None,
        }
    }

    pub fn id(&self) -> Option<u64> {
        match self {
            Val::Ref(id) => Some(*id),
            _ => None,
        }
    }

    pub fn text(&self) -> Option<&str> {
        match self {
            Val::Text(t) | Val::Name(t) => Some(t),
            _ => None,
        }
    }

    pub fn list(&self) -> &[Val] {
        match self {
            Val::List(l) => l,
            _ => &[],
        }
    }

    /// The numbers of a list: a point or a direction.
    pub fn numbers(&self) -> Vec<f64> {
        self.list().iter().filter_map(Val::number).collect()
    }

    pub fn ids(&self) -> impl Iterator<Item = u64> + '_ {
        self.list().iter().filter_map(Val::id)
    }
}

pub struct Entity {
    /// In capitals: `IFCWALL`.
    pub kind: String,
    pub args: Vec<Val>,
}

pub struct File {
    pub schema: String,
    pub entities: HashMap<u64, Entity>,
    /// Numbers in the order of the file, so that the reading is the same every time.
    pub order: Vec<u64>,
}

struct Reader<'a> {
    text: &'a [u8],
    at: usize,
}

impl Reader<'_> {
    fn space(&mut self) {
        loop {
            while self.text.get(self.at).is_some_and(u8::is_ascii_whitespace) {
                self.at += 1;
            }
            if !self.text[self.at..].starts_with(b"/*") {
                return;
            }
            let end = self.text[self.at..].windows(2).position(|w| w == b"*/");
            self.at = end.map_or(self.text.len(), |e| self.at + e + 2);
        }
    }

    fn peek(&mut self) -> Option<u8> {
        self.space();
        self.text.get(self.at).copied()
    }

    fn eat(&mut self, c: u8) -> bool {
        let found = self.peek() == Some(c);
        if found {
            self.at += 1;
        }
        found
    }

    fn word(&mut self) -> String {
        self.space();
        let start = self.at;
        while self.text.get(self.at).is_some_and(|c| c.is_ascii_alphanumeric() || *c == b'_' || *c == b'-') {
            self.at += 1;
        }
        String::from_utf8_lossy(&self.text[start..self.at]).to_ascii_uppercase()
    }

    /// A string from its opening quote.
    fn string(&mut self) -> Option<String> {
        self.at += 1;
        let mut raw = Vec::new();
        loop {
            match *self.text.get(self.at)? {
                b'\'' if self.text.get(self.at + 1) == Some(&b'\'') => {
                    raw.push(b'\'');
                    self.at += 2;
                }
                b'\'' => {
                    self.at += 1;
                    return Some(decoded(&raw));
                }
                c => {
                    raw.push(c);
                    self.at += 1;
                }
            }
        }
    }

    fn value(&mut self, depth: usize) -> Option<Val> {
        if depth > MAX_DEPTH {
            return None;
        }
        Some(match self.peek()? {
            b'$' | b'*' => {
                self.at += 1;
                Val::Null
            }
            b'#' => {
                self.at += 1;
                Val::Ref(self.word().parse().ok()?)
            }
            b'\'' => Val::Text(self.string()?),
            b'"' => {
                self.at += 1;
                self.word();
                self.eat(b'"');
                Val::Null
            }
            b'.' => {
                self.at += 1;
                let name = self.word();
                self.eat(b'.');
                Val::Name(name)
            }
            b'(' => Val::List(self.values(depth + 1)?),
            c if c.is_ascii_digit() || c == b'-' || c == b'+' => {
                let start = self.at;
                while self.text.get(self.at).is_some_and(|c| c.is_ascii_digit() || b"+-.eE".contains(c)) {
                    self.at += 1;
                }
                Val::Number(std::str::from_utf8(&self.text[start..self.at]).ok()?.parse().ok()?)
            }
            // A value with its type said: IFCLABEL('x').
            c if c.is_ascii_alphabetic() => {
                let kind = self.word();
                match self.values(depth + 1)?.pop().unwrap_or(Val::Null) {
                    Val::List(numbers) if kind.eq_ignore_ascii_case("IFCARCINDEX") => Val::Arc(numbers),
                    value => value,
                }
            }
            _ => return None,
        })
    }

    /// A list from its opening bracket.
    fn values(&mut self, depth: usize) -> Option<Vec<Val>> {
        if !self.eat(b'(') {
            return None;
        }
        let mut out = Vec::new();
        if self.eat(b')') {
            return Some(out);
        }
        loop {
            out.push(self.value(depth)?);
            if self.eat(b')') {
                return Some(out);
            }
            if !self.eat(b',') {
                return None;
            }
        }
    }
}

/// `\X2\04210442\X0\`, `\X\D0`, `\S\c` and doubled backslashes of the standard; bytes outside ASCII are taken as UTF-8.
fn decoded(raw: &[u8]) -> String {
    let text = String::from_utf8_lossy(raw);
    if !text.contains('\\') {
        return text.into_owned();
    }
    let mut out = String::new();
    let mut rest = &*text;
    while let Some(at) = rest.find('\\') {
        out.push_str(&rest[..at]);
        rest = &rest[at..];
        if let Some(body) = rest.strip_prefix("\\X2\\").or_else(|| rest.strip_prefix("\\X4\\")) {
            let digits = if rest.as_bytes()[2] == b'2' { 4 } else { 8 };
            let end = body.find("\\X0\\").unwrap_or(body.len());
            let hex: Vec<char> = body[..end].chars().collect();
            let codes = hex.chunks(digits).filter_map(|c| u32::from_str_radix(&c.iter().collect::<String>(), 16).ok());
            if digits == 4 {
                let units: Vec<u16> = codes.map(|c| c as u16).collect();
                out.push_str(&String::from_utf16_lossy(&units));
            } else {
                out.extend(codes.filter_map(char::from_u32));
            }
            rest = body.get(end + 4..).unwrap_or("");
        } else if let Some(code) = rest.strip_prefix("\\X\\").and_then(|b| u8::from_str_radix(b.get(..2)?, 16).ok()) {
            out.push(char::from(code));
            rest = &rest[5..];
        } else if let Some(c) = rest.strip_prefix("\\S\\").and_then(|b| b.chars().next()) {
            out.extend(char::from_u32(c as u32 + 128));
            rest = &rest[3 + c.len_utf8()..];
        } else if rest.starts_with("\\\\") {
            out.push('\\');
            rest = &rest[2..];
        } else {
            out.push('\\');
            rest = &rest[1..];
        }
    }
    out.push_str(rest);
    out
}

pub fn is_step(bytes: &[u8]) -> bool {
    let head = bytes.strip_prefix(b"\xEF\xBB\xBF").unwrap_or(bytes);
    head.iter().skip_while(|c| c.is_ascii_whitespace()).take(13).eq(b"ISO-10303-21;".iter())
}

/// None when the text breaks off or is not what the standard says, with the place as the number of the line.
pub fn read(bytes: &[u8]) -> Result<File, usize> {
    let mut r = Reader { text: bytes, at: 0 };
    let line = |at: usize| bytes[..at.min(bytes.len())].iter().filter(|&&c| c == b'\n').count() + 1;
    let find = |from: usize, what: &[u8]| bytes[from..].windows(what.len()).position(|w| w == what).map(|p| from + p);
    let schema = find(0, b"FILE_SCHEMA").and_then(|p| {
        r.at = p + b"FILE_SCHEMA".len();
        r.values(0)?.first()?.list().first()?.text().map(str::to_owned)
    });
    r.at = find(0, b"DATA;").ok_or(1_usize)? + 5;
    let mut out = File { schema: schema.unwrap_or_default(), entities: HashMap::new(), order: Vec::new() };
    loop {
        match r.peek() {
            Some(b'#') => r.at += 1,
            Some(b'E') => return Ok(out),
            _ => return Err(line(r.at)),
        }
        let id: u64 = r.word().parse().map_err(|_| line(r.at))?;
        if !r.eat(b'=') {
            return Err(line(r.at));
        }
        if r.peek() == Some(b'(') {
            // An entity of several types at once: not met among those that are read here.
            r.at += 1;
            while r.peek().is_some_and(|c| c != b')') {
                r.word();
                r.values(0).ok_or_else(|| line(r.at))?;
            }
            r.at += 1;
        } else {
            let kind = r.word();
            let args = r.values(0).ok_or_else(|| line(r.at))?;
            out.order.push(id);
            out.entities.insert(id, Entity { kind, args });
        }
        if !r.eat(b';') {
            return Err(line(r.at));
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn strings_of_every_way_of_writing() {
        let told = |s: &str| decoded(s.as_bytes());
        assert_eq!(told("\\X2\\004D00FC006C006C\\X0\\ 1"), "Müll 1");
        assert_eq!(told("\\X\\E9 \\S\\D a\\\\b"), "é Ä a\\b");
        assert_eq!(told("Wände"), "Wände");
    }

    #[test]
    fn entities_and_their_values() {
        let file = read(b"ISO-10303-21;\nHEADER;FILE_SCHEMA(('IFC4'));ENDSEC;\nDATA;\n/* c */ #1= IFCX('it''s',$,*,.T.,(#2,-1.5E2),IFCLABEL('l'));\nENDSEC;\n").unwrap();
        assert_eq!(file.schema, "IFC4");
        let args = &file.entities[&1].args;
        assert_eq!(args, &[Val::Text("it's".into()), Val::Null, Val::Null, Val::Name("T".into()), Val::List(vec![Val::Ref(2), Val::Number(-150.0)]), Val::Text("l".into())]);
        assert_eq!(read(b"DATA;\n#1=IFCX('a'\n").err(), Some(3));
    }
}
