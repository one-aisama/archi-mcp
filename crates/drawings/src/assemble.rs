//! The shared data form from what was found.

use std::collections::{BTreeMap, BTreeSet};

use archi_core::model::{FORMAT, Layer, LayerRole, Level, Model, Opening, OpeningUse, Side, Wall, WallLine};
use archi_core::source::{READER, Source, SourceKind};

use crate::cyrillic;
use crate::chains::{self, Chain};
use crate::columns;
use crate::heights::{self, Section};
use crate::labels::{self, Schedule};
use crate::legend::Legend;
use crate::marks::{self, Sign};
use crate::outline::{self, Stands};
use crate::scene::{Area, Hatched, Note, PIPE, Scene, Segment, Swing};
use crate::tables::{self, Table, Tables};
use crate::walls::{self, Doubt, Filled, Limits};
use crate::{Door, Extents, Plan, ReadError, Reading, Request, Unclear, axes, dimensions, railings, rooms, round};

fn from(key: &str) -> BTreeMap<String, String> {
    BTreeMap::from([("*".to_owned(), key.to_owned())])
}

/// What is known besides the part that is read.
pub struct Around<'a> {
    /// The tables of this part and those of the whole file.
    pub here: &'a Tables,
    pub all: &'a [Table],
    /// The unit was taken from the dimensions.
    pub proved: bool,
    /// The section that belongs to the plan, with the name of its file.
    pub section: Option<(&'a Section, &'a str)>,
}

pub fn plan(scene: &Scene, request: &Request, file_name: &str, around: &Around) -> Result<Plan, ReadError> {
    let Around { here, all, .. } = *around;
    let same = |a: &str, b: &str| a.to_lowercase() == b.to_lowercase();
    let of_walls = |layer: &str| request.wall_layers.iter().any(|l| same(l, layer));
    // Strokes between the faces of walls and the jambs hatch the walls, on whatever layer they are; those from wall to wall
    // hatch a floor. A layer that has a name says it by itself, a pen draws many things.
    let between = |a: &&Area| {
        let is_own = |layer: &str| of_walls(layer) || request.opening_layers.iter().any(|l| same(l, layer));
        let of = |own: bool| a.bounds.iter().filter(|(layer, _)| !own || is_own(layer)).map(|b| b.1).sum::<usize>();
        let named = of_walls(&a.how.layer) && !a.how.layer.starts_with(PEN);
        !a.bounds.is_empty() && (named || 2 * of(true) > of(false)) && a.width_mm() <= request.max_thickness_mm
    };
    // A pier between two openings stands between their jambs: its hatch is that of the walls.
    let kinds: BTreeSet<&Hatched> = scene.areas.iter().filter(between).map(|a| &a.how).collect();
    let is_pier = |a: &&Area| kinds.contains(&a.how) && a.bounds.keys().any(|l| of_walls(l)) && a.width_mm() <= request.max_thickness_mm;
    let is_body = |a: &&Area| of_walls(&a.how.layer) && a.bounds.is_empty() || between(a) || is_pier(a) || request.wall_hatches.iter().any(|h| same(&h.layer, &a.how.layer) && same(&h.pattern, &a.how.pattern));
    let legend = Legend::find(scene, &|layer| of_walls(layer) || columns::by_name(layer));
    let areas: Vec<&Area> = scene.areas.iter().filter(is_body).filter(|a| !legend.holds(a.loops.iter().flatten().copied())).collect();
    // On a layer where much else stands only the hatch tells a wall.
    let sides: Vec<Segment> = areas.iter().filter(|a| !of_walls(&a.how.layer) && !between(a) && !is_pier(a)).flat_map(|a| a.sides()).collect();
    // Tables and stamps are sometimes drawn on the layer of the walls; words in the body of a wall make no table of it.
    let drawn = scene.segments.iter().filter(|s| of_walls(&s.layer) && !here.drawn_by(s.a, s.b));
    let lines: Vec<&Segment> = drawn.chain(&sides).filter(|s| !legend.holds([s.a, s.b].into_iter())).collect();
    let railings = railings::find(&lines, &scene.circles);
    let lines: Vec<&Segment> = lines.into_iter().filter(|s| !railings.iter().any(|r| r.has(s.a, s.b))).collect();
    let mut axes = axes::find(scene);
    let schedule = Schedule::new(all);
    let labels = labels::collect(scene, request, &axes, &schedule, &|note| here.hold(note));
    let mut signs = marks::collect(scene, &request.opening_layers);
    signs.extend(labels.iter().flat_map(|l| l.signs()));
    let posts = columns::find(scene, (&lines, &areas), &of_walls, &signs, &legend);
    let lines: Vec<&Segment> = lines.into_iter().filter(|s| !posts.iter().any(|p| p.is_side(s.a, s.b))).collect();
    let limits = Limits { min_mm: request.min_thickness_mm, max_mm: request.max_thickness_mm };
    // Columns and pylons are hatched by themselves. The hatch of a floor is wider, that of a window lies in its opening.
    let strange = scene.areas.iter().filter(|a| !is_body(a)).filter_map(|a| Some((&a.how.layer, Extents::of(a.loops.iter().flatten().copied())?)));
    let is_narrow = |e: &Extents| (0..2).any(|k| e.max_mm[k] - e.min_mm[k] <= PYLON_MM);
    let is_other = |(layer, e): &(&String, Extents)| is_narrow(e) && !scene.is_hidden(layer) && !request.opening_layers.iter().any(|l| same(l, layer));
    let others: Vec<Extents> = strange.chain(scene.fills.iter().map(|(layer, e)| (layer, *e))).filter(is_other).map(|o| o.1).collect();
    let openings = walls::Signs {
        in_break: &|wall, a, b, proof| marks::fill(&signs, wall, a, b, proof),
        over: &|wall| marks::over(&signs, wall),
        at_end: &|wall, gap, walls| marks::at_end(&signs, wall, gap, walls),
        shut: &|wall, gap| marks::shut(scene, wall, gap),
        along: &|axis| marks::along(&signs, axis),
        jambs: &|wall, stretch| marks::jambs(scene, wall, stretch),
        other: &|p| others.iter().any(|e| e.has(p)),
    };
    let walls::Found { walls: mut found, mut doubts, bodies } = walls::find(&lines, areas.into_iter().cloned().collect(), &posts, &limits, &openings);

    let of_columns = |at: [f64; 2]| posts.iter().any(|p| p.is_round() && p.has(at, columns::NEAR_MM));
    doubts.extend(scene.others.iter().filter(|o| of_walls(&o.layer) && o.what != PIPE && !of_columns(o.at)).map(|o| Doubt::new(o.at, &o.layer, &o.what)));
    let (sizes, mut details) = dimensions::check(&scene.dimensions, scene.unit);
    if let Some(proved) = chains::unit(&scene.dimensions, scene.unit).and_then(|p| p.against(scene.unit)) {
        // Every dimension differs then, and all for one reason.
        details = vec![proved.told(scene.unit)];
    } else {
        doubts.extend(sizes.differ.iter().map(|d| {
            let what = format!("the dimension says '{}' but {} mm is drawn: the user decides which number is right", d.written, d.measured_mm);
            Doubt::new(d.at_mm, &d.layer, what)
        }));
        let broken = chains::find(&scene.dimensions, &scene.dimension_lines).into_iter().filter(Chain::is_broken);
        doubts.extend(broken.map(|c| Doubt::new([0, 1].map(|k| (c.from_mm[k] + c.to_mm[k]) / 2.0), "", c.told())));
    }

    let start_of = |w: &walls::Wall| w.point(w.start).map(round);
    let end_of = |w: &walls::Wall| w.point(w.end).map(round);
    found.sort_by(|a, b| {
        let key = |w: &walls::Wall| [start_of(w), end_of(w)].concat();
        key(a).iter().zip(key(b)).map(|(x, y)| x.total_cmp(&y)).find(|o| o.is_ne()).unwrap_or(std::cmp::Ordering::Equal)
    });

    let given = labels::assign(&found, &labels, &schedule, &mut doubts);
    axes.retain(|a| !labels::is_pointer(a, &labels, &given));
    let usages = attach(&found, &signs, labels::uses(&given, &labels), &mut doubts);
    let stands = outline::stands(&found, &posts, &bodies);
    let mut samples: BTreeMap<Vec<&str>, usize> = BTreeMap::new();
    let mut marked = Vec::new();
    let mut model_walls = Vec::new();
    let mut turned = Vec::new();
    let mut made: BTreeMap<String, Vec<usize>> = BTreeMap::new();
    let mut openings_before = 0;
    let mut first_openings = Vec::new();
    for (i, w) in found.iter().enumerate() {
        let mut openings = Vec::new();
        for (j, gap) in w.gaps.iter().enumerate() {
            let id = format!("O{}", openings_before + j + 1);
            let named = usages.get(&(i, j)).copied().flatten();
            // A printed sheet keeps no layers of windows; elsewhere the layers and the blocks say what they are.
            let guessed = named.is_none() && !gap.outer && request.wall_layers.iter().any(|l| l.starts_with(PEN)) && glazed(scene, w, gap.t);
            let mut opening = Opening {
                id: id.clone(),
                usage: named.or(guessed.then_some(OpeningUse::Window)),
                left_mm: round(gap.t.0 - w.start),
                width_mm: round(gap.t.1 - gap.t.0),
                bottom_mm: None,
                height_mm: None,
                from: from(if guessed { GLAZED.0 } else { "plan" }),
            };
            if let Some(here) = given.labels.get(&(i, j)) {
                let drawn = (w.point((gap.t.0 + gap.t.1) / 2.0), gap.t.1 - gap.t.0);
                let told = labels::told(&id, &labels, here, drawn, &schedule, &mut doubts);
                (opening.bottom_mm, opening.height_mm) = (told.bottom_mm, told.height_mm);
                let said = [("bottom_mm", told.bottom_mm.is_some(), MARKS), ("height_mm", told.height_mm.is_some(), if told.schedule { SCHEDULE } else { MARKS })];
                opening.from.extend(said.into_iter().filter(|s| s.1).map(|(field, _, key)| (field.to_owned(), key.0.to_owned())));
                marked.push(told);
            }
            openings.push(opening);
        }
        first_openings.push(openings_before);
        openings_before += w.gaps.len();
        let several = !w.cuts.is_empty();
        let open = if let Some(Stands::Outer(side)) = stands[i] { Some(side) } else { None };
        let seen = open.or_else(|| street(&found, i).filter(|_| several)).or_else(|| cover(w).filter(|_| several));
        // Without a street the layers go from the left to the right of the way from the start to the end.
        let outside = if several { seen.or(Some(Side::Left)) } else { open };
        // What the drawing says each layer is made of, from the right face to the left one.
        let words: Vec<Vec<&str>> = thicknesses(w).iter().zip(&w.hatches).map(|(mm, hatch)| legend.says(hatch.as_ref(), &w.layer, *mm)).collect();
        if several {
            made.entry(composition(w, &words, outside)).or_default().push(i);
            if seen.is_none() {
                turned.push(i);
            }
        }
        let mut signed = from("plan");
        if let Some(stands) = stands[i] {
            let key = if stands == Stands::Inner { INNER } else { OUTER };
            signed.insert("external".to_owned(), key.0.to_owned());
            if !several {
                signed.insert("outside".to_owned(), key.0.to_owned());
            }
        }
        model_walls.push(Wall {
            bulge_mm: None,
            id: format!("W{}", i + 1),
            level: "L1".to_owned(),
            external: stands[i].map(|s| s != Stands::Inner),
            start_mm: start_of(w),
            end_mm: end_of(w),
            line: if several { WallLine::Center } else { WallLine::CoreCenter },
            outside,
            bottom_mm: None,
            height_mm: None,
            drawn_mm: Some(round(w.thickness())),
            layers: layers(w, words, outside, &mut samples),
            openings,
            from: signed,
        });
    }

    let notes: Vec<&Note> = scene.notes.iter().filter(|n| !scene.is_hidden(&n.item.layer) && !here.hold(n)).collect();
    let numbers = labels::other_numbers(&labels, &given);
    let ringed = |note: &Note| numbers.iter().any(|n| std::ptr::eq(*n, note));
    // The number of a door stands in a room and is not its number.
    let used = labels::used(&labels, &given);
    let in_rooms: Vec<&Note> = notes.iter().copied().filter(|n| !used.iter().any(|u| std::ptr::eq(*u, *n))).collect();
    let bars: Vec<rooms::Bar> = posts.iter().map(columns::Post::bar).collect();
    let opening_id = |i: usize, j: usize| format!("O{}", first_openings[i] + j + 1);
    let rooms = rooms::find((&found, &bars, &bodies), &in_rooms, &tables::rooms(all), &ringed, &opening_id, &mut doubts);

    let said = Extents::of(found.iter().flat_map(|w| [w.point(w.start), w.point(w.end)])).map(|walls| heights::of_plan(&notes, &walls)).unwrap_or_default();
    let elevation = request.elevation_mm.or(said.elevation_mm);
    let storey = around.section.and_then(|(section, file)| {
        doubts.extend(heights::compare(&axes, section).into_iter().map(|what| Doubt::new(section.area_mm.min_mm, "", what)));
        match heights::storey(section, elevation, request.storey.or(said.storey)) {
            Ok(storey) => Some((storey, section, file)),
            Err(what) => {
                doubts.push(Doubt::new(section.area_mm.min_mm, "", what));
                None
            }
        }
    });

    let list = |ids: &mut dyn ExactSizeIterator<Item = String>| {
        let more = ids.len().saturating_sub(NAMED);
        ids.take(NAMED).collect::<Vec<_>>().join(", ") + &if more > 0 { format!(" and {more} more") } else { String::new() }
    };
    let named = |walls: &[usize]| list(&mut walls.iter().map(|i| format!("W{}", i + 1)));
    let mut told = |walls: &[usize], what: String| {
        if let Some(w) = walls.first().map(|&i| &found[i]) {
            doubts.push(Doubt::new(w.point((w.start + w.end) / 2.0), &w.layer, what));
        }
    };
    for (what, walls) in &made {
        told(walls, format!("layered walls {}: {what}. Insulation, finishes and air are recognised by the names of the drawing layers, the rest is taken as structural: check it and name the materials", named(walls)));
    }
    told(&turned, format!("for the layered walls {} it is not visible on which side the outside is: the layers are listed from left to right, looking from the start to the end", named(&turned)));

    let length = |hatched: bool| found.iter().filter(|w| w.hatched == hatched).map(|w| w.end - w.start).sum::<f64>();
    if length(true) > 2.0 * length(false) {
        let bare: Vec<usize> = (0..found.len()).filter(|&i| !found[i].hatched).collect();
        told(&bare, format!("other walls of the drawing are hatched and {} are not: these may be slabs, steps or equipment and not walls", named(&bare)));
    }
    let past = marks::past(&signs, &found);
    told(&past, format!("windows are drawn along {} and there are no windows in them: this looks like the edge of a slab or a plinth, and the face of the real wall is on another layer: name it in wall_layers too", named(&past)));
    let is_shifted = |w: &walls::Wall| w.near.iter().any(|n| w.faces().iter().any(|f| (f - n).abs() <= walls::SLOP_MM));
    let shifted: Vec<usize> = (0..found.len()).filter(|&i| is_shifted(&found[i])).collect();
    told(&shifted, format!("the pieces of the walls {} are drawn up to {:.0} mm out of line: each one is read as one straight wall by its longest piece", named(&shifted), walls::SLOP_MM));
    let (part, whole): (Vec<Filled>, Vec<Filled>) = walls::filled(&found).into_iter().partition(|f| f.free_mm >= LEAST_PASS_MM || !f.inner.is_empty());
    let mut filled = |f: &Filled, told: &dyn Fn(f64) -> String| {
        let (wall, gap) = (&found[f.place.0], found[f.place.0].gaps[f.place.1].t);
        doubts.push(Doubt::new(wall.point((gap.0 + gap.1) / 2.0), &wall.layer, told(gap.1 - gap.0)));
    };
    for f in &part {
        let own = list(&mut f.inner.iter().map(|&(i, j)| opening_id(i, j)));
        let left = if own.is_empty() { format!("{:.0} mm is free", f.free_mm) } else { format!("the way through is {own}") };
        filled(f, &|wide| format!("the opening {} is {wide:.0} mm wide and partly filled, {} stands in it: {left}", opening_id(f.place.0, f.place.1), named(&f.by)));
    }
    if let Some(first) = whole.first() {
        let by: Vec<usize> = whole.iter().flat_map(|f| f.by.iter().copied()).collect::<BTreeSet<usize>>().into_iter().collect();
        let ids = list(&mut whole.iter().map(|f| opening_id(f.place.0, f.place.1)));
        filled(first, &|_| format!("filled openings with no way through: {ids}; {} stand in them", named(&by)));
    }
    if let Some(at) = legend.first() {
        doubts.push(Doubt::new(at, "", format!("wall samples in the legend: {}, they are not counted as walls. The words of the samples are in sources of the layers that are drawn the same way", legend.count())));
    }
    if let Some(railing) = railings.first() {
        doubts.push(Doubt::new(railing.middle(), "", format!("railings of two lines with posts are drawn on the wall layer: {}; they are not counted as walls, one place is marked", railings.len())));
    }
    let columns = columns::told(&posts);
    let shapes: Vec<_> = posts.iter().filter(|p| !p.sure).collect();
    if let Some(post) = shapes.first() {
        doubts.push(Doubt::new(post.middle(), post.layer(), format!("columns recognised by their shape alone, they have no hatch: {}. They may be shafts or equipment too", shapes.len())));
    }

    let names = |layers: &[String]| layers.iter().map(|l| format!("'{l}'")).collect::<Vec<_>>().join(", ");
    let mut said_of = Vec::new();
    if !request.wall_layers.is_empty() {
        said_of.push(format!("wall layers: {}", names(&request.wall_layers)));
    }
    if !request.wall_hatches.is_empty() {
        let kinds = request.wall_hatches.iter().map(|h| format!("'{}' on the layer '{}'", h.pattern, h.layer)).collect::<Vec<_>>().join(", ");
        said_of.push(format!("the walls were recognised by their hatch: {kinds}"));
    }
    let mut note = said_of.join("; ");
    if !request.opening_layers.is_empty() {
        note += &format!("; opening layers: {}", names(&request.opening_layers));
    }
    if let Some(area) = request.area_mm {
        let [a, b] = [area.min_mm, area.max_mm].map(|p| format!("[{}, {}]", round(p[0]), round(p[1])));
        note += &format!("; part of the drawing from {a} to {b} mm");
    }
    if around.proved {
        note += &format!("; the drawing unit of {} mm is taken from the dimensions: the file does not name it", scene.unit);
    } else if let Some(mm) = request.mm_per_unit {
        note += &format!("; the drawing unit was given for the reading: {mm} mm");
    }
    let supposed = |(key, why): (&str, &str)| (key.to_owned(), Source::new(SourceKind::Assumption, READER, why));
    let mut sources = BTreeMap::from([("plan".to_owned(), Source::new(SourceKind::Drawing, file_name, note))]);
    let mut level = Level { id: "L1".to_owned(), name: format!("Level {}", request.storey.or(said.storey).unwrap_or(1)), elevation_mm: 0.0, from: from("level") };
    if let Some((storey, section, file)) = &storey {
        for wall in &mut model_walls {
            wall.height_mm = Some(round(storey.height_mm - storey.slab.floor_mm - storey.slab.thickness_mm));
            wall.from.insert("height_mm".to_owned(), SECTION.to_owned());
        }
        (level.name, level.elevation_mm) = (format!("Level {}", storey.number), storey.elevation_mm);
        level.from = from(SECTION);
        let title = if section.title.is_empty() { "section".to_owned() } else { format!("'{}'", section.title) };
        let what = format!("{title}: the floor of the storey is at {} mm, the next floor is {} mm above, {} mm of it is the floor build-up and {} mm the slab; the walls go up to the underside of the slab", storey.elevation_mm, storey.height_mm, storey.slab.floor_mm, storey.slab.thickness_mm);
        sources.insert(SECTION.to_owned(), Source::new(SourceKind::Drawing, *file, what));
    } else if let Some(elevation_mm) = elevation {
        level.elevation_mm = elevation_mm;
        let source = match request.elevation_mm {
            Some(_) => Source::new(SourceKind::Assumption, READER, "the elevation of the level was given for the reading"),
            None => Source::new(SourceKind::Drawing, file_name, format!("the elevation is written on the plan: {}", said.words)),
        };
        sources.insert("level".to_owned(), source);
    } else {
        sources.extend([supposed(("level", "the plan does not say the elevation of the level, 0 is taken"))]);
    }
    let used = |key: &str| model_walls.iter().any(|w| w.from.values().chain(w.openings.iter().flat_map(|o| o.from.values())).any(|k| k == key));
    sources.extend([OUTER, INNER, GLAZED].into_iter().filter(|(key, _)| used(key)).map(supposed));
    let written = [MARKS, SCHEDULE].into_iter().filter(|(key, _)| used(key)).map(|(key, note)| (key.to_owned(), Source::new(SourceKind::Drawing, file_name, note)));
    sources.extend(written.collect::<Vec<_>>());
    sources.extend(samples.iter().map(|(words, number)| (sample_key(*number), Source::new(SourceKind::Drawing, file_name, format!("legend: the sample {} is drawn the same way", quoted(words))))));
    let doors = doors(&found, &model_walls, &scene.swings);
    let model = Model {
        format: FORMAT.to_owned(),
        sources,
        levels: vec![level],
        walls: model_walls,
    };
    if let Some(problem) = model.problems().first() {
        return Err(ReadError::new(format!("The drawing gave a model that contradicts itself ({problem}). This is an error of the reader, please report it.")));
    }

    let whole = scene.remarks.iter().cloned().chain(details).map(|what| Unclear { what, layer: String::new(), at_mm: Vec::new() });
    Ok(Plan { reading: Reading { model, unclear: whole.chain(gathered(doubts)).collect(), axes, texts: scene.texts(), rooms, doors, columns }, openings: marked })
}

/// Places where the same is so, each with the length of the line it is about.
type Places = Vec<(f64, [f64; 2])>;

/// One remark for all the places where it is so, those with more places first.
fn gathered(doubts: Vec<Doubt>) -> Vec<Unclear> {
    let mut same: BTreeMap<(String, String), Places> = BTreeMap::new();
    for d in doubts {
        same.entry((d.what, d.layer)).or_default().push((d.long, d.at.map(round)));
    }
    let one = |((mut what, layer), mut places): ((String, String), Places)| {
        places.sort_by(|(p, a), (q, b)| q.total_cmp(p).then(a[0].total_cmp(&b[0])).then(a[1].total_cmp(&b[1])));
        places.dedup();
        let (longest, shortest) = (places[0].0, places[places.len() - 1].0);
        if longest > 0.0 {
            what += &if places.len() == 1 { format!(", {longest:.0} mm long") } else { format!(", from {shortest:.0} to {longest:.0} mm long, the longest first") };
        }
        Unclear { what, layer, at_mm: places.into_iter().map(|p| p.1).collect() }
    };
    let mut out: Vec<Unclear> = same.into_iter().map(one).collect();
    out.sort_by_key(|u| std::cmp::Reverse(u.at_mm.len()));
    out
}

/// Key and note of what is supposed of a wall by the outline of the plan.
const OUTER: (&str, &str) = ("outer", "on the plan there is a room on one side of the wall and the outside on the other");
const INNER: (&str, &str) = ("inner", "on the plan there are rooms on both sides of the wall; a closed courtyard cannot be told from a room");
/// Key and note of a size that is written and not drawn.
const MARKS: (&str, &str) = ("marks", "written beside the opening on the drawing");
const SCHEDULE: (&str, &str) = ("schedule", "the schedule of openings on the same drawing");
const SECTION: &str = "section";
/// Key and note of an opening that is taken for a window by what is drawn in it.
const GLAZED: (&str, &str) = ("glazed", "the kind is a guess: lines are drawn inside the opening along the wall, and there is neither a door swing nor a mark, so a window is taken");
/// Walls listed by number in one remark.
const NAMED: usize = 12;
/// Nobody goes through a narrower opening.
const LEAST_PASS_MM: f64 = 500.0;
/// Rooms are not deeper; beyond that stand other drawings.
const DEEPEST_MM: f64 = 40_000.0;

/// How the layers of a PDF are called.
const PEN: &str = "pen ";

/// Two or more lines that run inside a break along the wall nearly from jamb to jamb, as glass and frames do.
fn glazed(scene: &Scene, wall: &walls::Wall, (from, to): (f64, f64)) -> bool {
    let mut at: Vec<f64> = scene
        .segments
        .iter()
        .filter(|s| !scene.is_hidden(&s.layer))
        .filter_map(|s| {
            let [a, b] = [s.a, s.b].map(|p| (wall.axis.t(p), wall.axis.off(p)));
            let along = (a.1 - b.1).abs() < 1.0 && a.1 > wall.offs.0 + 1.0 && a.1 < wall.offs.1 - 1.0;
            let over = a.0.max(b.0).min(to) - a.0.min(b.0).max(from);
            (along && over >= 0.8 * (to - from)).then_some(a.1)
        })
        .collect();
    at.sort_by(f64::total_cmp);
    at.dedup_by(|a, b| (*a - *b).abs() < 5.0);
    at.len() >= 2
}

/// The doors whose swing is drawn: a leaf hung at an edge of the opening, its arc as wide as the opening or half of it.
fn doors(found: &[walls::Wall], walls: &[Wall], swings: &[Swing]) -> Vec<Door> {
    let mut out = Vec::new();
    for (wall, model) in found.iter().zip(walls) {
        for (gap, opening) in wall.gaps.iter().zip(&model.openings).filter(|(_, o)| o.usage == Some(OpeningUse::Door)) {
            let (from, to) = gap.t;
            let width = to - from;
            for swing in swings {
                let (at, off) = (wall.axis.t(swing.centre), wall.axis.off(swing.centre) - wall.middle());
                let hung = (at - from).abs().min((at - to).abs()) <= 150.0 && off.abs() <= wall.thickness() / 2.0 + 150.0;
                if !hung || swing.radius < 0.35 * width || swing.radius > 1.2 * width {
                    continue;
                }
                let [a, b] = swing.ends.map(|p| wall.axis.off(p) - wall.middle());
                let leaf = if a.abs() > b.abs() { a } else { b };
                let opens_to = if leaf > 0.0 { Side::Left } else { Side::Right };
                out.push(Door { wall: model.id.clone(), opening: opening.id.clone(), hinge_mm: swing.centre.map(round), opens_to });
            }
        }
    }
    out
}

/// The only side of a wall from which no other wall is seen.
fn street(walls: &[walls::Wall], i: usize) -> Option<Side> {
    let (axis, middle) = (walls[i].axis, walls[i].middle());
    let at = (walls[i].start + walls[i].end) / 2.0;
    let mut met = [false; 2];
    for other in walls.iter().enumerate().filter(|(j, _)| *j != i).map(|(_, w)| w) {
        let ends = [other.start, other.end].map(|t| other.point(t));
        let [a, b] = ends.map(|p| axis.t(p) - at);
        if (a > 0.0) == (b > 0.0) {
            continue;
        }
        let [p, q] = ends.map(|p| axis.off(p));
        let off = p + (q - p) * a / (a - b) - middle;
        if off.abs() <= DEEPEST_MM {
            met[usize::from(off < 0.0)] = true;
        }
    }
    match met {
        [false, true] => Some(Side::Left),
        [true, false] => Some(Side::Right),
        _ => None,
    }
}

/// Columns and pylons are not thicker.
const PYLON_MM: f64 = 1500.0;
/// A layer of a wall without a hatch that is so thin is plaster.
const PLASTER_MM: f64 = 40.0;

/// What a layer of a wall is for, by the name of the drawing layer it is hatched on.
fn role(hatch: &Option<Hatched>) -> LayerRole {
    role_by_name(hatch.as_ref().map_or("", |h| &h.layer))
}

/// By the name of a drawing layer or of a material.
pub fn role_by_name(name: &str) -> LayerRole {
    let name = name.to_lowercase();
    let has = |own: &[&str], russian: &[&str]| own.iter().chain(russian).any(|w| name.contains(w));
    match () {
        _ if has(&["insul"], cyrillic::INSULATION) => LayerRole::Insulation,
        _ if has(&["finish", "plaster", "cladding", "render", "facade", "facing"], cyrillic::FINISH) => LayerRole::Finish,
        _ if has(&["air", "cavity"], cyrillic::AIR) => LayerRole::Air,
        _ => LayerRole::Bearing,
    }
}

/// The side covered with insulation or finish when the other one is bare.
fn cover(wall: &walls::Wall) -> Option<Side> {
    // The faces go from the right to the left.
    let bare = |hatch: Option<&Option<Hatched>>| hatch.is_some_and(|h| role(h) == LayerRole::Bearing);
    match (bare(wall.hatches.first()), bare(wall.hatches.last())) {
        (true, false) => Some(Side::Left),
        (false, true) => Some(Side::Right),
        _ => None,
    }
}

fn thicknesses(wall: &walls::Wall) -> Vec<f64> {
    wall.faces().windows(2).map(|w| round(w[1] - w[0])).collect()
}

fn quoted(words: &[&str]) -> String {
    words.iter().map(|w| format!("'{w}'")).collect::<Vec<_>>().join(" or ")
}

/// The layers in words, from the outside inwards. `said` are the words of the legend about each of them.
fn composition(wall: &walls::Wall, said: &[Vec<&str>], outside: Option<Side>) -> String {
    let how = |hatch: &Option<Hatched>, said: &[&str]| {
        let how = match hatch {
            Some(h) => format!("hatch '{}', layer '{}'", h.pattern, h.layer),
            None => "no hatch".to_owned(),
        };
        if said.is_empty() { how } else { format!("{how}; in the legend {}", quoted(said)) }
    };
    let mut parts: Vec<String> = thicknesses(wall).iter().zip(&wall.hatches).zip(said).map(|((mm, hatch), said)| format!("{mm:.0} mm ({})", how(hatch, said))).collect();
    if outside == Some(Side::Left) {
        parts.reverse();
    }
    parts.join(" + ")
}

fn sample_key(number: usize) -> String {
    format!("legend{number}")
}

/// From the outside inwards. The words of the legend become sources, numbered in `samples`.
fn layers<'l>(wall: &walls::Wall, said: Vec<Vec<&'l str>>, outside: Option<Side>, samples: &mut BTreeMap<Vec<&'l str>, usize>) -> Vec<Layer> {
    let only = wall.cuts.is_empty();
    let layer = |((mm, hatch), said): ((f64, &Option<Hatched>), Vec<&'l str>)| {
        // `Insulation`, `Cladding of brick`: the first word names the layer, the others may tell of the whole wall.
        let first = if let [one] = said[..] { one.split_whitespace().next() } else { None };
        let named = first.map_or(LayerRole::Bearing, role_by_name);
        let role = match role(hatch) {
            _ if only => LayerRole::Bearing,
            LayerRole::Bearing if named == LayerRole::Bearing && hatch.is_none() && mm <= PLASTER_MM => LayerRole::Finish,
            LayerRole::Bearing => named,
            known => known,
        };
        let mut from = from("plan");
        if !said.is_empty() {
            let next = samples.len() + 1;
            from.insert("material".to_owned(), sample_key(*samples.entry(said).or_insert(next)));
        }
        Layer { material: None, role, thickness_mm: Some(mm), from }
    };
    let mut out: Vec<Layer> = thicknesses(wall).into_iter().zip(&wall.hatches).zip(said).map(layer).collect();
    if out.iter().all(|l| l.role != LayerRole::Bearing) {
        let thickest = out.iter_mut().max_by(|a, b| a.thickness_mm.unwrap_or(0.0).total_cmp(&b.thickness_mm.unwrap_or(0.0)));
        thickest.into_iter().for_each(|l| l.role = LayerRole::Bearing);
    }
    // The faces go from the right to the left.
    if outside == Some(Side::Left) {
        out.reverse();
    }
    out
}

/// Gives each sign to the nearest opening; returns the use of the openings, by (wall, gap). `written` is what the words say.
fn attach(walls: &[walls::Wall], signs: &[Sign], written: impl Iterator<Item = (labels::Place, OpeningUse)>, doubts: &mut Vec<Doubt>) -> BTreeMap<labels::Place, Option<OpeningUse>> {
    let mut said: BTreeMap<labels::Place, Vec<OpeningUse>> = BTreeMap::new();
    for (place, usage) in written {
        said.entry(place).or_default().push(usage);
    }
    let mut lost: Vec<&Sign> = Vec::new();
    for sign in signs.iter().filter(|s| !s.mark) {
        let nearest = walls
            .iter()
            .enumerate()
            .flat_map(|(i, w)| w.gaps.iter().enumerate().filter(|(_, g)| !g.outer).filter_map(move |(j, g)| marks::distance(sign, w, g.t.0, g.t.1).map(|d| (d, (i, j)))))
            .min_by(|a, b| a.0.total_cmp(&b.0));
        match nearest {
            Some((_, key)) => said.entry(key).or_default().extend(sign.usage),
            None if sign.must_attach => {
                let close = |o: &&Sign| o.layer == sign.layer && (o.at[0] - sign.at[0]).hypot(o.at[1] - sign.at[1]) < MERGE_MM;
                if !lost.iter().any(close) {
                    lost.push(sign);
                }
            }
            None => {}
        }
    }
    for sign in lost {
        doubts.push(Doubt::new(sign.at, &sign.layer, labels::LOST));
    }
    said.into_iter()
        .map(|(key, mut uses)| {
            uses.dedup_by(|a, b| a == b);
            let first = uses.first().copied();
            let agreed = uses.iter().all(|&u| Some(u) == first);
            if !agreed {
                let (wall, gap) = (&walls[key.0], &walls[key.0].gaps[key.1]);
                let at = wall.point((gap.t.0 + gap.t.1) / 2.0);
                doubts.push(Doubt::new(at, &wall.layer, "the opening is marked both as a window and as a door"));
            }
            (key, first.filter(|_| agreed))
        })
        .collect()
}

/// Lost signs closer than this are reported once.
const MERGE_MM: f64 = 1500.0;

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn what_is_so_in_more_places_is_told_first() {
        let doubt = |x: f64, what: &str| Doubt::new([x, 0.0], "Walls", what);
        let told = gathered(vec![doubt(1.0, "a"), doubt(2.0, "b"), doubt(3.0, "b")]);
        assert_eq!(told.iter().map(|u| (u.what.as_str(), u.at_mm.len())).collect::<Vec<_>>(), [("b", 2), ("a", 1)]);
    }
}
