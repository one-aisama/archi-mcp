//! `archi doctor`: what of the installation works, what does not and what to do about it.

use std::path::{Path, PathBuf};

use archi_revit::Client;
use serde_json::{Map, Value, json};

use crate::server::Archi;
use crate::settings::env;

/// A drawing the program carries, to see that drawings are read.
const DRAWING: &[u8] = include_bytes!("../../../testbed/drawings/plan.dxf");
const HOST: &str = "Archi.Revit.Host";

#[derive(Clone, Copy, PartialEq)]
enum State {
    Good,
    Bad,
    Skipped,
}

#[derive(Default)]
struct Report {
    bad: bool,
}

impl Report {
    fn say(&mut self, state: State, what: impl std::fmt::Display) {
        self.bad |= state == State::Bad;
        let mark = match state {
            State::Good => "  ok   ",
            State::Bad => "  BAD  ",
            State::Skipped => "  -    ",
        };
        println!("{mark}{what}");
    }
}

/// `true` when nothing is wrong. What could not be looked at is said and is not counted as wrong.
pub async fn run(archi: &Archi, settings: &Path) -> bool {
    let mut report = Report::default();
    println!("Archi {}", env!("CARGO_PKG_VERSION"));
    let have = if settings.is_file() { "settings:" } else { "no settings, everything is by default:" };
    report.say(State::Good, format!("{have} {}", settings.display()));
    installed(&mut report);
    manifest(&mut report);
    revit(&mut report, &archi.revit).await;
    drawing(&mut report, archi).await;
    println!("{}", if report.bad { "Something is wrong: the lines marked BAD say what to do." } else { "Nothing wrong was found." });
    !report.bad
}

fn installed(report: &mut Report) {
    if !cfg!(windows) {
        return report.say(State::Skipped, "Revit: this system is not Windows, not checked");
    }
    let program = PathBuf::from(env("ProgramFiles").unwrap_or_else(|| "C:\\Program Files".into())).join("Autodesk\\Revit 2025\\Revit.exe");
    if program.is_file() {
        report.say(State::Good, format!("Revit 2025: {}", program.display()));
    } else {
        report.say(State::Bad, format!("Revit 2025 was not found at {}. Install Revit 2025; if it is installed elsewhere, this does no harm", program.display()));
    }
}

/// The add-in files of Revit 2025 that load Archi, with the program each names.
fn manifests(folders: &[PathBuf]) -> Vec<(PathBuf, Option<PathBuf>)> {
    let files = folders.iter().filter_map(|f| std::fs::read_dir(f).ok()).flatten().filter_map(|e| Some(e.ok()?.path()));
    files
        .filter(|p| p.extension().is_some_and(|e| e.eq_ignore_ascii_case("addin")))
        .filter_map(|p| {
            let text = std::fs::read_to_string(&p).ok()?;
            text.contains(HOST).then(|| {
                let assembly = text.split_once("<Assembly>").and_then(|(_, rest)| rest.split_once("</Assembly>")).map(|(a, _)| PathBuf::from(a.trim()));
                (p, assembly)
            })
        })
        .collect()
}

fn manifest(report: &mut Report) {
    if !cfg!(windows) {
        return;
    }
    let folders: Vec<PathBuf> = ["APPDATA", "ProgramData"].iter().filter_map(|v| env(v)).map(|v| PathBuf::from(v).join("Autodesk\\Revit\\Addins\\2025")).collect();
    let found = manifests(&folders);
    match found.as_slice() {
        [] => report.say(State::Bad, "the add-in is not connected to Revit: run install.ps1"),
        [(file, Some(assembly))] if assembly.is_file() => report.say(State::Good, format!("add-in: {} -> {}", file.display(), assembly.display())),
        [(file, _)] => report.say(State::Bad, format!("{} points to a file that is not there: run install.ps1", file.display())),
        several => {
            let names: Vec<String> = several.iter().map(|(f, _)| f.display().to_string()).collect();
            report.say(State::Bad, format!("the add-in is connected several times, leave one file: {}", names.join(", ")));
        }
    }
}

async fn revit(report: &mut Report, client: &Client) {
    let running = match client.instances() {
        Ok(running) => running,
        Err(e) => return report.say(State::Bad, format!("connection to Revit: {e}")),
    };
    if running.is_empty() {
        return report.say(State::Skipped, "connection to Revit not checked: no Revit with the add-in is running. Start Revit and repeat archi doctor");
    }
    for instance in running {
        match client.ping(&instance).await {
            Ok(ping) => {
                let busy = ping.busy_with.map(|w| format!(", the window '{w}' is open: close it")).unwrap_or_default();
                report.say(State::Good, format!("Revit {} (process {}) answers, its commands are of {}{busy}", instance.year, instance.pid, ping.engine));
            }
            Err(e) => report.say(State::Bad, format!("Revit (process {}) does not answer: {e}. Restart Revit", instance.pid)),
        }
    }
}

async fn drawing(report: &mut Report, archi: &Archi) {
    let file = std::env::temp_dir().join(format!("archi-doctor-{}.dxf", std::process::id()));
    if let Err(e) = std::fs::write(&file, DRAWING) {
        return report.say(State::Bad, format!("nothing can be written to the temporary folder: {e}"));
    }
    let arguments: Map<String, Value> = [("path".to_owned(), json!(file))].into_iter().collect();
    let answer = archi.call("drawing_read", arguments).await.finish(&archi.out);
    let _ = std::fs::remove_file(&file);
    match answer.is_error {
        Some(true) => report.say(State::Bad, format!("the sample drawing is not read: {}", answer.structured_content.unwrap_or_default())),
        _ => report.say(State::Good, "drawings are read"),
    }
}
