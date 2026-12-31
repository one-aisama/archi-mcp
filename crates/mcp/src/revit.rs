//! Tools that talk to Revit.

use std::time::Duration;

use archi_revit::{Error, Instance};
use serde_json::{Map, Value, json};
use tokio::task::JoinSet;
use tokio::time::timeout;

use crate::args::Args;
use crate::catalog::{self, Catalogue, Entry, Found};
use crate::reply::{Paged, Refusal, Reply, few, nulls, picture_file, shorten, unknown_values};
use crate::{drawing, lengths};
use crate::server::Archi;

/// A request that Revit is still working on.
#[derive(Clone, Debug)]
pub enum Pending {
    Read(Reading),
    Commands { query: Option<String>, group: Option<String>, limit: usize },
    Run { apply: bool },
    View,
    Status,
    File,
}

/// What is read from a model, and from which element of the list on.
#[derive(Clone, Copy, Debug)]
pub enum Reading {
    Survey,
    Walls(usize),
    Find(usize),
    Schedule(usize),
}

impl Reading {
    fn reply(self, result: Value) -> Reply {
        match self {
            Self::Survey => survey_reply(result),
            Self::Walls(offset) => walls_reply(result, offset),
            Self::Find(offset) => found_reply(result, offset),
            Self::Schedule(offset) => schedule_reply(result, offset),
        }
    }
}

/// Width of a picture and the size of the file above which it is taken again, smaller.
const WIDTH: u64 = 1600;
const PICTURE_BYTES: u64 = 900_000;

/// How long the others are waited for while one Revit of several is looked for. A free one tells at once what is open in it.
const LOOKING: Duration = Duration::from_secs(5);

fn several(list: &[Instance]) -> Value {
    list.iter().map(|i| json!({"revit": i.pid, "year": i.year})).collect()
}

/// The Revit a call is for: the named one, the only one, or the only one where the file of the call is open.
pub async fn chosen(archi: &Archi, revit: Option<u32>, document: Option<&str>) -> Result<Instance, Refusal> {
    let list = match archi.revit.pick(revit) {
        Err(Error::Several(list)) => list,
        one => return Ok(one?),
    };
    let mut asked = JoinSet::new();
    for revit in list {
        let client = archi.revit.clone();
        asked.spawn(async move {
            let status = timeout(LOOKING, client.request(&revit, "status", Map::new())).await;
            (revit, status)
        });
    }
    let (mut all, mut fits) = (Vec::new(), Vec::new());
    while let Some(answer) = asked.join_next().await {
        let (revit, status) = answer.map_err(|e| Refusal::new("internal", e.to_string()))?;
        let mut one = json!({"revit": revit.pid, "year": revit.year});
        match status {
            Ok(Ok(status)) => {
                let open = status["open"].as_array().map(Vec::as_slice).unwrap_or_default();
                let named = |file: &&Value| ["title", "path"].iter().any(|k| file[k].as_str().is_some_and(|have| document.is_some_and(|d| same(have, d))));
                if open.iter().any(|f| named(&f)) {
                    fits.push(revit.clone());
                }
                one["open"] = open.iter().map(|f| f["title"].clone()).collect();
            }
            Ok(Err(e)) => one["problem"] = json!(e.to_string()),
            Err(_) => one["problem"] = json!("it is busy and did not say what is open in it"),
        }
        all.push((revit.pid, one));
    }
    if let [one] = &fits[..] {
        return Ok(one.clone());
    }
    all.sort_by_key(|a| a.0);
    let why = match document {
        Some(name) if fits.is_empty() => format!("Several Revits are running, and the file '{name}' is open in none of them"),
        Some(name) => format!("The file '{name}' is open in several Revits"),
        None => format!("Several Revits are running: {}", all.len()),
    };
    Err(Refusal::new("several_running", why).details(all.into_iter().map(|a| a.1).collect::<Vec<_>>().into()).next("Repeat the call with the field revit: its number is in the list, next to what is open in it"))
}

/// Names of files as Revit compares them, the ending of the title being shown or not.
fn same(have: &str, asked: &str) -> bool {
    let plain = |name: &str| name.replace('/', "\\").to_lowercase().trim_end_matches(".rvt").to_owned();
    plain(have) == plain(asked)
}

impl From<Error> for Refusal {
    fn from(error: Error) -> Self {
        let message = error.to_string();
        let refusal = |code: &str| Refusal::new(code, message.clone());
        match error {
            Error::NotRunning => refusal("not_running").next("Ask the user to start Revit and open the file. If Revit is open, the Archi add-in is not loaded in it"),
            Error::NoSuchRevit { running, .. } => refusal("not_found").details(several(&running)).next("Take the number for revit from the list"),
            Error::Several(list) => refusal("several_running").details(several(&list)).next("Repeat the call with the field revit"),
            Error::Busy { .. } => refusal("busy").next("Ask the user to close the window or finish the action in Revit, then repeat"),
            Error::StillRunning { pid, job } => refusal("still_running").details(json!({"job": format!("{pid}.{job}")})),
            Error::Refused { code, place, details, others, .. } => {
                let next = advice(&code, place.as_deref().unwrap_or_default());
                let more = others.is_some();
                let refusal = Refusal { place, details, others, ..Refusal::new(code, message.clone()) }.next(next);
                if more { refusal.next("also_refused has the other mistakes of the same request: correct all of them at once. Some may come from the first one") } else { refusal }
            }
            Error::Silent { .. } => refusal("not_responding").next("Repeating is no use. Ask the user to look at the window of Revit: close the message about a failure, start Revit again and open the file. A very busy computer answers the same way: then wait"),
            Error::Gone { .. } => refusal("revit_gone").next("Ask the user to start Revit and open the file, then repeat"),
            Error::Unreachable(_) => refusal("unreachable").next("The request was not delivered. Check revit_status and repeat"),
            Error::Lost(_) => refusal("lost").next("Do not repeat a change blindly: first read the model with revit_read"),
            Error::Garbage(_) => refusal("bad_reply").next("Check revit_status; the versions of the program and of the add-in may differ"),
        }
    }
}

/// What to do about a refusal of the add-in. The place in the request says what was not found: a phase, a command or something in the model.
fn advice(code: &str, place: &str) -> &'static str {
    match code {
        "changed_by_hand" => "Ask the user whose version to keep; with their permission, over_hand_changes",
        "unsaved" => "Ask the user whether to save the changes; discard=true loses them and needs their permission",
        "mismatch" => "The model was not changed. Compare asked and got in details and correct the request",
        "exists_different" => "To change an element that exists, take the command .change",
        "no_document" => "revit_status shows what is open; revit_file opens a file",
        _ if place == "phase" => "The model was not changed. Repeat with one of the named phases or without phase; the command phase.create makes a new one",
        "not_found" if place.starts_with("commands[") && place.ends_with("].name") => "The model was not changed. Find the command by words: revit_commands with the field query",
        "bad_args" => "The model was not changed. revit_commands with query = the name of the command shows its fields",
        "not_found" | "ambiguous" => "The model was not changed. revit_read shows the names and ids of what is in the file: find with the field categories, and types=true for types",
        _ => "The model was not changed. Correct the cause and repeat",
    }
}

/// What to do about a failure depends on what was asked for: after a change nobody knows whether it was made.
fn refusal(error: Error, of: &Pending) -> Refusal {
    let changes = matches!(of, Pending::Run { apply: true, .. } | Pending::File);
    let unknown = matches!(&error, Error::Lost(_) | Error::Garbage(_)) || matches!(&error, Error::Refused { code, .. } if code == "internal");
    let (lost, gone) = (matches!(error, Error::Lost(_)), matches!(error, Error::Gone { .. }));
    let mut refusal = Refusal::from(error);
    let next = if gone && matches!(of, Pending::Run { .. }) {
        "Everything that was not saved is lost; the file on disk is as it was last saved. Ask the user to start Revit and open the file, read the model and repeat. If it falls again, halve the list of commands: that finds the command it falls on"
    } else if gone && matches!(of, Pending::File) {
        "Whether the file was written is not known. Ask the user to start Revit, open the file and check it"
    } else if changes && unknown {
        "It is not known whether this was done. Do not repeat blindly: first look at revit_status and read the model with revit_read"
    } else if lost {
        "The model was not changed. Check revit_status and repeat"
    } else if matches!(of, Pending::File) && refusal.code == "exists_different" {
        "There is such a file already: open it (action=open) or give another path"
    } else {
        return refusal;
    };
    refusal.next = vec![next.to_owned()];
    refusal
}

/// Sends one operation. A long one is not an error: it gets a number to be asked about later.
pub async fn ask(archi: &Archi, revit: &Instance, op: &str, fields: Value, pending: Pending) -> Result<Result<Value, Reply>, Refusal> {
    let fields = match fields {
        Value::Object(map) => map,
        _ => Map::new(),
    };
    match archi.revit.request(revit, op, fields).await {
        Ok(result) => Ok(Ok(result)),
        Err(Error::StillRunning { pid, job }) => Ok(Err(running(archi, format!("{pid}.{job}"), pending))),
        Err(e) => Err(refusal(e, &pending)),
    }
}

fn running(archi: &Archi, job: String, pending: Pending) -> Reply {
    let mut reply = Reply::new(json!({"status": "running", "job": job}));
    reply.missing("There is no result yet");
    reply.next(format!("Do not repeat the request. Wait and call revit_status with job=\"{job}\""));
    archi.jobs.lock().unwrap_or_else(|e| e.into_inner()).insert(job, pending);
    reply
}

pub async fn status(archi: &Archi, mut args: Args) -> Result<Reply, Refusal> {
    if let Some(job) = args.text("job")? {
        return job_result(archi, &job).await;
    }
    let chosen = args.revit()?;
    let running = match chosen {
        Some(pid) => vec![archi.revit.pick(Some(pid))?],
        None => archi.revit.instances()?,
    };
    if running.is_empty() {
        return Err(Error::NotRunning.into());
    }
    let single = running.len() == 1;
    let mut reply = Reply::default();
    let mut revits = Vec::new();
    for revit in &running {
        let mut one = json!({"revit": revit.pid, "year": revit.year});
        match state(archi, revit).await {
            Ok(Ok(status)) => {
                describe(&mut reply, &status);
                for key in ["build", "language", "active", "open"] {
                    one[key] = status[key].clone();
                }
            }
            Ok(Err(job)) => return Ok(job),
            Err(e) if single && !matches!(e, Error::Busy { .. }) => return Err(e.into()),
            Err(e) => {
                if let Error::Busy { dialog: Some(title), .. } = &e {
                    one["busy_with"] = json!(title);
                    reply.next("Ask the user to close the window in Revit");
                }
                one["problem"] = json!(e.to_string());
                reply.missing(format!("What is open in Revit {} is not known: {e}", revit.pid));
            }
        }
        revits.push(one);
    }
    if !single {
        reply.next("Several Revits are running: give the field revit in the other tools");
    }
    reply.data.insert("revits".to_owned(), revits.into());
    Ok(reply)
}

async fn state(archi: &Archi, revit: &Instance) -> Result<Result<Value, Reply>, Error> {
    match archi.revit.request(revit, "status", Map::new()).await {
        Ok(status) => Ok(Ok(status)),
        Err(Error::StillRunning { pid, job }) => Ok(Err(running(archi, format!("{pid}.{job}"), Pending::Status))),
        Err(e) => Err(e),
    }
}

fn describe(reply: &mut Reply, status: &Value) {
    let open = status["open"].as_array().map(Vec::as_slice).unwrap_or_default();
    if open.is_empty() {
        reply.missing("No file is open in Revit");
        reply.next("revit_file opens or makes a file; which one is for the user to decide");
    } else {
        reply.next("revit_read reads the model, revit_commands finds commands");
    }
    for file in open.iter().filter(|f| f["path"] == "") {
        reply.missing(format!("The file '{}' has never been saved", file["title"].as_str().unwrap_or("?")));
    }
}

async fn job_result(archi: &Archi, job: &str) -> Result<Reply, Refusal> {
    let (pid, id) = job
        .split_once('.')
        .and_then(|(pid, id)| Some((pid.parse().ok()?, id)))
        .ok_or_else(|| Refusal::at("The number of a job is taken from the reply of a tool as a whole", "job"))?;
    let pending = archi.jobs.lock().unwrap_or_else(|e| e.into_inner()).get(job).cloned();
    let outcome = match archi.revit.pick(Some(pid)) {
        Ok(revit) => archi.revit.result(&revit, id).await,
        // The one that was doing the job is not among the running ones.
        Err(Error::NotRunning | Error::NoSuchRevit { .. }) => Err(Error::Gone { pid }),
        Err(e) => Err(e),
    };
    if let Err(Error::StillRunning { .. }) = outcome {
        let pending = pending.unwrap_or(Pending::Status);
        return Ok(running(archi, job.to_owned(), pending));
    }
    // The add-in forgets the job once it has answered.
    if matches!(outcome, Ok(_) | Err(Error::Refused { .. } | Error::Gone { .. })) {
        archi.jobs.lock().unwrap_or_else(|e| e.into_inner()).remove(job);
    }
    if let Err(Error::Refused { code, place: None, .. }) = &outcome
        && code == "not_found"
    {
        return Err(Refusal::new("not_found", "Revit does not remember such a job: its answer has been taken already, or Revit has been restarted since").next("Whether it was done can be seen in the model itself: revit_read"));
    }
    let result = outcome.map_err(|e| refusal(e, pending.as_ref().unwrap_or(&Pending::Status)))?;
    match pending {
        Some(Pending::Read(what)) => Ok(what.reply(result)),
        Some(Pending::Commands { query, group, limit }) => commands_reply(&result, query.as_deref(), group.as_deref(), limit),
        Some(Pending::Run { .. }) => Ok(run_reply(result)),
        Some(Pending::View) => picture_reply(&result),
        Some(Pending::File) => Ok(file_reply(result)),
        Some(Pending::Status) | None => Ok(Reply::new(json!({"job": job, "result": result}))),
    }
}

/// Files of Revit: each action takes its own fields and no others.
const FILE_ACTIONS: [(&str, &[&str], &[&str]); 4] = [("new", &["path"], &["template"]), ("open", &["path"], &[]), ("save", &["document"], &[]), ("close", &["document"], &["discard"])];

pub async fn file(archi: &Archi, mut args: Args) -> Result<Reply, Refusal> {
    let action = args.required_text("action")?;
    let Some((_, needed, allowed)) = FILE_ACTIONS.iter().find(|a| a.0 == action) else {
        return Err(Refusal::at("Field 'action': new, open, save or close", "action"));
    };
    let mut fields = Map::new();
    for name in ["path", "template"] {
        fields.extend(args.path(name)?.map(|v| (name.to_owned(), json!(v))));
    }
    fields.extend(args.text("document")?.map(|v| ("document".to_owned(), json!(v))));
    if args.flag("discard")? {
        fields.insert("discard".into(), true.into());
    }
    if let Some(lost) = needed.iter().find(|n| !fields.contains_key(**n)) {
        return Err(Refusal::at(format!("action={action} needs the field '{lost}'"), lost));
    }
    if let Some(extra) = fields.keys().find(|k| !needed.contains(&k.as_str()) && !allowed.contains(&k.as_str())) {
        return Err(Refusal::at(format!("action={action} takes no field '{extra}'"), extra));
    }
    let named = fields.get("document").or(fields.get("path")).and_then(Value::as_str);
    let revit = chosen(archi, args.revit()?, named).await?;
    match ask(archi, &revit, &format!("file.{action}"), Value::Object(fields), Pending::File).await? {
        Ok(result) => Ok(file_reply(result)),
        Err(job) => Ok(job),
    }
}

fn file_reply(mut result: Value) -> Reply {
    let closed = !result["closed"].is_null();
    let asked = result.as_object_mut().and_then(|r| r.remove("asked_by_revit"));
    let mut reply = Reply::new(json!({ "file": result }));
    reply.data.extend(asked.map(|a| ("asked_by_revit".to_owned(), a)));
    if !closed {
        reply.next("In the other tools the file is named in the field document: by its title or path");
    }
    reply
}

/// From a glance at the whole model to its walls with every layer, or to any elements with any parameters.
pub async fn read(archi: &Archi, mut args: Args) -> Result<Reply, Refusal> {
    let document = args.required_text("document")?;
    let offset = args.offset()?;
    let (op, what, mut fields) = match (args.take("walls"), args.take("find"), args.text("schedule")?) {
        (None, None, None) => ("survey", Reading::Survey, json!({})),
        (Some(Value::String(all)), None, None) if all == "all" => ("read", Reading::Walls(offset), json!({})),
        (Some(Value::Array(ids)), None, None) if !ids.is_empty() && ids.iter().all(Value::is_string) => ("read", Reading::Walls(offset), json!({ "ids": ids })),
        (Some(_), None, None) => return Err(Refusal::at("Field 'walls': \"all\" or a list of ids of walls that is not empty", "walls")),
        (None, Some(Value::Object(mut request)), None) => {
            request.insert("offset".into(), offset.into());
            ("find", Reading::Find(offset), json!({ "request": request }))
        }
        (None, Some(_), None) => return Err(Refusal::at("Field 'find': an object with conditions is needed", "find")),
        (None, None, Some(name)) => ("table", Reading::Schedule(offset), json!({ "schedule": name })),
        _ => return Err(Refusal::at("Only one of these at a time: walls, find or schedule", "find")),
    };
    let revit = chosen(archi, args.revit()?, Some(&document)).await?;
    fields["document"] = json!(document);
    Ok(match ask(archi, &revit, op, fields, Pending::Read(what)).await? {
        Ok(result) => what.reply(result),
        Err(job) => job,
    })
}

fn survey_reply(model: Value) -> Reply {
    let of_rooms = |what: &str| model["rooms"][what].as_array().map_or(0, Vec::len);
    let (unplaced, open) = (of_rooms("unplaced"), of_rooms("not_enclosed"));
    let warnings: u64 = model["warnings"].as_array().into_iter().flatten().filter_map(|w| w["count"].as_u64()).sum();
    let unloaded = model["links"].as_array().into_iter().flatten().filter(|l| l["loaded"] == false).count();
    let mut reply = Reply::new(model);
    if unloaded > 0 {
        reply.missing(format!("Linked files that are not loaded: {unloaded}; what is in them cannot be seen from here"));
    }
    for (count, what) in [(unplaced, "Rooms that are not placed"), (open, "Rooms that are not enclosed"), (warnings as usize, "Warnings of Revit in the model")] {
        if count > 0 {
            reply.next(format!("{what}: {count}"));
        }
    }
    reply.next("Next: walls for walls with their layers, find for any elements and their parameters, schedule for the rows of a schedule");
    reply
}

fn found_reply(found: Value, offset: usize) -> Reply {
    let list = if found["groups"].is_array() { "groups" } else { "elements" };
    let total = found[if list == "groups" { "groups_total" } else { "total" }].as_u64().unwrap_or(0) as usize;
    let without: Vec<String> = found["without_parameter"].as_object().into_iter().flatten().map(|(name, n)| format!("'{name}': {n}")).collect();
    let mut reply = Reply::new(found);
    if !without.is_empty() {
        reply.missing(format!("Elements left out because they have no such parameter: {}", without.join(", ")));
    }
    if total == 0 {
        reply.next("Nothing was found. revit_read with document alone shows which categories, levels and types there are");
    }
    let path = if list == "groups" { "/groups" } else { "/elements" };
    reply.paged = Some(Paged { path, skipped: offset, total });
    reply
}

/// Rows of a schedule as Revit shows them, its headings first.
fn schedule_reply(table: Value, offset: usize) -> Reply {
    let mut reply = Reply::new(table);
    reply.next("This is the text of the cells as in Revit. find with the field params gives exact values with units");
    drawing::page(&mut reply, "rows", offset);
    reply
}

fn walls_reply(mut model: Value, offset: usize) -> Reply {
    let mut unknown = Vec::new();
    nulls(&model["walls"], "", "", &mut unknown);
    let total = model["walls"].as_array().map_or(0, Vec::len);
    if !model.is_object() {
        model = json!({ "result": model });
    }
    let skipped = model["skipped"].as_array().map_or(0, Vec::len);
    let not_found: Vec<&str> = model["not_found"].as_array().into_iter().flatten().filter_map(Value::as_str).collect();
    let not_found = not_found.join(", ");
    let mut reply = Reply::new(model);
    reply.missing = unknown_values(&unknown, |what, ids, field| format!("{what} ({field}): {}", few(ids)));
    if skipped > 0 {
        reply.missing(format!("Elements that were not read: {skipped}, the reasons are in skipped"));
    }
    if !not_found.is_empty() {
        reply.missing(format!("Not in the model: {not_found}"));
    }
    if total == 0 {
        reply.next("There are no walls in the reply. They are built with commands from revit_commands");
    } else {
        reply.next("revit_view shows what it looks like");
    }
    drawing::page(&mut reply, "walls", offset);
    reply
}

pub async fn commands(archi: &Archi, mut args: Args) -> Result<Reply, Refusal> {
    let query = args.text("query")?;
    let group = args.text("group")?;
    let limit = args.whole("limit", 1, 20)?.unwrap_or(5) as usize;
    // The list is the same in every Revit, so any that is free will do.
    let revits = match archi.revit.pick(args.revit()?) {
        Err(Error::Several(list)) => list,
        one => vec![one?],
    };
    let mut last = Err(Error::NotRunning.into());
    for revit in &revits {
        let pending = Pending::Commands { query: query.clone(), group: group.clone(), limit };
        last = match ask(archi, revit, "commands", json!({}), pending).await {
            Ok(Ok(result)) => return commands_reply(&result, query.as_deref(), group.as_deref(), limit),
            Ok(Err(job)) => Ok(job),
            Err(refused) => Err(refused),
        };
    }
    last
}

fn commands_reply(result: &Value, query: Option<&str>, group: Option<&str>, limit: usize) -> Result<Reply, Refusal> {
    let Some(all) = result.as_array() else {
        return Err(Refusal::new("bad_reply", "The add-in sent no list of commands"));
    };
    let groups = catalog::grouped(catalog::entries(all), |e| e.command["group"].as_str().unwrap_or_default());
    let chosen = group.map(|name| catalog::group(&groups, name)).transpose()?;
    let whole = |list: &[&Value]| {
        let mut reply = Reply::new(json!({"commands": list.iter().map(|c| json!({"name": c["name"], "group": c["group"], "title": c["title"], "args": c["args"]})).collect::<Vec<_>>()}));
        reply.next("Give name and args to revit_run, with mode=trial first");
        reply.next("A field that is not in required may be left out: it will be as usual in Revit or as the field says. In the commands .change name only what changes");
        reply
    };
    let lines = |list: &[Entry]| -> Value { list.iter().map(line).collect() };
    let Some(query) = query else {
        let mut reply = match chosen {
            Some(group) => Reply::new(json!({"group": group.0, "commands": lines(&group.1)})),
            None => {
                let mut reply = Reply::new(json!({"groups": groups.iter().map(names).collect::<Vec<_>>(), "total": all.len()}));
                reply.next("Every name in pairs is two commands: wall is wall.create (build) and wall.change (change)");
                reply.next("A call with group shows what the commands of a group do");
                reply
            }
        };
        reply.next(DETAILS);
        return Ok(reply);
    };
    let named = catalog::named(all, query);
    if !named.is_empty() {
        return Ok(whole(&named));
    }
    let catalogue = Catalogue::new(all);
    let Found { mut entries, unknown } = catalogue.find(query);
    entries.retain(|e| chosen.is_none_or(|g| e.command["group"] == g.0));
    if let [Entry { command, twin: None }] = entries[..] {
        return Ok(whole(&[command]));
    }
    let mut reply = Reply::new(json!({"commands": lines(&entries[..entries.len().min(limit)]), "matches": entries.len()}));
    if entries.is_empty() {
        reply.missing(format!("There is no command for '{query}'"));
        reply.next(format!("Look at the groups with a call without query: {}", groups.iter().map(|g| g.0).collect::<Vec<_>>().join(", ")));
    } else {
        if !unknown.is_empty() {
            reply.missing(format!("No command knows these words: {}. Shown are the nearest by the others", unknown.join(", ")));
        }
        reply.next(DETAILS);
    }
    reply.next("If none fits, code.run: your own C# code for Revit");
    Ok(reply)
}

const DETAILS: &str = "A call with query = the name of a command shows its fields; several names go through commas";

/// One line about a command, or about the two that make and change the same thing.
fn line(entry: &Entry) -> Value {
    let mut out = json!({"name": entry.command["name"]});
    if let Some(twin) = entry.twin {
        out["also"] = twin["name"].clone();
    }
    out["title"] = entry.command["title"].clone();
    out
}

/// The names of a group. Most of them come in pairs, so what is common to a pair is not repeated.
fn names((group, entries): &(&str, Vec<Entry>)) -> Value {
    let (pairs, alone): (Vec<&Entry>, Vec<&Entry>) = entries.iter().partition(|e| e.twin.is_some());
    let mut out = json!({"group": group});
    if !pairs.is_empty() {
        out["pairs"] = pairs.iter().filter_map(|e| e.command["name"].as_str()?.strip_suffix(".create")).collect();
    }
    if !alone.is_empty() {
        out["commands"] = alone.iter().map(|e| e.command["name"].clone()).collect();
    }
    out
}

pub async fn run(archi: &Archi, mut args: Args) -> Result<Reply, Refusal> {
    let document = args.required_text("document")?;
    let title = args.required_text("title")?;
    let mode = args.required_text("mode")?;
    if mode != "trial" && mode != "apply" {
        return Err(Refusal::at("Field 'mode': only trial (try) or apply (keep)", "mode"));
    }
    let phase = args.text("phase")?;
    let mut commands = args.take("commands").filter(|list| list.as_array().is_some_and(|a| !a.is_empty())).ok_or_else(|| Refusal::at("Field 'commands': a list of commands {name, args} that is not empty is needed", "commands"))?;
    lengths::to_mm(&mut commands);
    let revit = chosen(archi, args.revit()?, Some(&document)).await?;
    let mut fields = json!({"document": document, "title": title, "mode": mode, "commands": commands});
    if let Some(phase) = phase {
        fields["phase"] = json!(phase);
    }
    match ask(archi, &revit, "run", fields, Pending::Run { apply: mode == "apply" }).await? {
        Ok(result) => Ok(run_reply(result)),
        Err(job) => Ok(job),
    }
}

fn run_reply(mut result: Value) -> Reply {
    let applied = result["applied"] == true;
    let undo = result["undo"].as_str().map(str::to_owned);
    let warnings: Vec<String> = result["warnings"].as_array().into_iter().flatten().filter_map(Value::as_str).map(str::to_owned).collect();
    let lost: Vec<String> = result["files_failed"].as_array().into_iter().flatten().map(|f| f["message"].as_str().unwrap_or("no reason given").to_owned()).collect();
    let elements = result["elements"].as_array().map(Vec::as_slice).unwrap_or_default();
    let count = |key: &str| elements.iter().filter(|e| e[key] == true).count();
    let (already, removed) = (count("already"), count("removed"));
    let also = elements.iter().any(|e| e["also"].is_array());
    // Checks tell about the model and have nothing to be applied.
    let told = !elements.is_empty() && elements.iter().all(|e| e["result"].is_object());
    let checked = result.to_string().len() > crate::reply::LIMIT / 2;
    if checked {
        // Every value of a successful run matched, so a long list of them can be replaced by their number.
        for element in result["elements"].as_array_mut().into_iter().flatten() {
            if let Some(n) = element["measured"].as_array().map(Vec::len) {
                element["measured"] = json!(format!("all values match: {n}"));
            }
        }
    }
    let mut reply = Reply::new(result);
    if !lost.is_empty() {
        reply.missing(format!("The changes are in the model, but these files failed: {}", lost.join("; ")));
        reply.next("Correct the cause and repeat only the commands of these files");
    }
    for warning in warnings.iter().take(5) {
        let mut warning = warning.clone();
        shorten(&mut warning, 300);
        reply.next(format!("A warning of Revit, look into it: {warning}"));
    }
    if already > 0 {
        reply.next(format!("Was in the model already and was not changed: {already}"));
    }
    if also || removed > 0 {
        reply.next("The change touched other elements: check also and show them to the user");
    }
    if applied {
        reply.next("Look at the result: revit_view");
        if let Some(undo) = undo {
            reply.next(format!("One Undo in Revit takes it back ({undo}). The file is not saved to disk"));
        }
    } else if !told {
        reply.missing("The model was not changed: this was a trial run");
        reply.next("If all is right, repeat the same commands with mode=apply");
    }
    reply
}

pub async fn view(archi: &Archi, mut args: Args) -> Result<Reply, Refusal> {
    let (path, document) = (picture_file(&archi.out), args.required_text("document")?);
    let mut fields = json!({ "document": document, "path": path.display().to_string() });
    if let Some(view) = args.text("view")? {
        if args.take("from").or(args.take("box_mm")).is_some() {
            return Err(Refusal::at("A view of the file is taken as it is: with view the fields from and box_mm are not needed", "view"));
        }
        fields["view"] = json!(view);
    }
    for name in ["from", "box_mm"] {
        if let Some(v) = args.take(name) {
            fields[name] = v;
        }
    }
    let mut width = args.whole("width_px", 400, 4000)?.unwrap_or(WIDTH);
    let revit = chosen(archi, args.revit()?, Some(&document)).await?;
    loop {
        fields["width_px"] = json!(width);
        let result = match ask(archi, &revit, "view", fields.clone(), Pending::View).await? {
            Ok(result) => result,
            Err(job) => return Ok(job),
        };
        let too_big = std::fs::metadata(&path).is_ok_and(|m| m.len() > PICTURE_BYTES);
        if !too_big || width <= 400 {
            return picture_reply(&result);
        }
        width = (width * 7 / 10).max(400);
    }
}

fn picture_reply(result: &Value) -> Result<Reply, Refusal> {
    let path = result["path"].as_str().ok_or_else(|| Refusal::new("bad_reply", "The add-in did not name the file of the picture"))?;
    let png = std::fs::read(path).map_err(|e| Refusal::new("no_picture", format!("The picture cannot be read: {e}")))?;
    if !png.starts_with(b"\x89PNG") {
        return Err(Refusal::new("no_picture", "The file of the picture is not a PNG"));
    }
    let of = if result["view"].is_string() { "view" } else { "from" };
    let mut reply = Reply::new(json!({ "path": path, of: result[of], "bytes": png.len() }));
    reply.next("A picture does not replace measuring: take sizes from revit_read");
    reply.image = Some(png);
    Ok(reply)
}
