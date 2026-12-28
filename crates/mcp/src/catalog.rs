//! Search among the commands of the add-in by what people say.
//!
//! A command goes by many names: its own, the beginning of its title and what people call it besides (`words`). A request is compared with them
//! word by word, in any form of a word, and the fewer commands know a word, the more it says. No command is mentioned here: a new one is found
//! as soon as the add-in lists it.

use std::collections::{HashMap, HashSet};
use std::rc::Rc;

use serde_json::Value;

use crate::reply::Refusal;
use crate::words::words;

/// How much a word counts by where a command has it: being its name, in a longer name, in the rest of the title, in the name of a field, in the group,
/// elsewhere in what is said of the fields.
const NAME: f64 = 1.0;
const PART: f64 = 0.75;
const TITLE: f64 = 0.45;
const FIELD: f64 = 0.3;
const GROUP: f64 = 0.25;
const TEXT: f64 = 0.06;
/// What follows a preposition only says where or what for: 'a beam between columns' is about a beam.
const AFTER: f64 = 0.6;
/// A name counts once more by how much of it is said, and more than whole when its words stand in the request one after another.
const WHOLE: f64 = 0.6;
const IN_A_ROW: f64 = 1.5;
/// So does the word that a request begins with when a name begins with it too. A word that says less than this, like 'make', begins nothing.
const FIRST: f64 = 0.5;
const COMMON: f64 = 1.5;
/// A ready job goes before the steps it is made of.
const JOB: f64 = 1.15;
/// What fits this many times worse than the best is noise.
const NOISE: f64 = 0.25;

const PREPOSITIONS: &[&str] = &[
    "in", "on", "to", "of", "from", "for", "with", "by", "at", "between", "into", "onto", "under", "over", "above", "below", "near", "along", "through", "without", "around", "across", "inside", "outside", "before", "after", "as", "per", "against", "beside",
    "behind", "within", "upon", "off",
];
const EMPTY: &[&str] = &[
    "and", "or", "not", "is", "are", "be", "it", "its", "the", "a", "an", "all", "every", "each", "this", "that", "these", "those", "my", "our", "your", "their", "some", "any", "i", "we", "you", "me", "us", "need", "want", "please", "can", "could",
    "should", "would", "let", "get", "put", "lay", "show", "bring", "just", "so", "there", "here", "one", "ones", "them", "they", "do", "does", "how", "what", "which", "where", "when", "if", "then", "also", "same", "have", "has", "will",
];
/// What titles begin with when they say what is done and not what is made. English verbs cannot be told by their endings.
const VERBS: &[&str] = &[
    "accept", "acquire", "add", "align", "apply", "attach", "build", "cap", "check", "clear", "color", "compare", "connect", "convert", "copy",
    "create", "cut", "delete", "dimension", "disassemble", "display", "divide", "draw", "enable", "enter", "explode", "export", "extend", "fill",
    "find", "fit", "group", "import", "insert", "insulate", "join", "keep", "lay", "load", "make", "measure", "mirror", "monitor", "move", "number",
    "open", "paint", "pin", "place", "publish", "put", "read", "reload", "remove", "rename", "repeat", "replace", "rotate", "run", "save", "set",
    "show", "size", "specify", "split", "synchronize", "tag", "take", "trim", "undo", "ungroup", "unjoin", "unload", "write",
];

#[derive(Clone, PartialEq)]
enum Token {
    /// By everything it may be found by: the same word in another form, or another word that looks like it.
    Word(Vec<String>),
    /// Says nothing alone, but tells 'cut in' from 'cut out'.
    Joint(String),
}

impl Token {
    fn forms(&self) -> &[String] {
        match self {
            Self::Word(forms) => forms,
            Self::Joint(_) => &[],
        }
    }

    fn meets(&self, other: &Self) -> bool {
        match (self, other) {
            (Self::Joint(a), Self::Joint(b)) => a == b,
            _ => self.forms().iter().any(|f| other.forms().contains(f)),
        }
    }
}

/// The words of a text with the places they stand at.
fn tokens(text: &str) -> impl Iterator<Item = (&str, Token)> {
    words(text).into_iter().map(|w| {
        let said = &text[w.start..w.end];
        let small = said.to_lowercase();
        if PREPOSITIONS.contains(&small.as_str()) || EMPTY.contains(&small.as_str()) {
            return (said, Token::Joint(small));
        }
        (said, Token::Word(w.forms))
    })
}

/// Texts are repeated from command to command, and taking a word apart costs more than looking up a text.
type Seen<'a> = HashMap<&'a str, Rc<[Token]>>;

fn split<'a>(seen: &mut Seen<'a>, text: &'a str) -> Rc<[Token]> {
    seen.entry(text).or_insert_with(|| tokens(text).map(|t| t.1).collect()).clone()
}

fn verb(word: &str) -> bool {
    VERBS.contains(&word.to_lowercase().as_str())
}

/// What a title calls its command: everything before the first preposition or sign, or several names through commas. A title that begins with a verb
/// goes on with what the verb is about: that belongs to the name too, but says little alone, and 'element' says nothing. True for such a title.
fn called(title: &str) -> (Vec<String>, bool) {
    let first = title.split([':', ';', '.', '(', '—', '–']).next().unwrap_or_default();
    let mut names = vec![Vec::<&str>::new()];
    for word in first.split_whitespace() {
        let bare = word.trim_end_matches(',');
        let small = bare.to_lowercase();
        // 'Type of cornice' is one name.
        let kind = small == "of" && names.len() == 1 && names[0].len() == 1 && names[0][0].eq_ignore_ascii_case("type");
        if PREPOSITIONS.contains(&small.as_str()) && !kind {
            break;
        }
        if small == "or" || small == "and" {
            names.push(Vec::new());
            continue;
        }
        names.last_mut().expect("there is always one").push(bare);
        if bare.len() < word.len() {
            names.push(Vec::new());
        }
    }
    names.retain(|n| !n.is_empty());
    let Some(lead) = names.first().cloned() else { return (Vec::new(), false) };
    if verb(lead[0]) {
        let alone = lead[1..].iter().find(|w| !EMPTY.contains(&w.to_lowercase().as_str())).is_some_and(|about| about.to_lowercase().starts_with("element"));
        return (vec![if alone { lead[0].to_owned() } else { lead.join(" ") }], true);
    }
    // 'Type of cornice, belt, baseboard', 'steel beam, column': what stands before the first of them belongs to every one.
    let common = lead[..lead.len() - 1].join(" ");
    let whole = |(i, n): (usize, &Vec<&str>)| if i > 0 && lead.len() > 1 && n.len() == 1 { format!("{common} {}", n[0]) } else { n.join(" ") };
    (names.iter().enumerate().map(whole).collect(), false)
}

/// The names of all fields with what is said of them, fields inside of others too.
fn fields<'a>(schema: &'a Value, see: &mut impl FnMut(&'a str, &'a str)) {
    for (name, field) in schema["properties"].as_object().into_iter().flatten() {
        see(name, field["description"].as_str().unwrap_or_default());
        fields(field, see);
        fields(&field["items"], see);
    }
}

fn text<'a>(command: &'a Value, key: &str) -> &'a str {
    command[key].as_str().unwrap_or_default()
}

/// A command, or the two that make and change the same kind of element.
#[derive(Clone, Copy)]
pub struct Entry<'a> {
    pub command: &'a Value,
    pub twin: Option<&'a Value>,
}

/// The commands with their making and changing put together.
pub fn entries(commands: &[Value]) -> Vec<Entry<'_>> {
    let named: HashMap<&str, &Value> = commands.iter().map(|c| (text(c, "name"), c)).collect();
    let of = |kind: &str, action: &str| named.get(format!("{kind}.{action}").as_str()).copied();
    commands
        .iter()
        .filter(|c| text(c, "name").strip_suffix(".change").is_none_or(|kind| of(kind, "create").is_none()))
        .map(|command| Entry { command, twin: text(command, "name").strip_suffix(".create").and_then(|kind| of(kind, "change")) })
        .collect()
}

struct Known<'a> {
    entry: Entry<'a>,
    names: Vec<Rc<[Token]>>,
    /// How much each word counts here.
    weight: HashMap<String, f64>,
    job: bool,
    /// What is said of making it and never of changing it, and the other way round.
    verbs: [HashSet<String>; 2],
}

impl<'a> Known<'a> {
    fn new(entry: Entry<'a>, seen: &mut Seen<'a>) -> Self {
        let (command, name) = (entry.command, text(entry.command, "name"));
        let title = text(command, "title");
        let title = title.strip_prefix("Create: ").unwrap_or(title);
        let bare = name.strip_suffix(".create").or(name.strip_suffix(".change")).unwrap_or(name);
        let (begins, acts) = called(title);
        let own = [bare.replace(['.', '_'], " "), bare.rsplit('.').next().unwrap_or(bare).replace('_', " ")];
        let mut names: Vec<Rc<[Token]>> = begins.iter().chain(&own).map(|n| tokens(n).map(|t| t.1).collect()).collect();
        names.extend(text(command, "words").split(',').map(|n| split(seen, n)));
        let mut weight = HashMap::new();
        let mut put = |tokens: &[Token], much: f64| {
            for form in tokens.iter().flat_map(Token::forms) {
                let have = weight.entry(form.clone()).or_insert(0.0);
                *have = much.max(*have);
            }
        };
        for (i, name) in names.iter().enumerate() {
            let several = name.iter().filter(|t| !t.forms().is_empty()).count() > 1;
            if several && acts && i == 0 {
                put(&name[..1], NAME);
            } else {
                put(name, if several { PART } else { NAME });
            }
        }
        names.retain(|n| n.iter().any(|t| !t.forms().is_empty()));
        put(&split(seen, title), TITLE);
        put(&split(seen, text(command, "group")), GROUP);
        fields(&command["args"], &mut |name, about| {
            put(&split(seen, about.split([':', ';', '.', ',', '(', '—', '–']).next().unwrap_or_default()), FIELD);
            put(&split(seen, about), TEXT);
            put(&tokens(&name.replace('_', " ")).map(|t| t.1).collect::<Vec<_>>(), TEXT);
        });
        let said = [Some(command), entry.twin].map(|c| c.map_or_else(HashSet::new, |c| split(seen, text(c, "words")).iter().flat_map(Token::forms).cloned().collect::<HashSet<_>>()));
        let verbs = if entry.twin.is_some() { [&said[0] - &said[1], &said[1] - &said[0]] } else { Default::default() };
        Self { entry, names, weight, job: text(command, "group") == "ready jobs", verbs }
    }
}

/// One word of a request, and whether it stands before or after the first preposition.
struct Asked<'q> {
    said: &'q str,
    token: Token,
    counts: f64,
}

pub struct Found<'a, 'q> {
    /// The best first.
    pub entries: Vec<Entry<'a>>,
    /// Words about the thing itself that no command knows.
    pub unknown: Vec<&'q str>,
}

pub struct Catalogue<'a> {
    known: Vec<Known<'a>>,
    /// How much a word says: the more, the fewer commands know it.
    worth: HashMap<String, f64>,
}

impl<'a> Catalogue<'a> {
    pub fn new(commands: &'a [Value]) -> Self {
        let mut seen = Seen::new();
        let known: Vec<Known> = entries(commands).into_iter().map(|e| Known::new(e, &mut seen)).collect();
        let mut often: HashMap<&String, f64> = HashMap::new();
        for (form, weight) in known.iter().flat_map(|k| &k.weight) {
            *often.entry(form).or_default() += weight;
        }
        let worth = often.into_iter().map(|(form, times)| (form.clone(), (1.0 + known.len() as f64 / times).ln())).collect();
        Self { known, worth }
    }

    fn worth(&self, token: &Token) -> f64 {
        token.forms().iter().filter_map(|f| self.worth.get(f)).copied().fold(0.0, f64::max)
    }

    pub fn find<'q>(&self, request: &'q str) -> Found<'a, 'q> {
        let (mut line, mut counts) = (Vec::new(), 1.0);
        for (said, token) in tokens(request) {
            // A number says how much and never what.
            if !said.contains(char::is_alphabetic) {
                continue;
            }
            // In 'put in a window' it belongs to the verb.
            if PREPOSITIONS.contains(&said.to_lowercase().as_str()) && line.iter().any(|a: &Asked| !a.token.forms().is_empty() && !verb(a.said)) {
                counts = AFTER;
            }
            line.push(Asked { said, token, counts });
        }
        let first = line.iter().map(|a| &a.token).find(|t| self.worth(t) > COMMON);
        let mut found: Vec<(f64, &Known)> = self.known.iter().map(|k| (self.fits(k, &line, first), k)).filter(|f| f.0 > 0.0).collect();
        found.sort_by(|a, b| b.0.total_cmp(&a.0).then_with(|| text(a.1.entry.command, "name").len().cmp(&text(b.1.entry.command, "name").len())));
        let least = found.first().map_or(0.0, |f| f.0 * NOISE);
        let entries = found.into_iter().take_while(|f| f.0 >= least).map(|(_, k)| {
            // The first verb decides whether to make or to change.
            let change = line.iter().find_map(|a| (0..2).find(|&i| a.token.forms().iter().any(|f| k.verbs[i].contains(f)))) == Some(1);
            match k.entry {
                Entry { command, twin: Some(twin) } if change => Entry { command: twin, twin: Some(command) },
                entry => entry,
            }
        });
        let unknown = line.iter().filter(|a| a.counts == 1.0 && !a.token.forms().is_empty() && self.worth(&a.token) == 0.0).map(|a| a.said).collect();
        Found { entries: entries.collect(), unknown }
    }

    fn fits(&self, known: &Known, line: &[Asked], first: Option<&Token>) -> f64 {
        let mut score = 0.0;
        for (i, asked) in line.iter().enumerate() {
            if line[..i].iter().all(|before| before.token != asked.token) {
                let here = |f: &String| Some(known.weight.get(f)? * self.worth.get(f)?);
                score += asked.counts * asked.token.forms().iter().filter_map(here).fold(0.0, f64::max);
            }
        }
        if score == 0.0 {
            return 0.0;
        }
        let (mut best, mut begins) = (0.0f64, 0.0);
        for name in &known.names {
            let (mut whole, mut said) = (0.0, 0.0);
            for (_, token) in name.iter().enumerate().filter(|(i, t)| !name[..*i].contains(t)) {
                let worth = self.worth(token);
                whole += worth;
                said += worth * line.iter().filter(|a| a.token.meets(token)).map(|a| a.counts).fold(0.0, f64::max);
            }
            best = best.max(said * said / whole);
            if name.len() > 1
                && let Some(row) = line.windows(name.len()).filter(|w| w.iter().zip(&**name).all(|(a, t)| a.token.meets(t))).map(|w| w[0].counts).reduce(f64::max)
            {
                best = best.max(whole * IN_A_ROW * row);
            }
            if let (Some(first), Some(begin)) = (first, name.iter().find(|t| !t.forms().is_empty()))
                && first.meets(begin)
            {
                begins = self.worth(first);
            }
        }
        (score + WHOLE * best + FIRST * begins) * if known.job { JOB } else { 1.0 }
    }
}

/// By groups, in the order they first come.
pub fn grouped<'a, T>(items: impl IntoIterator<Item = T>, of: impl Fn(&T) -> &'a str) -> Vec<(&'a str, Vec<T>)> {
    let mut groups: Vec<(&str, Vec<T>)> = Vec::new();
    for item in items {
        let name = of(&item);
        match groups.iter_mut().find(|g| g.0 == name) {
            Some(group) => group.1.push(item),
            None => groups.push((name, vec![item])),
        }
    }
    groups
}

/// The group a request names, or a refusal with the names there are.
pub fn group<'g, 'a, T>(groups: &'g [(&'a str, Vec<T>)], name: &str) -> Result<&'g (&'a str, Vec<T>), Refusal> {
    let low = name.to_lowercase();
    groups.iter().find(|g| g.0.to_lowercase() == low).ok_or_else(|| Refusal::at(format!("There is no such group. There are: {}", groups.iter().map(|g| g.0).collect::<Vec<_>>().join(", ")), "group"))
}

/// The commands that a request names itself, when it consists of nothing but names.
pub fn named<'a>(commands: &'a [Value], request: &str) -> Vec<&'a Value> {
    let names: Vec<&str> = request.split([',', ' ']).filter(|n| !n.is_empty()).collect();
    let found: Vec<&Value> = names.iter().filter_map(|n| commands.iter().find(|c| c["name"] == *n)).collect();
    if found.len() == names.len() { found } else { Vec::new() }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// What people and agents ask for, each with the commands that are right. Written by those who had not seen the list of commands, and the right
    /// ones were named before anybody saw what the search answers; only the last ones, about steel and loads, came with the commands themselves. What the
    /// search missed has been mended since: this guards what is reached and foretells nothing.
    const ASKED: &str = include_str!("../tests/data/requests.tsv");
    /// Written down by `revit/build.sh commands`.
    const COMMANDS: &str = include_str!("../tests/data/commands.json");

    fn names<'a>(e: &Entry<'a>) -> Vec<&'a str> {
        [Some(e.command), e.twin].into_iter().flatten().map(|c| text(c, "name")).collect()
    }

    #[test]
    fn a_request_in_plain_words_leads_to_the_right_command() {
        let all: Vec<Value> = serde_json::from_str(COMMANDS).unwrap();
        let catalogue = Catalogue::new(&all);
        let (mut asked, mut first, mut five, mut exact, mut waiting) = (0, 0, 0, 0, Vec::new());
        for line in ASKED.lines() {
            let (said, right) = line.split_once('\t').unwrap();
            let right: Vec<&str> = right.split('|').collect();
            // The command of another line may not be written yet.
            if !all.iter().any(|c| right.contains(&text(c, "name"))) {
                waiting.push(said);
                continue;
            }
            let found = catalogue.find(said).entries;
            let place = found.iter().position(|e| names(e).iter().any(|n| right.contains(n))).map_or(usize::MAX, |p| p + 1);
            asked += 1;
            first += usize::from(place == 1);
            five += usize::from(place <= 5);
            exact += usize::from(found.first().is_some_and(|e| right.contains(&text(e.command, "name"))));
            if place > 1 {
                println!("{:>4} '{said}' wants {}, gets {:?}", if place == usize::MAX { "none".to_owned() } else { place.to_string() }, right[0], found.iter().take(5).map(|e| names(e)[0]).collect::<Vec<_>>());
            }
        }
        println!("{asked} asked: {first} first, {exact} by the very name, {five} among five; no command yet: {waiting:?}");
        assert!(first * 100 >= asked * 85 && five * 100 >= asked * 95, "{first} first and {five} among five of {asked}");
    }

    /// A new command needs no line in the requests: at least its own title has to lead to it.
    #[test]
    fn every_command_is_found_by_the_beginning_of_its_title() {
        let all: Vec<Value> = serde_json::from_str(COMMANDS).unwrap();
        let catalogue = Catalogue::new(&all);
        let said = |e: &Entry| text(e.command, "title").trim_start_matches("Create: ").split([':', ';', '.', '(', '—', '–']).next().unwrap_or_default().to_owned();
        let found = |e: &Entry| catalogue.find(&said(e)).entries.iter().take(5).any(|f| names(f).contains(&text(e.command, "name")));
        let lost: Vec<&str> = entries(&all).iter().filter(|e| !found(e)).map(|e| text(e.command, "name")).collect();
        assert!(lost.is_empty(), "their titles say too little: {lost:?}");
    }

    #[test]
    fn a_title_gives_names() {
        for (title, names) in [
            ("wall by two points, straight or along an arc", &["wall"][..]),
            ("beam, girder, purlin along a segment or an arc", &["beam", "girder", "purlin"]),
            ("type of cornice, belt or baseboard: profile, material", &["type of cornice", "type of belt", "type of baseboard"]),
            ("fascia or gutter along the edges of a roof", &["fascia", "gutter"]),
            ("Move: from point to point", &["Move"]),
            ("Split a wall, beam, brace", &["Split a wall"]),
            ("Delete an element. Names everything that goes with it", &["Delete"]),
            ("network of pipes", &["network"]),
            ("", &[]),
        ] {
            assert_eq!(called(title).0, names, "{title}");
        }
    }
}
