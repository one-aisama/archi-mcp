//! PDF sheets that are made here, point by point, and read back as drawings.

use std::fmt::Write as _;
use std::path::PathBuf;

use archi_core::model::OpeningUse;
use archi_drawings::{PictureRequest, Request, Scope, Shape, objects, overview, picture, read_walls};

/// Points in a millimetre of paper.
const PT: f64 = 72.0 / 25.4;

/// A sheet of a plan; all coordinates are millimetres of the building.
struct Plan {
    scale: f64,
    body: String,
}

impl Plan {
    fn new(scale: f64) -> Self {
        Plan { scale, body: String::new() }
    }

    fn pt(&self, v: f64) -> f64 {
        v / self.scale * PT
    }

    fn line(&mut self, pen_mm: f64, a: [f64; 2], b: [f64; 2]) {
        let [ax, ay, bx, by] = [a[0], a[1], b[0], b[1]].map(|v| self.pt(v + 2000.0));
        writeln!(self.body, "{:.4} w {ax:.4} {ay:.4} m {bx:.4} {by:.4} l S", pen_mm * PT).unwrap();
    }

    /// Text of latin letters and digits, or of the codes that ToUnicode turns into Cyrillic.
    fn text(&mut self, at: [f64; 2], upright: bool, code: &str) {
        let [x, y] = at.map(|v| self.pt(v + 2000.0));
        let turn = if upright { "0 1 -1 0" } else { "1 0 0 1" };
        writeln!(self.body, "BT /F1 {:.4} Tf {turn} {x:.4} {y:.4} Tm ({code}) Tj ET", 2.5 * PT).unwrap();
    }

    /// A dimension with ticks; the number stands over the middle of its line.
    fn dimension(&mut self, a: [f64; 2], b: [f64; 2], written: &str) {
        let upright = a[0] == b[0];
        self.line(0.13, a, b);
        for p in [a, b] {
            let k = 0.8 * self.scale;
            self.line(0.13, [p[0] - k, p[1] - k], [p[0] + k, p[1] + k]);
        }
        // Digits of Helvetica are 0.556 of the size wide.
        let half = written.len() as f64 * 0.556 * 2.5 * self.scale / 2.0;
        let above = 0.6 * self.scale;
        let middle = [(a[0] + b[0]) / 2.0, (a[1] + b[1]) / 2.0];
        let at = if upright { [middle[0] - above, middle[1] - half] } else { [middle[0] - half, middle[1] + above] };
        self.text(at, upright, written);
    }

    /// The bubble of an axis with its line, by four quarters of the circle one after another.
    fn axis(&mut self, x: f64, (top, bottom): (f64, f64), name: &str) {
        let (r, k) = (400.0, 400.0 * 0.552_285);
        let c = [x, top + r];
        self.line(0.13, [x, top], [x, bottom]);
        for [ax, ay, bx, by] in [[1.0, 0.0, 0.0, 1.0], [0.0, 1.0, -1.0, 0.0], [-1.0, 0.0, 0.0, -1.0], [0.0, -1.0, 1.0, 0.0]] {
            let at = |u: f64, v: f64| [c[0] + u, c[1] + v].map(|v| self.pt(v + 2000.0));
            let points = [at(ax * r, ay * r), at(ax * r + bx * k, ay * r + by * k), at(bx * r + ax * k, by * r + ay * k), at(bx * r, by * r)];
            let [from, one, two, to] = points.map(|p| format!("{:.4} {:.4}", p[0], p[1]));
            writeln!(self.body, "{:.4} w {from} m {one} {two} {to} c S", 0.13 * PT).unwrap();
        }
        self.text([x - 70.0, c[1] - 90.0], false, name);
    }

    fn around(&mut self, pen_mm: f64, [x0, y0, x1, y1]: [f64; 4]) {
        let corners = [[x0, y0], [x1, y0], [x1, y1], [x0, y1]];
        (0..4).for_each(|i| self.line(pen_mm, corners[i], corners[(i + 1) % 4]));
    }

    /// The strokes of a hatch, one by one: they are within an odd number of the boxes.
    fn strokes(&mut self, boxes: &[[f64; 4]], degrees: f64, step: f64) {
        let (sin, cos) = degrees.to_radians().sin_cos();
        let sides = |[x0, y0, x1, y1]: [f64; 4]| [([x0, y0], [x1, y0]), ([x1, y0], [x1, y1]), ([x1, y1], [x0, y1]), ([x0, y1], [x0, y0])];
        for k in -200..200 {
            let off = f64::from(k) * step;
            let mut at: Vec<f64> = Vec::new();
            for (a, b) in boxes.iter().flat_map(|b| sides(*b)) {
                let [p, q] = [a, b].map(|v| v[1] * cos - v[0] * sin - off);
                if (p > 0.0) != (q > 0.0) {
                    let [s, t] = [a, b].map(|v| v[0] * cos + v[1] * sin);
                    at.push(s + (t - s) * p / (p - q));
                }
            }
            at.sort_by(f64::total_cmp);
            let point = |t: f64| [t * cos - off * sin, t * sin + off * cos];
            at.as_chunks::<2>().0.iter().for_each(|p| self.line(0.1, point(p[0]), point(p[1])));
        }
    }

    /// A house 6000 by 4000 in walls of 380 with 100 of insulation and 10 of plaster: a window of 1500 in the lower wall,
    /// openings in the upper one with piers between them. A partition of 100 with two doors of 900: beside the upper wall
    /// only a corner of its last 100 is hatched. The faces run on over all the openings; only the hatch tells what is solid.
    fn house(&mut self, upper: &[[f64; 2]]) {
        let (faces, jambs) = (0.5, 0.18);
        let lower: &[[f64; 2]] = &[[2000.0, 3500.0]];
        let grown = |by: f64| [-by, -by, 6000.0 + by, 4000.0 + by];
        self.around(faces, grown(490.0));
        self.around(faces, grown(0.0));
        for by in [380.0, 480.0] {
            let [x0, y0, x1, y1] = grown(by);
            for x in [x0, x1] {
                self.line(faces, [x, y0], [x, y1]);
            }
            for (y, openings) in [(y0, lower), (y1, upper)] {
                let ends: Vec<f64> = [x0].into_iter().chain(openings.iter().flatten().copied()).chain([x1]).collect();
                ends.as_chunks::<2>().0.iter().for_each(|&[a, b]| self.line(faces, [a, y], [b, y]));
            }
        }
        for (y0, y1, openings) in [(-490.0, 0.0, lower), (4000.0, 4490.0, upper)] {
            openings.iter().flatten().for_each(|&x| self.line(jambs, [x, y0], [x, y1]));
        }
        let within = |from: f64, to: f64| {
            let holes = lower.iter().map(|[a, b]| [*a, -to, *b, -from]).chain(upper.iter().map(|[a, b]| [*a, 4000.0 + from, *b, 4000.0 + to]));
            [grown(to), grown(from)].into_iter().chain(holes).collect::<Vec<_>>()
        };
        self.strokes(&within(0.0, 380.0), 45.0, 130.0);
        for degrees in [45.0, 135.0] {
            self.strokes(&within(380.0, 480.0), degrees, 150.0);
        }
        for x in [4500.0, 4600.0] {
            self.line(faces, [x, 0.0], [x, 4000.0]);
        }
        for y in [1000.0, 1900.0, 3000.0, 3900.0] {
            self.line(jambs, [4500.0, y], [4600.0, y]);
        }
        for (y0, y1) in [(0.0, 1000.0), (1900.0, 3000.0), (3900.0, 4000.0)] {
            self.strokes(&[[4500.0, y0, 4600.0, y1]], 45.0, 130.0);
        }
        self.dimension([0.0, -1300.0], [6000.0, -1300.0], "6000");
        self.dimension([-490.0, -1800.0], [6490.0, -1800.0], "6980");
        self.dimension([-1300.0, 0.0], [-1300.0, 4000.0], "4000");
    }

    /// A room 6000 by 4000 inside walls of 200, with a window of 1200 in the lower wall.
    fn room(&mut self) {
        let pen = 0.5;
        let (w, h) = (6400.0, 4400.0);
        for (a, b) in [
            ([0.0, 0.0], [2000.0, 0.0]),
            ([3200.0, 0.0], [w, 0.0]),
            ([200.0, 200.0], [2000.0, 200.0]),
            ([3200.0, 200.0], [w - 200.0, 200.0]),
            ([2000.0, 0.0], [2000.0, 200.0]),
            ([3200.0, 0.0], [3200.0, 200.0]),
            ([w, 0.0], [w, h]),
            ([w - 200.0, 200.0], [w - 200.0, h - 200.0]),
            ([w, h], [0.0, h]),
            ([w - 200.0, h - 200.0], [200.0, h - 200.0]),
            ([0.0, h], [0.0, 0.0]),
            ([200.0, h - 200.0], [200.0, 200.0]),
        ] {
            self.line(pen, a, b);
        }
        for y in [50.0, 150.0] {
            self.line(0.18, [2000.0, y], [3200.0, y]);
        }
        // `WX-1`
        self.text([2400.0, 450.0], false, "\\001\\002-1");
    }
}

fn pdf(pages: &[(&str, &str)], objects: &[String]) -> Vec<u8> {
    let cmap = "/CIDInit /ProcSet findresource begin 12 dict begin begincmap 1 begincodespacerange <00> <ff> endcodespacerange 2 beginbfchar <01> <0057> <02> <0058> endbfchar 3 beginbfrange <30> <39> <0030> <2d> <2d> <002d> <3a> <3a> <003a> endbfrange endcmap end end";
    let mut all: Vec<Vec<u8>> = vec![Vec::new(), Vec::new()];
    let add = |all: &mut Vec<Vec<u8>>, body: String| {
        all.push(body.into_bytes());
        all.len()
    };
    let stream = |dict: &str, data: &str| format!("<< {dict} /Length {} >>\nstream\n{data}\nendstream", data.len());
    let to_unicode = add(&mut all, stream("", cmap));
    let font = add(&mut all, format!("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /FirstChar 0 /LastChar 58 /Widths [{}] /ToUnicode {to_unicode} 0 R >>", "556 ".repeat(59)));
    let extra: Vec<usize> = objects.iter().map(|o| add(&mut all, o.clone())).collect();
    let resources = format!("<< /Font << /F1 {font} 0 R >> /XObject << {} >> >>", extra.iter().enumerate().map(|(i, n)| format!("/Im{i} {n} 0 R")).collect::<Vec<_>>().join(" "));
    let kids: Vec<usize> = pages
        .iter()
        .map(|(page, content)| {
            let content = add(&mut all, stream("", content));
            add(&mut all, format!("<< /Type /Page /Parent 2 0 R {page} /Resources {resources} /Contents {content} 0 R >>"))
        })
        .collect();
    all[0] = b"<< /Type /Catalog /Pages 2 0 R >>".to_vec();
    all[1] = format!("<< /Type /Pages /Count {} /Kids [{}] >>", kids.len(), kids.iter().map(|k| format!("{k} 0 R")).collect::<Vec<_>>().join(" ")).into_bytes();
    let mut out = b"%PDF-1.7\n".to_vec();
    let mut at = Vec::new();
    for (i, body) in all.iter().enumerate() {
        at.push(out.len());
        out.extend(format!("{} 0 obj\n", i + 1).bytes());
        out.extend(body);
        out.extend(b"\nendobj\n");
    }
    let xref = out.len();
    out.extend(format!("xref\n0 {}\n0000000000 65535 f \n", all.len() + 1).bytes());
    at.iter().for_each(|a| out.extend(format!("{a:010} 00000 n \n").bytes()));
    out.extend(format!("trailer\n<< /Size {} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n", all.len() + 1).bytes());
    out
}

const A4: &str = "/MediaBox [0 0 842 595]";

struct Temp(PathBuf);

impl Drop for Temp {
    fn drop(&mut self) {
        let _ = std::fs::remove_file(&self.0);
    }
}

fn saved(name: &str, bytes: &[u8]) -> Temp {
    let file = std::env::temp_dir().join(format!("archi-pdf-{}-{name}.pdf", std::process::id()));
    std::fs::write(&file, bytes).unwrap();
    Temp(file)
}

fn drawn(written: [&str; 3]) -> Plan {
    let mut plan = Plan::new(100.0);
    plan.room();
    plan.dimension([0.0, -800.0], [6400.0, -800.0], written[0]);
    plan.dimension([200.0, 1200.0], [6200.0, 1200.0], written[1]);
    plan.dimension([-800.0, 0.0], [-800.0, 4400.0], written[2]);
    plan.text([0.0, -1600.0], false, "1:100");
    plan
}

fn request() -> Request {
    Request { wall_layers: vec!["pen 0.50".into()], ..Request::default() }
}

fn near(a: f64, b: f64) -> bool {
    (a - b).abs() <= 1.0
}

fn check_room(file: &Temp) {
    let seen = overview(&file.0, &Scope::default()).unwrap();
    assert!(near(seen.units.mm_per_unit, 100.0), "{:?} {:?}", seen.units, seen.notes);
    assert_eq!((seen.dimensions.total, seen.dimensions.differ.len()), (3, 0), "{:?}", seen.dimensions);
    let reading = read_walls(&file.0, &request()).unwrap();
    let walls = &reading.model.walls;
    assert_eq!(walls.len(), 4, "{walls:#?} {:#?}", reading.unclear);
    let mut lengths: Vec<f64> = walls.iter().map(|w| w.length_mm()).collect();
    lengths.sort_by(f64::total_cmp);
    for (got, want) in lengths.iter().zip([4200.0, 4200.0, 6200.0, 6200.0]) {
        assert!(near(*got, want), "{lengths:?}");
    }
    assert!(walls.iter().all(|w| near(w.drawn_mm.unwrap(), 200.0)));
    let openings: Vec<_> = walls.iter().flat_map(|w| &w.openings).collect();
    assert_eq!(openings.len(), 1, "{walls:#?}");
    assert!(near(openings[0].width_mm, 1200.0));
    assert_eq!(openings[0].usage, Some(OpeningUse::Window));
}

#[test]
fn a_plan_is_read_from_its_printed_sheet() {
    let content = drawn(["6400", "6000", "4400"]).body;
    let file = saved("plan", &pdf(&[(A4, &content)], &[]));
    check_room(&file);
    assert!(overview(&file.0, &Scope::default()).unwrap().texts.iter().any(|t| t.text == "WX-1"));
}

#[test]
fn an_axis_in_a_circle_of_four_arcs_is_one_and_no_end_of_a_dimension() {
    let mut plan = drawn(["6400", "6000", "4400"]);
    // Both lines cross the dimensions between their numbers and their ticks.
    for (x, name) in [(2300.0, "1"), (4100.0, "2")] {
        plan.axis(x, (5600.0, -1200.0), name);
    }
    let file = saved("axes", &pdf(&[(A4, &plan.body)], &[]));
    let seen = overview(&file.0, &Scope::default()).unwrap();
    assert_eq!(seen.axes.iter().map(|a| a.name.as_str()).collect::<Vec<_>>(), ["1", "2"], "{:?}", seen.notes);
    assert_eq!((seen.dimensions.total, seen.dimensions.differ.len()), (3, 0), "{:?}", seen.dimensions);
    check_room(&file);
}

#[test]
fn a_sheet_with_larger_details_keeps_the_scale_that_it_claims() {
    let mut sheet = Plan::new(50.0);
    sheet.text([0.0, -1000.0], false, "1:50");
    sheet.dimension([0.0, 0.0], [3000.0, 0.0], "3000");
    sheet.dimension([0.0, 0.0], [0.0, 2000.0], "2000");
    sheet.dimension([0.0, 3000.0], [1500.0, 3000.0], "1500");
    let mut details = Plan::new(25.0);
    for i in 0..8 {
        let (y, long) = (400.0 * f64::from(i), 300.0 + 50.0 * f64::from(i));
        details.dimension([2500.0, y], [2500.0 + long, y], &long.to_string());
    }
    let file = saved("details", &pdf(&[(A4, &(sheet.body + &details.body))], &[]));
    let seen = overview(&file.0, &Scope::default()).unwrap();
    assert!(near(seen.units.mm_per_unit, 50.0), "{:?} {:?}", seen.units, seen.notes);
    assert!(seen.notes.iter().any(|n| n.contains("a part of the sheet is drawn at 1:25")), "{:?}", seen.notes);
}

#[test]
fn a_turned_page_reads_the_same() {
    let content = drawn(["6400", "6000", "4400"]).body;
    let file = saved("turned", &pdf(&[("/MediaBox [0 0 842 595] /Rotate 90", &content)], &[]));
    check_room(&file);
}

#[test]
fn a_number_that_is_not_what_is_drawn_is_told() {
    let content = drawn(["6400", "6500", "4400"]).body;
    let file = saved("wrong", &pdf(&[(A4, &content)], &[]));
    let seen = overview(&file.0, &Scope::default()).unwrap();
    assert!(seen.units.declared, "two numbers agree with a third one missing: {:?}", seen.notes);
    assert_eq!(seen.dimensions.differ.len(), 1, "{:?}", seen.dimensions);
    assert_eq!(seen.dimensions.differ[0].written, "6500");
}

#[test]
fn without_dimensions_the_label_is_not_believed() {
    let mut plan = Plan::new(100.0);
    plan.room();
    plan.text([0.0, -1600.0], false, "1:100");
    let file = saved("bare", &pdf(&[(A4, &plan.body)], &[]));
    let error = read_walls(&file.0, &request()).unwrap_err();
    assert!(error.message.contains("units"), "{error}");
    let seen = overview(&file.0, &Scope::default()).unwrap();
    assert!(seen.notes.iter().any(|n| n.contains("mm_per_unit = 100")), "{:?}", seen.notes);
    let reading = read_walls(&file.0, &Request { mm_per_unit: Some(100.0), ..request() }).unwrap();
    assert_eq!(reading.model.walls.len(), 4);
}

#[test]
fn every_page_is_read_in_its_own_scale() {
    let plan = drawn(["6400", "6000", "4400"]).body;
    let labelled = |scale: f64, label: &str| {
        let mut page = Plan::new(scale);
        page.room();
        page.text([0.0, -800.0], false, label);
        page
    };
    let facade = labelled(50.0, "1:50").body;
    // Numbers in the cells of a table stand over its lines as they do on dimensions.
    let mut list = Plan::new(1.0);
    for (x, y) in (0..4).flat_map(|i| (0..5).map(move |j| (20.0 * f64::from(i) - 1970.0, 8.0 * f64::from(j) - 1970.0))) {
        list.line(0.18, [x, y], [x + 20.0, y]);
        list.line(0.18, [x, y], [x, y + 8.0]);
        list.text([x + 9.0, y + 0.8], false, "1");
    }
    // Three numbers that agree by chance on a scale nobody draws in.
    let mut odd = Plan::new(1.28);
    for (y, long) in [(-1900.0, 100.0), (-1860.0, 120.0), (-1820.0, 90.0)] {
        odd.dimension([-1950.0, y], [-1950.0 + long, y], &long.to_string());
    }
    let mut pages = vec![(A4, plan.as_str()), (A4, facade.as_str()), (A4, list.body.as_str()), (A4, odd.body.as_str())];
    pages.extend(std::iter::repeat_n((A4, "0.5 w 100 100 m 200 100 l S"), 42));
    let file = saved("album", &pdf(&pages, &[]));
    let seen = overview(&file.0, &Scope::default()).unwrap();
    let told: Vec<_> = seen.parts.iter().take(4).map(|p| (p.sheet.as_deref().unwrap(), p.scale)).collect();
    assert_eq!((seen.parts.len(), told), (46, vec![("Page 1", Some(100.0)), ("Page 2", Some(50.0)), ("Page 3", Some(100.0)), ("Page 4", Some(100.0))]));
    for said in ["page 2: the scale 1:50 is taken from the words on the sheet", "pages 3–46: the dimensions do not prove the scale, 1:100 is taken as on page 1"] {
        assert!(seen.notes.iter().any(|n| n.starts_with(said)), "{said}: {:?}", seen.notes);
    }
    let reading = read_walls(&file.0, &Request { area_mm: Some(seen.parts[1].area_mm), ..request() }).unwrap();
    assert!(reading.model.walls.len() == 4 && reading.model.walls.iter().all(|w| near(w.drawn_mm.unwrap(), 200.0)), "{:#?}", reading.model.walls);

    // The set is printed on half as large sheets: its labels do not know it.
    let mut small = labelled(100.0, "1:50");
    small.dimension([0.0, -1600.0], [6400.0, -1600.0], "6400");
    small.dimension([200.0, 1200.0], [6200.0, 1200.0], "6000");
    small.dimension([-800.0, 0.0], [-800.0, 4400.0], "4400");
    let file = saved("small", &pdf(&[(A4, &small.body), (A4, &labelled(100.0, "1:50").body)], &[]));
    let seen = overview(&file.0, &Scope::default()).unwrap();
    assert_eq!(seen.parts.iter().map(|p| p.scale).collect::<Vec<_>>(), [Some(100.0); 2], "{:?}", seen.notes);
}

#[test]
fn a_hatch_drawn_by_strokes_tells_the_walls_their_layers_and_their_openings() {
    // A pier of 100 is too narrow to show the hatch of the insulation.
    for pier in [100.0, 250.0, 500.0] {
        house_of_strokes(&[[300.0, 1200.0], [1200.0 + pier, 2200.0 + pier], [2200.0 + 2.0 * pier, 3100.0 + 2.0 * pier]]);
    }
}

#[test]
fn strokes_of_two_hatches_on_one_line_stay_apart() {
    // So they lie in the first pier, one in the wall and one in its insulation.
    house_of_strokes(&[[600.0, 1500.0], [1750.0, 3250.0], [3500.0, 4400.0]]);
}

/// The thickness of a wall, those of its layers and its openings: where they begin and how wide they are.
type Row = (f64, Vec<f64>, Vec<(f64, f64)>);

fn house_of_strokes(upper: &[[f64; 2]]) {
    let mut plan = Plan::new(100.0);
    plan.house(upper);
    let file = saved(&format!("strokes{}", upper[1][1]), &pdf(&[(A4, &plan.body)], &[]));
    let seen = overview(&file.0, &Scope::default()).unwrap();
    let thin = seen.layers.iter().find(|l| l.name == "pen 0.10").unwrap();
    assert!(thin.lines == 0 && ["lines 45° every 130 mm", "grid 45° every 150 mm"].iter().all(|p| thin.patterns.contains_key(*p)), "{:?} {:?}", thin.lines, thin.patterns);

    let reading = read_walls(&file.0, &request()).unwrap();
    let mut walls: Vec<Row> = Vec::new();
    for w in &reading.model.walls {
        let mut layers: Vec<f64> = w.layers.iter().map(|l| l.thickness_mm.unwrap().round()).collect();
        layers.sort_by(f64::total_cmp);
        walls.push((w.drawn_mm.unwrap().round(), layers, w.openings.iter().map(|o| (o.left_mm.round(), o.width_mm.round())).collect()));
    }
    walls.sort_by(|a, b| a.0.total_cmp(&b.0).then(a.2.len().cmp(&b.2.len())));
    // From the middle of the left wall to the windows and from that of the lower one to the doors.
    let outer = |openings| (490.0, vec![10.0, 100.0, 380.0], openings);
    let upper = upper.iter().map(|[from, to]| (from + 245.0, to - from)).collect();
    let expected = [(100.0, vec![100.0], vec![(1245.0, 900.0), (3245.0, 900.0)]), outer(vec![]), outer(vec![]), outer(vec![(2245.0, 1500.0)]), outer(upper)];
    assert_eq!(walls, expected, "{:#?}", reading.unclear);
    assert!(reading.unclear.iter().any(|u| u.what.contains("counted as openings")), "{:#?}", reading.unclear);
    assert_eq!(reading.rooms.iter().map(|r| r.area_m2.unwrap()).collect::<Vec<_>>(), [18.0, 5.6]);
}

#[test]
fn a_door_swing_stays_an_arc() {
    // A quarter of a circle of radius 100 points around (200, 200).
    let content = "0.5 w 300 200 m 300 255.228 255.228 300 200 300 c S";
    let file = saved("arc", &pdf(&[(A4, content)], &[]));
    let all = objects(&file.0, &[format!("pen {:.2}", 0.5 / PT)], &[], &Scope { mm_per_unit: Some(1.0), ..Scope::default() }).unwrap();
    let [object] = all.objects.as_slice() else { panic!("{all:?}") };
    let Shape::Arc { radius_mm, .. } = object.shape else { panic!("{object:?}") };
    assert!((radius_mm - 100.0 / PT).abs() < 0.05, "{radius_mm}");
}

#[test]
fn a_scan_is_said_to_be_one_and_is_shown() {
    let image = "<< /Type /XObject /Subtype /Image /Width 2 /Height 2 /ColorSpace /DeviceGray /BitsPerComponent 8 /Length 4 >>\nstream\n\x10\x60\x60\x10\nendstream";
    let file = saved("scan", &pdf(&[(A4, "q 842 0 0 595 0 0 cm /Im0 Do Q")], &[image.to_owned()]));
    let seen = overview(&file.0, &Scope::default()).unwrap();
    assert!(seen.notes.iter().any(|n| n.contains("scan")), "{:?}", seen.notes);
    let shown = picture(&file.0, &PictureRequest { width_px: 600, ..PictureRequest::default() }).unwrap();
    assert_eq!(shown.width_px, 600);
    let map = tiny_skia::Pixmap::decode_png(&shown.png).unwrap();
    assert!(map.pixel(100, 100).unwrap().red() < 200);
    assert!(seen.scan);
    let asked = read_walls(&file.0, &Request { wall_layers: vec!["pen 0.25".to_owned()], mm_per_unit: Some(100.0), ..Request::default() });
    assert!(asked.unwrap_err().message.contains("scan"));
}

#[test]
fn a_spoilt_file_is_refused() {
    let file = saved("spoilt", b"%PDF-1.7\nnothing");
    assert!(overview(&file.0, &Scope::default()).is_err());
}
