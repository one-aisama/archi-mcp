//! The words of drawings that are written in Russian and Kazakh. This file and its tests are the only place of the reader
//! where they stand: everything else is in English, and both languages are read side by side.

use std::sync::LazyLock;

use archi_core::model::OpeningUse;

use crate::label::Trust;

/// Letters that look like Latin ones become them: people mix both in marks, `OK-1` and `ОК-1` are the same.
pub fn latin(c: char) -> char {
    match c {
        'А' => 'A',
        'В' => 'B',
        'С' => 'C',
        'Е' | 'Ё' => 'E',
        'Н' => 'H',
        'К' => 'K',
        'М' => 'M',
        'О' => 'O',
        'Р' => 'P',
        'Т' => 'T',
        'У' => 'Y',
        'Х' => 'X',
        c => c,
    }
}

pub fn latin_all(text: &str) -> String {
    text.chars().map(latin).collect()
}

/// Capitals; `Ё` is often written as `Е`.
pub fn upper(text: &str) -> String {
    text.to_uppercase().replace('Ё', "Е")
}

pub fn lower(text: &str) -> String {
    text.to_lowercase().replace('ё', "е")
}

/// Words for a comparison with folded texts.
pub type Words = LazyLock<Vec<String>>;

macro_rules! folded {
    ($($word:literal),* $(,)?) => { LazyLock::new(|| [$($word),*].map(latin_all).into()) };
}

/// Marks of openings. GOST 21.501 marks windows `ОК-1`; GOST 6629, 475, 31173, 30970 name doors `ДГ`, `ДН`, `ДСН`, `ДПН`;
/// GOST 11214, 30674 name windows and balcony doors `ОС`, `ОП`, `БС`.
pub static MARKS: LazyLock<Vec<(String, OpeningUse, Trust)>> = LazyLock::new(|| {
    use OpeningUse::{Door, Window};
    use Trust::{Elsewhere, Whole, WithSize};
    let kinds: [(OpeningUse, Trust, &[&str]); 6] = [
        (Door, Whole, &["ДПМ", "ДПО", "ДПГ", "ДМП", "ДСН", "ДСВ", "ДПН", "ДПВ", "ДКН", "ДКВ", "ДВ", "ДН", "ДГ", "ДО", "ДК", "ДУ", "ДС", "ДМ", "ДП", "ДБ", "БД", "Д"]),
        (Window, Whole, &["ОК"]),
        (Window, WithSize, &["ОРС", "ОСП", "ОП", "ОС", "ОР", "ОД", "ОА"]),
        (Door, WithSize, &["БРС", "БС", "БР", "БП"]),
        (Window, Elsewhere, &["ВТ", "О", "В"]),
        (Door, Elsewhere, &["ВР"]),
    ];
    kinds.into_iter().flat_map(|(usage, trust, names)| names.iter().map(move |n| (latin_all(n), usage, trust))).collect()
});
/// Marks that number a position; the others are names of the standards.
pub static POSITIONS: Words = folded!["ОК", "Д", "О", "В"];
/// Pipes are marked so too: `Ду 50`, `Дн110`.
pub static PIPES: Words = folded!["ДУ", "ДН"];
/// With a large number they are diameters: `Д 100`.
pub static DIAMETERS: Words = folded!["ДУ", "ДН", "Д", "О"];
pub static PIECES: Words = folded!["ШТ"];
pub static NORMS: Words = folded!["ГОСТ", "СНИП", "СН", "СП", "ТУ", "СТО", "СЕРИЯ", "ШИФР", "РК"];
/// The beginnings of words that name an opening.
pub static OPENINGS: Words = folded!["ПРОЕМ", "ОКН", "ОКОН", "ДВЕР", "ВОРОТ", "ВИТРАЖ"];
pub static WINDOWS: Words = folded!["ОКН", "ОКОН", "ВИТРАЖ", "ТЕРЕЗЕ"];
pub static DOORS: Words = folded!["ДВЕР", "ВОРОТ", "ЕСІК"];
/// One opening by its own name.
pub static SUBJECTS: Words = folded!["ОКНО", "ДВЕРЬ", "ПРОЕМ", "ВОРОТА", "ВИТРАЖ"];
/// Endings of what tells which one it is: `Входная дверь`.
pub static ENDINGS: Words = folded!["Я", "Е", "Й"];
pub static HATCHWAY: Words = folded!["ЛЮК"];
pub static PLASTIC: Words = folded!["ПВХ"];
pub static NOT_FRAMES: Words = folded!["ТРУБ", "МЕМБРАН", "КАНАЛ"];
pub static HEIGHT: Words = folded!["ВЫС"];
pub static BOTTOM: Words = folded!["ПОДОК", "НИЗ"];
/// `h под - 850`: the height of what is under the window.
pub static UNDER: Words = folded!["ПОД"];

/// In names of layers and blocks, in small letters.
pub const WINDOW_NAMES: &[&str] = &["окн", "окон", "терезе"];
pub const DOOR_NAMES: &[&str] = &["двер", "есік"];
pub const COLUMN_NAMES: &[&str] = &["колон", "пилон", "ұстын"];
pub const INSULATION: &[&str] = &["утепл", "теплоизол", "жылу"];
pub const FINISH: &[&str] = &["отделк", "облиц", "штукат", "фасад"];
pub const AIR: &[&str] = &["воздуш"];

/// Titles of drawings and of the legend, in small letters.
pub const TITLES: &[&str] = &["разрез", "фасад", "сечение", "вид ", "план", "узел"];
/// Sections and facades: the first four of the titles.
pub const UPRIGHT: &[&str] = &["разрез", "фасад", "сечение", "вид "];
pub const FACADES: &[&str] = &["фасад", "вид "];
pub const LEGENDS: &[&str] = &["условные обозначения", "условное обозначение", "условные графические", "шартты белг"];

/// The words after the name of a level: `План 2 этажа на отм. 3.000`.
pub fn after_level(title: &str) -> Option<&str> {
    let at = title.find("отм")?;
    Some(title[at..].trim_start_matches("отм").trim_start_matches(|c: char| c.is_alphabetic() || matches!(c, '.' | ' ' | ':')))
}

/// The number of the storey in a title: `План 2 этажа`, `План 3-го этажа`, `План второго этажа`.
pub fn storey(title: &str) -> Option<i32> {
    let folded = lower(title);
    let before = folded[..folded.find("этаж")?].trim_end();
    if !before.contains("план") {
        return None;
    }
    let word = before.split_whitespace().next_back()?;
    const WORDS: [&str; 10] = ["перв", "втор", "трет", "четверт", "пят", "шест", "седьм", "восьм", "девят", "десят"];
    if let Some(n) = WORDS.iter().position(|w| word.starts_with(w)) {
        return Some(n as i32 + 1);
    }
    if ["подвал", "цокол", "технич"].iter().any(|w| word.starts_with(w)) {
        return Some(-1);
    }
    crate::heights::one_number(word)
}

/// Beginnings of the names of rooms.
pub const ROOMS: &[&str] = &[
    "КУХН", "СПАЛЬН", "ГОСТИН", "ЗАЛ", "КОРИДОР", "ПРИХОЖ", "ХОЛЛ", "САНУЗ", "САН.УЗ", "С/У", "ВАННАЯ", "ТУАЛЕТ", "УБОРНАЯ", "ДУШЕВ", "ПОСТИРОЧ", "ПРАЧЕЧ", "ГАРДЕРОБ", "КЛАДОВ", "БАЛКОН", "ЛОДЖИ", "ТЕРРАС", "КАБИНЕТ", "ДЕТСК",
    "ТАМБУР", "ЛЕСТНИЧ", "КОМНАТ", "СКЛАД", "КОТЕЛЬН", "ТОПОЧ", "СТОЛОВ", "БОЙЛЕР", "ПОДСОБ", "ВЕСТИБ", "УМЫВАЛ", "ЭЛЕКТРОЩИТ", "ЩИТОВАЯ", "НАСОСН", "ГАРАЖ", "ОФИС", "АРХИВ", "СЕРВЕРН", "ВЕНТКАМ", "МАСТЕРСК", "ЦЕХ", "МАГАЗИН",
    "КАССА", "ПРИЕМН", "ПЕРЕГОВОР", "БИБЛИОТ", "ЧЕРДАК", "ПОДВАЛ", "ТЕХПОМ", "САУНА", "БАССЕЙН", "СПОРТЗАЛ", "ПАЛАТА", "КЛАСС", "АУДИТОР", "БУФЕТ", "КАФЕ", "ЛИФТ", "МУСОРО", "АВТОСТОЯН", "ПОМЕЩЕНИЕ", "ПАРИЛЬН", "АС ҮЙ", "ДӘЛІЗ",
];
/// Names of rooms of several words, whole.
pub const ROOM_PHRASES: &[&str] = &["АС ҮЙ"];
/// Things that are called by the room they stand in.
pub const THINGS: &[&str] = &[
    "ДВЕР", "ОКН", "ОКОН", "БЛОК", "ПЛИТ", "СТЕН", "ПЕРЕГОР", "КАБИН", "РАКОВ", "КРАН", "ШКАФ", "МЕБЕЛ", "ПОЛЫ", "ПОТОЛ", "ВЫКЛ", "РОЗЕТ", "СВЕТ", "ПЛАН", "РАЗВЕРТ", "ГРУПП", "ОГРАЖД", "ВЫХОД",
];
/// `Жилая комната`, `Главная спальня`: the first word tells which one.
pub const WHICH: [char; 3] = ['Я', 'Е', 'Й'];
/// Units of an area as whole words and as endings of a number.
pub const SQUARE_METRES: &[&str] = &["М2", "М²", "КВ.М", "КВ", "М.КВ"];
pub const AFTER_AREA: &[&str] = &["М2", "М²", "КВ.М"];
pub const AREA_ENDINGS: &[&str] = &["м2", "м²", "м.кв.", "кв.м.", "кв.м", "М2"];
/// What may stand beside an area alone.
pub const AREA_PARTS: &[&str] = &["М.", "КВ."];
pub const AREA: &str = "ПЛОЩАДЬ";

/// Words that stand in headers of tables, by their beginnings.
pub const HEADS: &[&str] = &[
    "ПОЗ", "МАРКА", "ОБОЗНАЧ", "НАИМЕНОВ", "КОЛ", "МАССА", "ПРИМЕЧ", "НОМЕР", "ПЛОЩАДЬ", "КАТ", "ЛИСТ", "РАЗМЕР", "ШИРИНА", "ВЫСОТА", "ТИП", "СХЕМА", "ЕД", "ОБЪЕМ", "ДЛИНА", "ВСЕГО", "ИТОГО", "ВИД", "ПОТОЛОК", "СТЕНЫ",
    "ДАННЫЕ", "СЕЧЕНИЕ", "ДИАМЕТР", "ПРОЕМ", "ЭСКИЗ", "МАТЕРИАЛ", "ОТДЕЛКА", "ЭТАЖ", "РАСХОД",
];
/// Graphs 20–22 at the binding edge of a sheet.
pub const EDGE: &[&str] = &["ВЗАМ", "ПОДП", "ИНВ", "СОГЛАСОВ"];

/// What the columns of a table are called.
pub mod columns {
    pub const MARK: &[&str] = &["МАРКА", "ПОЗ", "ТИП", "НОМЕР"];
    pub const WIDTH: &[&str] = &["ШИРИНА"];
    pub const WIDTH_SHORT: &[&str] = &["В", "ШИР.", "ШИР"];
    pub const HEIGHT: &[&str] = &["ВЫСОТА"];
    pub const HEIGHT_SHORT: &[&str] = &["Н", "ВЫС.", "ВЫС"];
    pub const SIZE: &[&str] = &["РАЗМЕР", "ГАБАРИТ"];
    pub const NAME: &[&str] = &["НАИМЕНОВ"];
    pub const DESIGNATION: &[&str] = &["ОБОЗНАЧ"];
    pub const ROOM_NUMBER: &[&str] = &["НОМЕР", "ПОЗ"];
    pub const ROOM: &[&str] = &["ПОМ"];
    pub const ROOM_NAME: &[&str] = &["НАИМЕНОВ", "НАЗВАН"];
    pub const AREA: &[&str] = &["ПЛОЩАД", "М2", "М²", "КВ.М"];
    pub const FLOOR_TYPE: &[&str] = &["ТИП ПОЛА"];
    pub const SECTION_SCHEME: &[&str] = &["СХЕМА СЕЧЕНИЯ"];
    pub const FULL_AREA: &[&str] = &["ПЛОЩАДЬ"];
    pub const NAME_OR_ROOM: &[&str] = &["НАИМЕНОВ", "ПОМЕЩЕН"];
    pub const FINISH: &[&str] = &["ОТДЕЛК"];
    pub const COUNT: &[&str] = &["КОЛ"];
    pub const SHEET: &[&str] = &["ЛИСТ"];
}

/// What the titles of tables say.
pub mod titles {
    pub const TABLE: &[&str] = &["ЭКСПЛИКАЦ", "ВЕДОМОСТ", "ТАБЛИЦ"];
    pub const OPENINGS: &[&str] = &["ПРОЕМОВ", "ОКОН", "ДВЕРЕЙ", "ЗАПОЛНЕНИ"];
    pub const OPENING_TABLE: &[&str] = &["ВЕДОМОСТЬ", "СПЕЦИФИКАЦИЯ", "ЭКСПЛИКАЦИЯ", "ТАБЛИЦА"];
    pub const FINISHES: &[&str] = &["ОТДЕЛК"];
    pub const FLOORS: &[&str] = &["ПОЛОВ", "ПОЛЫ"];
    pub const LINTELS: &[&str] = &["ПЕРЕМЫЧ"];
    pub const REFERENCES: &[&str] = &["ССЫЛОЧН", "ПРИЛАГАЕМ"];
    pub const SHEETS: &[&str] = &["ЧЕРТЕЖЕЙ"];
    pub const ROOMS: &[&str] = &["ПОМЕЩЕН"];
    pub const LEGEND: &[&str] = &["УСЛОВНЫЕ"];
    pub const SPECIFICATION: &[&str] = &["СПЕЦИФИКАЦИЯ"];
    pub const OTHER: &[&str] = &["ЗДАНИЙ", "ПОКАЗАТЕЛ"];
}

/// The title block of GOST R 21.101, forms 3–6, and of GOST 2.104, form 1.
pub mod stamp {
    pub const STAGE: &[&str] = &["СТАДИЯ", "СТАД", "ЛИТ", "ЛИТЕРА"];
    pub const SHEET: &[&str] = &["ЛИСТ"];
    pub const SHEETS: &[&str] = &["ЛИСТОВ"];
    pub const SCALE: &[&str] = &["МАСШТАБ"];
    pub const MASS: &[&str] = &["МАССА"];
    /// The same names in the second language of the state, a row lower.
    pub const TRANSLATED: &[&str] = &["КЕЗЕҢ", "ПАРАҚ", "ПАРАҚТАР"];
    /// Who signs, by the beginnings of the words.
    pub const ROLES: &[&str] = &[
        "РАЗРАБ", "ПРОВЕР", "ПРОВ.", "ГИП", "ГАП", "Н.КОНТР", "Н. КОНТР", "НОРМОКОНТР", "УТВ", "НАЧ", "ГЛ.", "ГЛАВ", "РУК", "ВЫПОЛН", "ИСПОЛН", "ДИРЕКТ", "СОСТАВ", "АРХИТЕКТ", "ИНЖЕНЕР", "КОНСТРУК", "Т.КОНТР", "ВЕД",
    ];
}

#[cfg(test)]
#[path = "cyrillic/tests.rs"]
mod tests;
