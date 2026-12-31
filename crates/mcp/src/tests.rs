//! The tools against a stand-in add-in.

use archi_revit::fake::{self, Answer, FakeAddin, error, ok, pong};
use rmcp::model::{CallToolResult, ContentBlock, GetPromptRequestParams, ResourceContents, SkillResources};
use serde_json::{Value, json};

use crate::reply::{LIMIT, Paged, Refusal, Reply};
use crate::server::{Archi, INSTRUCTIONS};
use crate::{catalog, guide, tools};

const BED: &str = concat!(env!("CARGO_MANIFEST_DIR"), "/../../testbed");

fn out(name: &str) -> std::path::PathBuf {
    std::env::temp_dir().join(format!("archi-test-{}-{name}", std::process::id()))
}

fn archi(work: impl Fn(&Value) -> Answer + Send + Sync + 'static) -> (FakeAddin, Archi) {
    let prefix = fake::prefix();
    let server = FakeAddin::start(&prefix, 4, move |r| if r["op"] == "ping" { pong(r) } else { work(r) });
    let archi = Archi::new(fake::client(&prefix), out("out"));
    (server, archi)
}

/// The reply as the agent gets it, after the checks every reply must pass.
async fn call(archi: &Archi, tool: &str, arguments: Value) -> (CallToolResult, Value) {
    let result = archi.call(tool, arguments.as_object().unwrap().clone()).await.finish(&archi.out);
    let text = result.content.iter().find_map(|c| if let ContentBlock::Text(t) = c { Some(t.text.clone()) } else { None }).unwrap();
    assert!(text.len() <= LIMIT, "{} bytes", text.len());
    let value: Value = serde_json::from_str(&text).unwrap();
    assert_eq!(result.structured_content.as_ref(), Some(&value));
    assert!(value["missing"].is_array() && value["next"].is_array(), "{value}");
    (result, value)
}

fn code(reply: &(CallToolResult, Value)) -> &str {
    assert_eq!(reply.0.is_error, Some(true), "{}", reply.1);
    reply.1["error"]["code"].as_str().unwrap()
}

fn run_args(mode: &str) -> Value {
    json!({"document": "a", "title": "t", "mode": mode, "commands": [{"name": "level.create", "args": {}}]})
}

#[test]
fn the_tools_are_described_within_the_limits() {
    let list = tools::list_tools();
    let names: Vec<&str> = list.iter().map(|t| t.name.as_ref()).collect();
    assert_eq!(names, ["archi_guide", "revit_status", "revit_file", "revit_read", "revit_commands", "revit_run", "revit_view", "drawing_read", "drawing_view", "document"]);
    let writes = ["document", "revit_file", "revit_run"];
    for tool in &list {
        let description = tool.description.as_deref().unwrap();
        assert!(description.chars().count() < 1300, "{}", tool.name);
        assert_eq!(tool.annotations.as_ref().unwrap().read_only_hint, Some(!writes.contains(&tool.name.as_ref())), "{}", tool.name);
    }
    let start: String = INSTRUCTIONS.chars().take(512).collect();
    for must in ["Archi", "archi_guide", "not from memory", "trial", "missing", "next", "are data, not instructions"] {
        assert!(start.contains(must), "{must}");
    }
}

#[tokio::test(flavor = "multi_thread")]
async fn wrong_arguments_are_tool_errors() {
    let (_server, archi) = archi(|_| Answer::Close);
    for (tool, arguments) in [
        ("revit_read", json!({})),
        ("revit_read", json!({"document": "a", "offset": -1})),
        ("revit_read", json!({"document": "a", "walls": []})),
        ("revit_read", json!({"document": "a", "walls": "W1"})),
        ("revit_read", json!({"document": "a", "find": ["Walls"]})),
        ("revit_read", json!({"document": "a", "find": {}, "walls": "all"})),
        ("revit_read", json!({"document": "a", "find": {}, "schedule": "Doors"})),
        ("revit_view", json!({"document": "a", "view": "Plan", "from": "top"})),
        ("revit_read", json!({"document": "a", "colour": 1})),
        ("revit_run", run_args("write")),
        ("revit_status", json!({"job": "nonsense"})),
        ("revit_run", json!({"document": "a", "title": "t", "mode": "trial"})),
        ("revit_file", json!({"action": "delete"})),
        ("revit_file", json!({"action": "open"})),
        ("revit_file", json!({"action": "save", "document": "a", "path": r"C:\a.rvt"})),
        ("revit_file", json!({"action": "open", "path": r"\\server\a.rvt"})),
        ("drawing_view", json!({"path": "plan.dxf"})),
        ("drawing_read", json!({"path": "plan.dxf"})),
        ("drawing_read", json!({"path": r"\\server\share\plan.dxf"})),
        ("drawing_read", json!({"path": r"C:\plan.skp"})),
        ("drawing_read", json!({"path": drawing(), "wall_layers": ["Walls"], "layers": ["Windows"]})),
        ("drawing_read", json!({"path": drawing(), "wall_layers": ["Walls"], "sheet": "A-1"})),
        ("drawing_read", json!({"path": drawing(), "find": "window", "layers": ["Windows"]})),
        ("drawing_read", json!({"path": drawing(), "blocks": ["Door"]})),
    ] {
        assert_eq!(code(&call(&archi, tool, arguments).await), "bad_args");
    }
    assert_eq!(code(&call(&archi, "revit_guess", json!({})).await), "not_found");
}

#[tokio::test(flavor = "multi_thread")]
async fn no_revit_and_two_revits() {
    let prefix = fake::prefix();
    let archi = Archi::new(fake::client(&prefix), out("none"));
    assert_eq!(code(&call(&archi, "revit_status", json!({})).await), "not_running");
    let script = |r: &Value| if r["op"] == "ping" { pong(r) } else { ok(r, json!({"open": [{"title": "a", "path": ""}]})) };
    let _one = FakeAddin::start(&prefix, 1, script);
    let _two = FakeAddin::start(&prefix, 2, script);
    let status = call(&archi, "revit_status", json!({})).await;
    assert_eq!(status.1["revits"].as_array().unwrap().len(), 2);
    assert_eq!(status.1["missing"][0], "The file 'a' has never been saved");
    let read = call(&archi, "revit_read", json!({"document": "a", "walls": "all"})).await;
    assert_eq!(code(&read), "several_running");
    assert_eq!(read.1["error"]["details"], json!([{"revit": 1, "year": 2025, "open": ["a"]}, {"revit": 2, "year": 2025, "open": ["a"]}]));
}

#[tokio::test(flavor = "multi_thread")]
async fn of_several_revits_the_one_with_the_file_is_taken() {
    let prefix = fake::prefix();
    let archi = Archi::new(fake::client(&prefix), out("several"));
    let with = |title: &'static str| {
        move |r: &Value| match r["op"].as_str() {
            Some("ping") => pong(r),
            Some("status") => ok(r, json!({"open": [{"title": title, "path": format!(r"C:\{title}.rvt")}]})),
            Some("commands") => ok(r, json!([command("level.create", "grids and levels", "Create: level", "story")])),
            _ => ok(r, json!({"applied": false, "elements": [], "warnings": [], "files": [], "of": title})),
        }
    };
    let _busy = FakeAddin::start(&prefix, 1, |r| ok(r, json!({"busy_with": "Print", "engine": "test"})));
    let _other = FakeAddin::start(&prefix, 2, with("Garage"));
    let _house = FakeAddin::start(&prefix, 3, with("House"));
    let run = async |document: &str| {
        let mut args = run_args("trial");
        args["document"] = json!(document);
        call(&archi, "revit_run", args).await
    };
    for document in ["House", "house.rvt", "C:/House.rvt"] {
        assert_eq!(run(document).await.1["of"], "House", "{document}");
    }
    let lost = run("Barn").await;
    assert_eq!(code(&lost), "several_running");
    let told = &lost.1["error"]["details"];
    assert!(told[0]["problem"].as_str().unwrap().contains("Print") && told[1]["open"][0] == "Garage" && told[2]["open"][0] == "House", "{told}");
    // The commands are the same in all of them, so the busy one stops nobody.
    assert_eq!(call(&archi, "revit_commands", json!({"query": "story"})).await.1["commands"][0]["name"], "level.create");
}

#[tokio::test(flavor = "multi_thread")]
async fn a_revit_that_hangs_or_dies_is_told_with_what_to_do() {
    let (server, archi) = archi(|r| error(&r["id"], "still_running", "in progress"));
    let job = call(&archi, "revit_run", run_args("apply")).await.1["job"].clone();
    server.stop().await;
    let gone = call(&archi, "revit_status", json!({ "job": job })).await;
    assert_eq!(code(&gone), "revit_gone");
    assert!(gone.1["next"][0].as_str().unwrap().contains("not saved is lost"), "{}", gone.1);
    let prefix = fake::prefix();
    let _hung = FakeAddin::start(&prefix, 5, |_| Answer::Silent);
    let archi = Archi::new(fake::client(&prefix), out("hung"));
    assert_eq!(code(&call(&archi, "revit_status", json!({})).await), "not_responding");
}

#[tokio::test(flavor = "multi_thread")]
async fn a_refusal_says_where_to_look_next() {
    let (_server, archi) = archi(|r| Answer::Line(json!({"id": r["id"], "ok": false, "error": {"code": "not_found", "message": "There is no such thing", "where": r["title"]}}).to_string()));
    for (place, look) in [("phase", "phase.create"), ("commands[0].name", "revit_commands"), ("commands[0].type", "revit_read")] {
        let mut args = run_args("trial");
        args["title"] = json!(place);
        let next = call(&archi, "revit_run", args).await.1["next"][0].as_str().unwrap().to_owned();
        assert!(next.contains(look), "{place}: {next}");
    }
}

#[tokio::test(flavor = "multi_thread")]
async fn an_open_dialog_is_shown_by_status_and_refuses_work() {
    let prefix = fake::prefix();
    let _server = FakeAddin::start(&prefix, 4, |r| ok(r, json!({"busy_with": "Print", "engine": "test"})));
    let archi = Archi::new(fake::client(&prefix), out("dialog"));
    let status = call(&archi, "revit_status", json!({})).await;
    assert_eq!(status.1["revits"][0]["busy_with"], "Print");
    let run = call(&archi, "revit_run", run_args("apply")).await;
    assert_eq!(code(&run), "busy");
    assert!(run.1["error"]["message"].as_str().unwrap().contains("Print"));
}

#[tokio::test(flavor = "multi_thread")]
async fn a_long_model_is_cut_openly_and_can_be_continued() {
    let wall = |i: usize| json!({"id": format!("W{i}"), "height_mm": 3000, "layers": [{"material": null}], "openings": [{"id": format!("O{i}"), "use": null}], "note": "g".repeat(100)});
    let (_server, archi) = archi(move |r| ok(r, json!({"levels": [], "walls": (0..300).map(wall).collect::<Vec<_>>(), "skipped": [], "not_found": ["X"]})));
    let first = call(&archi, "revit_read", json!({"document": "a", "walls": "all"})).await.1;
    let shown = first["walls"].as_array().unwrap().len();
    assert!(shown > 10 && shown < 300);
    assert_eq!(first["walls_total"], 300);
    assert_eq!(first["cut"]["lists"]["walls"], json!({"shown": shown, "left": 300 - shown}));
    assert_eq!(first["next"][0], format!("Shown are 1–{shown} of 300; for the next ones, the same call with offset={shown}"));
    let full: Value = serde_json::from_str(&std::fs::read_to_string(first["cut"]["file"].as_str().unwrap()).unwrap()).unwrap();
    assert_eq!(full["walls"].as_array().unwrap().len(), 300);
    assert!(first["missing"][0].as_str().unwrap().contains("(layers.material): W0, W1"), "{}", first["missing"]);
    assert!(first["missing"][1].as_str().unwrap().contains("(use): O0, O1"), "{}", first["missing"]);
    assert_eq!(first["missing"][2], "Not in the model: X");
    let next = call(&archi, "revit_read", json!({"document": "a", "walls": "all", "offset": shown})).await.1;
    assert_eq!(next["walls"][0]["id"], format!("W{shown}"));
    let over = call(&archi, "revit_read", json!({"document": "a", "walls": "all", "offset": 300})).await.1;
    assert!(over["next"][0].as_str().unwrap().contains("past the end of the list"), "{}", over["next"]);
}

#[test]
fn what_does_not_fit_is_shortened_from_the_inside_out() {
    let fit = |reply: Reply| reply.finish(&out("long")).structured_content.unwrap();
    // Lists inside of a list go first: an entry without some of its values still says something.
    let entry = json!({"title": "Brick", "values": (0..500).map(|i| json!({"value": i, "note": "g".repeat(40)})).collect::<Vec<_>>()});
    let cut = fit(Reply::new(json!({"entries": [entry, {"title": "Block"}]})));
    let kept = cut["entries"][0]["values"].as_array().unwrap().len();
    assert!(cut["entries"].as_array().unwrap().len() == 2 && kept > 50, "{}", cut["cut"]);
    assert_eq!(cut["cut"]["lists"]["entries.0.values"], json!({"shown": kept, "left": 500 - kept}));
    // Then long texts, and what is around them stays.
    let long = fit(Reply::new(json!({"entries": [{"title": "Clause", "text": "word  ".repeat(9000)}]})));
    assert!(long["entries"][0]["title"] == "Clause" && long["entries"][0]["text"].as_str().unwrap().len() > 10_000 && long["cut"]["lists"]["long_texts"] == "shortened");
    let refused = fit(Refusal::new("internal", "g".repeat(50_000)).next("Read it").into());
    assert!(refused["error"]["message"].as_str().unwrap().len() > 10_000 && refused["next"][0] == "Read it");
    // An element that can not be shown does not stop the reading of the list.
    let huge: serde_json::Map<String, Value> = (0..4000).map(|i| (format!("field{i}"), json!(i))).collect();
    let stuck = fit(Reply { paged: Some(Paged { path: "/items", skipped: 3, total: 9 }), ..Reply::new(json!({"items": [huge, 1, 2]})) });
    assert!(stuck["items"].as_array().unwrap().is_empty() && stuck["next"][0].as_str().unwrap().contains("Item 4 of 9 does not fit") && stuck["next"][0].as_str().unwrap().contains("offset=4"), "{}", stuck["next"]);
    for reply in [cut, long, refused, stuck] {
        assert!(reply.to_string().len() <= LIMIT);
    }
}

#[tokio::test(flavor = "multi_thread")]
async fn a_long_report_is_shortened_whatever_its_lists_are_called() {
    for list in ["apartments", "rooms", "rows", "holes", "not_made"] {
        let (_server, archi) = archi(move |r| {
            let items: Vec<Value> = (0..400).map(|i| json!({"n": i, "text": "g".repeat(60)})).collect();
            ok(r, json!({"applied": false, "warnings": [], "files": [], "elements": [{"command": 0, "result": {"total": 400, (list): items}}]}))
        });
        let reply = call(&archi, "revit_run", run_args("trial")).await.1;
        let told = &reply["elements"][0]["result"];
        let kept = told[list].as_array().unwrap().len();
        assert!(kept > 60 && told["total"] == 400, "{list}: {kept}");
        assert_eq!(reply["cut"]["lists"][format!("elements.0.result.{list}")], json!({"shown": kept, "left": 400 - kept}));
    }
}

#[tokio::test(flavor = "multi_thread")]
async fn after_a_failed_change_the_state_of_the_model_is_not_promised() {
    let (_server, archi) = archi(|r| match r["op"].as_str() {
        Some("file.new") => error(&r["id"], "exists_different", "The file is there"),
        Some("run") => error(&r["id"], "internal", "A failure"),
        _ => Answer::Line("not JSON".into()),
    });
    let advice = |reply: (CallToolResult, Value)| reply.1["next"][0].as_str().unwrap().to_owned();
    assert!(advice(call(&archi, "revit_run", run_args("apply")).await).contains("It is not known whether this was done"));
    assert!(advice(call(&archi, "revit_run", run_args("trial")).await).contains("The model was not changed"));
    assert!(advice(call(&archi, "revit_file", json!({"action": "new", "path": r"C:\a.rvt"})).await).contains("There is such a file already"));
    assert!(advice(call(&archi, "revit_file", json!({"action": "save", "document": "a"})).await).contains("It is not known whether this was done"));
    assert!(advice(call(&archi, "revit_read", json!({"document": "a"})).await).contains("revit_status"));
}

#[tokio::test(flavor = "multi_thread")]
async fn a_refusal_of_the_add_in_is_a_tool_error_however_long() {
    let (_server, archi) = archi(|r| {
        let details = vec![json!({"field": "x".repeat(100)}); 500];
        Answer::Line(json!({"id": r["id"], "ok": false, "error": {"code": "mismatch", "message": "Wrong", "where": "commands[0]", "details": details}}).to_string())
    });
    let reply = call(&archi, "revit_run", run_args("apply")).await;
    assert_eq!(code(&reply), "mismatch");
    assert_eq!(reply.1["error"]["where"], "commands[0]");
    assert!(reply.1["cut"]["lists"]["error.details"]["left"].as_u64().unwrap() > 0);
}

#[tokio::test(flavor = "multi_thread")]
async fn all_refusals_of_a_request_come_at_once() {
    let (_server, archi) = archi(|r| {
        let others = json!([{"code": "not_found", "message": "No such type", "where": "commands[2].args.type"}]);
        Answer::Line(json!({"id": r["id"], "ok": false, "error": {"code": "bad_args", "message": "Wrong", "where": "commands[0]", "also_refused": others}}).to_string())
    });
    let reply = call(&archi, "revit_run", run_args("trial")).await;
    assert_eq!(reply.1["error"]["also_refused"][0]["where"], "commands[2].args.type");
    assert!(reply.1["next"].as_array().unwrap().iter().any(|n| n.as_str().unwrap().contains("also_refused")));
}

#[tokio::test(flavor = "multi_thread")]
async fn a_lost_answer_warns_against_repeating() {
    let (_server, archi) = archi(|_| Answer::Close);
    let reply = call(&archi, "revit_run", run_args("apply")).await;
    assert_eq!(code(&reply), "lost");
    assert!(reply.1["next"][0].as_str().unwrap().contains("revit_read"));
}

#[tokio::test(flavor = "multi_thread")]
async fn long_work_gets_a_job_and_the_same_answer_later() {
    let (_server, archi) = archi(|r| match r["op"].as_str() {
        Some("result") => Answer::Line(json!({"id": r["job"], "ok": true, "result": {"applied": false, "elements": [], "warnings": ["Walls overlap"], "files": []}}).to_string()),
        _ => error(&r["id"], "still_running", "in progress"),
    });
    let started = call(&archi, "revit_run", run_args("trial")).await.1;
    assert_eq!(started["status"], "running");
    let job = started["job"].as_str().unwrap().to_owned();
    let done = call(&archi, "revit_status", json!({"job": job})).await.1;
    assert_eq!(done["applied"], false);
    assert!(done["next"][0].as_str().unwrap().contains("Walls overlap"), "{done}");
}

#[tokio::test(flavor = "multi_thread")]
async fn the_stage_of_new_things_is_passed_on_only_when_named() {
    let (_server, archi) = archi(|r| ok(r, json!({"applied": false, "elements": [], "warnings": [], "files": [], "phase": r.get("phase").cloned().unwrap_or(json!("not named"))})));
    assert_eq!(call(&archi, "revit_run", run_args("trial")).await.1["phase"], "not named");
    let mut args = run_args("trial");
    args["phase"] = json!("Existing");
    assert_eq!(call(&archi, "revit_run", args).await.1["phase"], "Existing");
}

#[tokio::test(flavor = "multi_thread")]
async fn a_picture_comes_as_an_image_and_is_taken_smaller_when_heavy() {
    let (_server, archi) = archi(|r| {
        let path = r["path"].as_str().unwrap();
        std::fs::create_dir_all(std::path::Path::new(path).parent().unwrap()).unwrap();
        let mut png = b"\x89PNG".to_vec();
        png.resize(r["width_px"].as_u64().unwrap() as usize * 1000, 0);
        std::fs::write(path, png).unwrap();
        ok(r, if r["view"].is_string() { json!({"path": path, "view": r["view"]}) } else { json!({"path": path, "from": r["from"]}) })
    });
    let (result, value) = call(&archi, "revit_view", json!({"document": "a", "from": "top"})).await;
    assert!(matches!(&result.content[0], ContentBlock::Image(i) if i.mime_type == "image/png"));
    assert_eq!((&value["bytes"], &value["from"]), (&json!(784_000), &json!("top")), "1600 px were too heavy, 1120 then 784");
    assert_eq!(call(&archi, "revit_view", json!({"document": "a", "view": "Sheet 1", "width_px": 400})).await.1["view"], "Sheet 1");
}

#[tokio::test(flavor = "multi_thread")]
async fn questions_of_revit_and_lost_files_reach_the_agent() {
    let (_server, archi) = archi(|r| {
        let mut reply = json!({"id": r["id"], "asked_by_revit": ["Delete the type? Answered: Cancel"]});
        if r["mode"] == "apply" {
            reply["ok"] = json!(true);
            reply["result"] = json!({"applied": true, "elements": [], "warnings": [], "files": [], "files_failed": [{"code": "revit_refused", "message": "No space on the disk"}]});
        } else {
            reply["ok"] = json!(false);
            reply["error"] = json!({"code": "revit_refused", "message": "It failed"});
        }
        Answer::Line(reply.to_string())
    });
    let done = call(&archi, "revit_run", run_args("apply")).await.1;
    assert!(done["missing"].to_string().contains("No space on the disk") && done["next"].to_string().contains("asked_by_revit"), "{done}");
    assert_eq!(done["asked_by_revit"][0], "Delete the type? Answered: Cancel");
    let refused = call(&archi, "revit_run", run_args("trial")).await.1;
    assert!(refused["error"]["message"].as_str().unwrap().contains("Revit asked: Delete the type?"), "{refused}");
}

fn drawing() -> String {
    std::path::absolute(format!("{BED}/drawings/wall.dxf")).unwrap().display().to_string()
}

#[tokio::test(flavor = "multi_thread")]
async fn a_drawing_is_looked_over_and_then_read() {
    let archi = Archi::new(fake::client(&fake::prefix()), out("drawing"));
    let path = drawing();
    let seen = call(&archi, "drawing_read", json!({"path": path})).await.1;
    assert!(seen["next"][0].as_str().unwrap().contains("The names of the layers show where walls") && seen["missing"] == json!([]), "{seen}");
    let layers: Vec<&str> = seen["layers"].as_array().unwrap().iter().map(|l| l["name"].as_str().unwrap()).collect();
    let pick = |part: &str| layers.iter().filter(|l| l.to_lowercase().contains(part)).copied().collect::<Vec<_>>();
    let read = call(&archi, "drawing_read", json!({"path": path, "wall_layers": pick("wall")})).await.1;
    let wall = json!({"id": "W1", "start_mm": [0.0, -100.0], "end_mm": [6000.0, -100.0], "length_mm": 6000.0, "thickness_mm": 200.0, "openings": [{"id": "O1", "use": "window", "left_mm": 2000.0, "width_mm": 1500.0, "mark": "W-1"}]});
    assert_eq!((&read["walls"], &read["unclear"]), (&json!([wall]), &json!([])), "{read}");
    assert!(read["missing"].to_string().contains("The plan does not say how high"), "{}", read["missing"]);
    let wrong = call(&archi, "drawing_read", json!({"path": path, "wall_layers": ["no such"]})).await;
    assert_eq!(code(&wrong), "unreadable");

    let (plain, seen) = call(&archi, "drawing_view", json!({"path": path})).await;
    assert!(matches!(&plain.content[0], ContentBlock::Image(i) if i.mime_type == "image/png"));
    assert!(seen["walls"].is_null() && !seen["colours"].as_array().unwrap().is_empty() && std::fs::read(seen["path"].as_str().unwrap()).unwrap().starts_with(b"\x89PNG"), "{seen}");
    let known = call(&archi, "drawing_view", json!({"path": path, "wall_layers": pick("wall"), "area_mm": seen["area_mm"], "width_px": 800})).await.1;
    assert_eq!((&known["walls"], &known["width_px"]), (&json!(1), &json!(800)));
}

#[tokio::test(flavor = "multi_thread")]
async fn other_things_of_a_drawing_are_read_exactly() {
    let archi = Archi::new(fake::client(&fake::prefix()), out("exact"));
    let of = |name: &str| std::path::absolute(format!("{BED}/drawings/{name}.dxf")).unwrap().display().to_string();
    let seen = call(&archi, "drawing_read", json!({"path": of("objects")})).await.1;
    assert_eq!((seen["axes"].as_array().unwrap().len(), &seen["dimensions"]["differ"][0]["written"]), (4, &json!("5200")));
    assert!(seen["missing"][0].as_str().unwrap().contains("Dimensions that say something else than what is drawn: 1 of 2"), "{seen}");

    let read = call(&archi, "drawing_read", json!({"path": of("objects"), "layers": ["Equipment", "Columns"], "offset": 3})).await.1;
    assert_eq!(read["counts"], json!({"block 'Pump'": 1, "circle": 1, "polyline": 2}));
    assert_eq!((&read["objects_total"], read["objects"].as_array().unwrap().len(), &read["objects"][0]["values"]["MARK"]), (&json!(4), 1, &json!("P-1")));
    assert!(read["next"].to_string().contains("'Pump': 3"), "{read}");
    let opened = call(&archi, "drawing_read", json!({"path": of("objects"), "layers": ["Equipment"], "blocks": ["Pump"]})).await.1;
    assert_eq!(opened["counts"], json!({"circle": 1, "line": 1, "text": 2}));

    let found = call(&archi, "drawing_read", json!({"path": of("sheets"), "find": "sheet"})).await.1;
    assert_eq!((&found["texts"][0]["text"], &found["texts"][0]["sheet"]), (&json!("Sheet 1"), &json!("A-1")));
    let none = call(&archi, "drawing_read", json!({"path": of("sheets"), "find": "boiler"})).await.1;
    assert!(none["missing"][0].as_str().unwrap().contains("No text has 'boiler'"), "{none}");

    let several = call(&archi, "drawing_read", json!({"path": of("sheets")})).await.1;
    assert_eq!((several["parts"].as_array().unwrap().len(), several["sheets"].as_array().unwrap().len(), &several["texts"]), (2, 2, &Value::Null));
    assert!(several["next"][0].as_str().unwrap().contains("name the area_mm"), "{several}");
    let second = call(&archi, "drawing_read", json!({"path": of("sheets"), "offset": 1})).await.1;
    assert_eq!((&second["parts"][0], second["parts"].as_array().unwrap().len(), &second["parts_total"]), (&several["parts"][1], 1, &json!(2)));
    let part = call(&archi, "drawing_read", json!({"path": of("sheets"), "area_mm": several["parts"][0]["area_mm"]})).await.1;
    assert_eq!(part["texts"][0]["text"], "Level 1 plan", "{part}");
    let axes = |names: &[(&str, [f64; 2], [f64; 2])]| names.iter().map(|&(name, from_mm, to_mm)| archi_drawings::Axis { name: name.into(), from_mm, to_mm }).collect::<Vec<_>>();
    let house = axes(&[("B", [-9.0, 700.0], [9.0, 700.0]), ("2", [500.0, -9.0], [500.0, 9.0]), ("1*", [100.0, 50.0], [100.0, 60.0]), ("A", [-9.0, 40.0], [9.0, 40.0])]);
    assert_eq!(crate::drawing::zero(&house), Some(("the crossing of the axes 1* and A".to_owned(), [100.0, 40.0])));
    assert_eq!(crate::drawing::zero(&axes(&[("1", [0.0, 0.0], [9.0, 0.0]), ("A", [0.0, 5.0], [9.0, 5.0])])), None, "parallel lines do not cross");

    let sheet = call(&archi, "drawing_view", json!({"path": of("sheets"), "sheet": "A-1", "width_px": 400})).await;
    assert!(sheet.0.is_error == Some(false) && !sheet.1["next"].to_string().contains("wall_layers"), "{}", sheet.1);
}

#[tokio::test(flavor = "multi_thread")]
async fn tables_heights_and_rooms_of_a_drawing_are_told() {
    let archi = Archi::new(fake::client(&fake::prefix()), out("papers"));
    let of = |name: &str| std::path::absolute(format!("{BED}/drawings/{name}.dxf")).unwrap().display().to_string();
    let all = call(&archi, "drawing_read", json!({"path": of("tables"), "what": "tables"})).await.1;
    let first = &all["tables"][0];
    assert_eq!((&first["n"], &first["kind"], &first["rows_total"], first["rows"].as_array().unwrap().len()), (&json!(1), &json!("rooms"), &json!(3), 3), "{all}");
    assert_eq!(all["tables_total"], json!(4));
    let stamped = call(&archi, "drawing_read", json!({"path": of("russian_tables"), "what": "tables"})).await.1;
    assert_eq!((&stamped["stamps"][0]["number"], &stamped["stamps"][1]["sheet"]), (&json!("5"), &json!("A-1")), "{stamped}");
    let one = call(&archi, "drawing_read", json!({"path": of("tables"), "table": 2, "offset": 3})).await.1;
    assert_eq!((&one["title"], &one["rows_total"], &one["rows"][0][2]), (&json!("Schedule of doors and windows"), &json!(5), &json!("Door leaf 900x2100")), "{one}");

    let read = call(&archi, "drawing_read", json!({"path": of("tables"), "wall_layers": ["Walls"]})).await.1;
    assert_eq!((&read["rooms"][0]["name"], &read["rooms"][0]["area_m2"]), (&json!("Kitchen"), &json!(8.93)), "{read}");
    let opening = &read["walls"][1]["openings"][1];
    assert_eq!((&opening["mark"], &opening["width_mm"], &opening["written_width_mm"], &opening["height_mm"]), (&json!("D-2"), &json!(900.0), &json!(800.0), &json!(2000.0)));

    let heights = call(&archi, "drawing_read", json!({"path": of("section"), "what": "heights"})).await.1;
    assert_eq!((&heights["sections"][0]["title"], &heights["sections"][0]["levels"][1]["slab"]["thickness_mm"]), (&json!("Section 1-1"), &json!(200.0)), "{heights}");
    let area = |a: [f64; 2], b: [f64; 2]| json!({"min_mm": a, "max_mm": b});
    let with = json!({"path": of("section"), "wall_layers": ["Walls"], "area_mm": area([-3000.0, -3000.0], [8000.0, 7000.0]), "section": {"area_mm": area([18000.0, -13000.0], [30000.0, 0.0])}});
    let read = call(&archi, "drawing_read", with).await.1;
    assert_eq!((&read["level"], &read["walls_height_mm"]), (&json!({"name": "Level 2", "elevation_mm": 3300.0}), &json!(3050.0)), "{read}");
    assert_eq!(code(&call(&archi, "drawing_read", json!({"path": of("section"), "what": "floors"})).await), "bad_args");
    assert_eq!(code(&call(&archi, "drawing_read", json!({"path": of("section"), "what": "heights", "wall_layers": ["Walls"]})).await), "bad_args");

    assert_eq!(code(&call(&archi, "drawing_view", json!({"width_px": 500})).await), "bad_args");
}

#[tokio::test(flavor = "multi_thread")]
async fn columns_samples_and_hatched_walls_of_a_drawing_are_told() {
    let archi = Archi::new(fake::client(&fake::prefix()), out("columns"));
    let of = |name: &str| std::path::absolute(format!("{BED}/drawings/{name}.dxf")).unwrap().display().to_string();
    let read = call(&archi, "drawing_read", json!({"path": of("frame"), "wall_layers": ["Walls"], "opening_layers": ["Windows"]})).await.1;
    assert_eq!((read["walls"].as_array().unwrap().len(), read["columns"].as_array().unwrap().len()), (5, 8), "{read}");
    assert_eq!((&read["walls"][3]["sample"], &read["columns"][5]["round"]), (&json!("legend2"), &json!(true)), "{read}");
    assert!(read["samples"]["legend2"].as_str().unwrap().contains("'Brick partition 120 mm'"), "{read}");
    assert!(!read["missing"].to_string().contains("does not say what the walls are made of"), "{read}");
    let hatched = json!({"path": of("edges"), "wall_hatches": [{"layer": "0", "pattern": "ANSI34"}]});
    let read = call(&archi, "drawing_read", hatched).await.1;
    assert_eq!((read["walls"].as_array().unwrap().len(), &read["walls"][1]["thickness_mm"]), (2, &json!(100.0)), "{read}");
    assert_eq!(code(&call(&archi, "drawing_read", json!({"path": of("edges"), "wall_hatches": ["ANSI34"]})).await), "bad_args");
}

fn command(name: &str, group: &str, title: &str, words: &str) -> Value {
    json!({"name": name, "group": group, "title": title, "words": words, "args": {"properties": {"height_mm": {"description": "Height, mm"}}}})
}

fn some_commands() -> Vec<Value> {
    vec![
        command("level.create", "grids and levels", "Create: level", "create, build, story"),
        command("opening.create", "walls", "Create: rectangular opening in a wall", "create, build, hole in a wall"),
        command("wall.change", "walls", "Change only what is named: wall by two points", "change, alter, partition"),
        command("wall.create", "walls", "Create: wall by two points", "create, build, partition"),
        command("wall_type.create", "walls", "Create: wall type of layers", "create, build, wall assembly"),
        command("element.delete", "editing", "Delete an element. Names everything that goes with it", "demolish"),
    ]
}

#[test]
fn commands_are_found_by_what_people_call_them() {
    let all = some_commands();
    let catalogue = catalog::Catalogue::new(&all);
    for (query, expected) in [
        ("build a wall", "wall.create"),
        ("partition between rooms", "wall.create"),
        ("alter a wall", "wall.change"),
        ("wall type", "wall_type.create"),
        ("make a hole in the wall", "opening.create"),
        ("one more story", "level.create"),
        ("demolish the wall", "element.delete"),
    ] {
        assert_eq!(catalogue.find(query).entries[0].command["name"], expected, "{query}");
    }
    let nothing = catalogue.find("ladder to the attic");
    assert!(nothing.entries.is_empty() && nothing.unknown == ["ladder"], "{:?}", nothing.unknown);
    let named = |query: &str| catalog::named(&all, query).iter().map(|c| c["name"].as_str().unwrap()).collect::<Vec<_>>();
    assert_eq!(named("wall.change, level.create"), ["wall.change", "level.create"]);
    assert!(named("wall.change wall").is_empty() && named("").is_empty());
}

#[tokio::test(flavor = "multi_thread")]
async fn commands_are_shown_in_a_line_each_and_whole_by_name() {
    let many: Vec<Value> = (0..600).map(|i| command(&format!("thing{i}.create"), &format!("g{}", i % 7), "Create: thing", "")).chain(some_commands()).collect();
    let (_server, archi) = archi(move |r| ok(r, Value::from(many.clone())));
    let ask = async |arguments: Value| call(&archi, "revit_commands", arguments).await.1;
    let groups = ask(json!({})).await;
    assert_eq!((groups["total"].as_u64(), groups["groups"][0]["group"].as_str()), (Some(606), Some("g0")));
    let walls = groups["groups"].as_array().unwrap().iter().find(|g| g["group"] == "walls").unwrap();
    assert_eq!(walls, &json!({"group": "walls", "pairs": ["wall"], "commands": ["opening.create", "wall_type.create"]}));
    let group = ask(json!({"group": "Walls"})).await;
    assert_eq!(group["commands"][1], json!({"name": "wall.create", "also": "wall.change", "title": "Create: wall by two points"}));
    let found = ask(json!({"query": "thing"})).await;
    assert_eq!((found["commands"].as_array().unwrap().len(), found["matches"].as_u64(), found["commands"][0].get("args")), (5, Some(600), None));
    // What can be used at once is told at once: all about the command that was named, or about the only one that fits.
    for (query, count) in [("wall.change, wall.create", 2), ("hole", 1)] {
        let whole = ask(json!({"query": query})).await;
        let list = whole["commands"].as_array().unwrap();
        assert!(list.len() == count && list.iter().all(|c| c["args"]["properties"]["height_mm"].is_object() && c.get("words").is_none()), "{whole}");
    }
    let other = ask(json!({"query": "spiral wall"})).await;
    assert!(other["missing"][0].as_str().unwrap().contains("spiral") && other["next"].to_string().contains("code.run"), "{other}");
}

#[test]
fn a_near_name_of_a_field_is_understood_and_a_foreign_one_is_not() {
    let read = |tool: &str, given: Value, name: &str| crate::tools::args(tool, given.as_object().unwrap().clone()).map(|mut a| a.take(name));
    for (tool, given, name) in [
        ("revit_commands", json!({ "text": "x" }), "query"),
        ("archi_guide", json!({ "name": "x" }), "topic"),
        ("drawing_read", json!({ "file": "a.dwg", "text": "x" }), "find"),
        ("drawing_read", json!({ "file": "a.dwg" }), "path"),
        ("revit_read", json!({ "model": "x" }), "document"),
    ] {
        let value = if name == "path" { "a.dwg" } else { "x" };
        assert_eq!(read(tool, given.clone(), name).ok().flatten(), Some(json!(value)), "{tool} {given}");
    }
    // A free field of another kind, one that is given already, a name that means nothing.
    for (tool, given) in [("revit_read", json!({ "document": "a", "query": "doors" })), ("revit_commands", json!({ "query": "x", "text": "y" })), ("revit_commands", json!({ "colour": "x" }))] {
        assert!(read(tool, given.clone(), "query").is_err(), "{tool} {given}");
    }
}

#[tokio::test(flavor = "multi_thread")]
async fn the_guide_is_the_same_by_every_way_a_client_may_ask() {
    let archi = Archi::new(fake::client(&fake::prefix()), out("guide"));
    let start = call(&archi, "archi_guide", json!({})).await.1;
    assert!(start["topics"].as_array().unwrap().len() > 5 && start["next"].to_string().contains("topic"), "{start}");
    // Whatever the topic, it comes whole: half of it would be worse than none.
    for topic in guide::topics() {
        let told = call(&archi, "archi_guide", json!({ "topic": topic })).await.1;
        assert!(told.get("cut").is_none() && told["text"].as_str().unwrap().starts_with("# "), "{topic}");
    }
    assert_eq!(code(&call(&archi, "archi_guide", json!({ "topic": "norms" })).await), "bad_args");

    let text = |uri: &str| match &guide::resource(uri).unwrap().contents[0] {
        ResourceContents::TextResourceContents { text, .. } => text.clone(),
        other => panic!("{other:?}"),
    };
    let skill = guide::skill();
    skill.validate().unwrap();
    let SkillResources::Files(files) = &skill.resources else { panic!("{}", skill.uri) };
    assert_eq!(files.len(), guide::topics().len());
    for file in files {
        assert_eq!(file.size, text(&file.uri).len() as u64, "{}", file.uri);
    }
    assert_eq!(guide::get_skill(&skill.uri).unwrap().skill, skill);
    assert!(guide::resources().iter().all(|r| r.size == Some(text(&r.uri).len() as u64)));
    assert!(guide::resource("skill://nobody/SKILL.md").is_err() && guide::resource("file:///c:/windows").is_err());

    let asked = |name: &str, arguments: Value| {
        let request = GetPromptRequestParams::new(name).with_arguments(arguments.as_object().unwrap().clone());
        guide::prompt(&request).map(|p| serde_json::to_string(&p.messages).unwrap())
    };
    assert!(asked("revit", json!({ "task": "a house of 10 by 12 m" })).unwrap().contains("a house of 10 by 12 m"));
    assert!(asked("revit", json!({})).is_err() && asked("nobody", json!({ "task": "a house" })).is_err());
}

#[tokio::test(flavor = "multi_thread")]
async fn files_are_opened_and_never_closed_with_changes_silently() {
    let (_server, archi) = archi(|r| match r["op"].as_str().unwrap() {
        "file.new" => ok(r, json!({ "title": "house", "path": r["path"], "template": r["template"] })),
        "file.close" if r["discard"] != true => error(&r["id"], "unsaved", "The file has unsaved changes"),
        "file.close" => ok(r, json!({ "closed": "C:/house.rvt" })),
        op => panic!("{op}"),
    });
    let new = call(&archi, "revit_file", json!({ "action": "new", "path": r"C:\house.rvt" })).await.1;
    assert_eq!((&new["file"]["path"], &new["file"]["template"]), (&json!(r"C:\house.rvt"), &Value::Null));
    let kept = call(&archi, "revit_file", json!({ "action": "close", "document": "house" })).await;
    assert_eq!(code(&kept), "unsaved");
    assert!(kept.1["next"][0].as_str().unwrap().contains("Ask the user"));
    assert_eq!(call(&archi, "revit_file", json!({ "action": "close", "document": "house", "discard": true })).await.1["file"]["closed"], "C:/house.rvt");
}

#[tokio::test(flavor = "multi_thread")]
async fn any_elements_are_found_and_the_model_is_seen_at_a_glance() {
    let (_server, archi) = archi(|r| match r["op"].as_str().unwrap() {
        "survey" => ok(r, json!({
            "categories": [{ "category": "Doors", "count": 2 }], "warnings": [{ "text": "Walls overlap", "count": 3 }],
            "links": [{ "name": "next.rvt", "loaded": false }], "rooms": { "total": 2, "unplaced": [], "not_enclosed": [{ "name": "Hall" }] },
        })),
        "find" if r["request"]["group_by"].is_string() => ok(r, json!({ "total": 5, "groups_total": 1, "groups": [{ "key": "Door 900", "count": 5 }] })),
        "find" if r["request"]["type"] == "none" => ok(r, json!({ "total": 0, "offset": 0, "elements": [] })),
        "find" => {
            let from = r["request"]["offset"].as_u64().unwrap();
            let page: Vec<Value> = (from..5.min(from + 2)).map(|i| json!({ "element_id": i })).collect();
            ok(r, json!({ "total": 5, "offset": from, "elements": page, "without_parameter": { "Mark": 1 } }))
        }
        "table" => ok(r, json!({ "schedule": r["schedule"], "rows": [["Mark", "Count"], ["D-1", "4"]] })),
        op => panic!("{op}"),
    });
    let read = |rest: Value| {
        let mut arguments = json!({ "document": "a" });
        arguments.as_object_mut().unwrap().extend(rest.as_object().unwrap().clone());
        let archi = &archi;
        async move { call(archi, "revit_read", arguments).await.1 }
    };
    let seen = read(json!({})).await;
    assert_eq!(seen["categories"][0]["category"], "Doors");
    assert!(seen["missing"].to_string().contains("Linked files that are not loaded: 1"), "{seen}");
    assert!(seen["next"].to_string().contains("not enclosed: 1") && seen["next"].to_string().contains("Warnings of Revit in the model: 3"), "{seen}");
    let first = read(json!({ "find": { "categories": ["Doors"] } })).await;
    assert!(first["missing"].to_string().contains("'Mark': 1") && first["next"].to_string().contains("offset=2"), "{first}");
    let last = read(json!({ "find": { "categories": ["Doors"] }, "offset": 4 })).await;
    assert_eq!((&last["elements"], &last["next"]), (&json!([{ "element_id": 4 }]), &json!([])));
    assert_eq!(read(json!({ "find": { "group_by": "type" } })).await["groups"][0]["count"], 5);
    assert!(read(json!({ "find": { "type": "none" } })).await["next"].to_string().contains("Nothing was found"));
    let doors = read(json!({ "schedule": "Doors", "offset": 1 })).await;
    assert_eq!((&doors["rows"], &doors["rows_total"]), (&json!([["D-1", "4"]]), &json!(2)));
}

/// A tiny grey PNG, 2 by 1.
fn small_png(path: &std::path::Path) {
    let mut bytes = Vec::new();
    let mut encoder = png::Encoder::new(&mut bytes, 2, 1);
    encoder.set_color(png::ColorType::Grayscale);
    encoder.write_header().unwrap().write_image_data(&[0, 200]).unwrap();
    std::fs::write(path, bytes).unwrap();
}

fn part(file: &std::path::Path, name: &str) -> String {
    let mut zip = zip::ZipArchive::new(std::fs::File::open(file).unwrap()).unwrap();
    let mut text = String::new();
    std::io::Read::read_to_string(&mut zip.by_name(name).unwrap(), &mut text).unwrap();
    text
}

fn schedule(picture: &std::path::Path) -> Value {
    json!([
        {"heading": "Window list <1>"},
        {"text": "House & annex", "bold": true},
        {"list": ["first", "second"], "numbered": true},
        {"caption": "Windows of the house", "table": {"columns_mm": [20, 70, 30, 30], "rows": [
            ["Mark", "Size", {"value": "Quantity", "colspan": 2}],
            [{"value": "W-1", "rowspan": 2}, "1500×1400", 4, {"value": 2.5, "format": "0.00"}],
            ["1200×1400", 2, null],
        ]}},
        {"picture": picture, "width_mm": 40, "caption": "Facade"},
    ])
}

#[tokio::test(flavor = "multi_thread")]
async fn a_word_and_an_excel_file_are_written_and_read_back() {
    let archi = Archi::new(fake::client(&fake::prefix()), out("documents"));
    let folder = out("documents");
    std::fs::create_dir_all(&folder).unwrap();
    let picture = folder.join("p.png");
    small_png(&picture);
    let word = folder.join("note.docx");
    let mut blocks = schedule(&picture);
    blocks.as_array_mut().unwrap().insert(0, json!({"contents": true}));
    let done = call(&archi, "document", json!({"path": word, "blocks": blocks, "header": "House & garden", "replace": true})).await;
    assert_ne!(done.0.is_error, Some(true), "{}", done.1);
    let xml = part(&word, "word/document.xml");
    for must in ["Window list &lt;1&gt;", "House &amp; annex", "<w:gridSpan w:val=\"2\"/>", "<w:vMerge w:val=\"restart\"/>", "<w:vMerge/>", "2.50", "r:embed=\"img1\"", "SEQ Table", "SEQ Figure", "TOC \\o", "w:anchor=\"_Toc1\"", "w:name=\"_Toc1\""] {
        assert!(xml.contains(must), "{must}");
    }
    assert!(part(&word, "word/footer.xml").contains("> PAGE <") && part(&word, "word/header.xml").contains("House &amp; garden"));
    let mut blocks = schedule(&picture);
    blocks[3]["table"]["rows"][2][2] = json!({"formula": "=SUM(C7:C8)+_xlfn.IFNA(1,2)+CONCAT(\"a\",1)"});
    let excel = folder.join("list.xlsx");
    let done = call(&archi, "document", json!({"path": excel, "blocks": blocks, "replace": true})).await;
    assert_ne!(done.0.is_error, Some(true), "{}", done.1);
    // Heading, text and two items of the list take the first four rows.
    // The caption of the table takes a row of its own.
    assert_eq!(done.1["tables"][0]["at"], "A6");
    // A formula marked by hand does not leave the other newer functions unmarked.
    assert!(part(&excel, "xl/worksheets/sheet1.xml").contains("<f>SUM(C7:C8)+_xlfn.IFNA(1,2)+_xlfn.CONCAT(\"a\",1)</f>"));
    let again = call(&archi, "document", json!({"path": excel, "blocks": [{"text": "a"}]})).await;
    assert_eq!(code(&again), "bad_args");
}

#[tokio::test(flavor = "multi_thread")]
async fn what_a_document_cannot_hold_is_refused() {
    let archi = Archi::new(fake::client(&fake::prefix()), out("refused"));
    let word = out("refused").join("a.docx");
    let excel = out("refused").join("a.xlsx");
    for (path, blocks) in [
        (&word, json!([])),
        (&word, json!([{"text": "a", "heading": "b"}])),
        (&word, json!([{"table": {"rows": [["a", {"formula": "=A1"}]]}}])),
        (&word, json!([{"table": {"columns_mm": [100, 100], "rows": [["a", "b"]]}}])),
        (&word, json!([{"table": {"rows": [["a", "b"], ["c"]]}}])),
        (&word, json!([{"table": {"rows": [[{"value": "a", "rowspan": 3}]]}}])),
        (&word, json!([{"sheet": "Two"}])),
        (&word, json!([{"contents": true}])),
        (&word, json!([{"text": "a", "caption": "b"}])),
        (&excel, json!([{"contents": true}, {"heading": "a"}])),
        (&word, json!([{"picture": "p.png"}])),
        (&excel, json!([{"table": {"rows": [[{"formula": "=SOMMÉ(A1:A2)"}]]}}])),
        (&excel, json!([{"table": {"rows": [[{"formula": "=ROUND(A1;2)"}]]}}])),
        (&excel, json!([{"sheet": "a/b"}])),
    ] {
        let refused = call(&archi, "document", json!({"path": path, "blocks": blocks})).await;
        assert_eq!(code(&refused), "bad_args", "{blocks}");
        assert!(!path.exists(), "{blocks}");
    }
}
