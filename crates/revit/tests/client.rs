use archi_revit::fake::{self, Answer, FakeAddin, error, ok, pong};
use archi_revit::{Client, Error};
use serde_json::{Map, Value, json};

fn addin(pid: u32, work: impl Fn(&Value) -> Answer + Send + Sync + 'static) -> (FakeAddin, Client, String) {
    let prefix = fake::prefix();
    let server = FakeAddin::start(&prefix, pid, move |r| if r["op"] == "ping" { pong(r) } else { work(r) });
    let client = fake::client(&prefix);
    (server, client, prefix)
}

async fn status(client: &Client) -> Result<Value, Error> {
    let revit = client.pick(None)?;
    client.request(&revit, "status", Map::new()).await
}

#[tokio::test(flavor = "multi_thread")]
async fn a_result_comes_back() {
    let (_server, client, _) = addin(7, |r| ok(r, json!({"got": r["op"], "wait": r["wait_ms"]})));
    assert_eq!(status(&client).await, Ok(json!({"got": "status", "wait": 2000})));
}

#[tokio::test(flavor = "multi_thread")]
async fn nothing_is_running() {
    assert_eq!(status(&fake::client(&fake::prefix())).await, Err(Error::NotRunning));
}

#[tokio::test(flavor = "multi_thread")]
async fn several_are_listed_and_one_can_be_named() {
    let (_first, client, prefix) = addin(11, |r| ok(r, json!(11)));
    let _second = FakeAddin::start(&prefix, 12, |r| if r["op"] == "ping" { pong(r) } else { ok(r, json!(12)) });
    let Err(Error::Several(list)) = status(&client).await else { panic!("two Revits must be told") };
    assert_eq!(list.iter().map(|i| (i.year, i.pid)).collect::<Vec<_>>(), [(2025, 11), (2025, 12)]);
    let named = client.pick(Some(12)).unwrap();
    assert_eq!(client.request(&named, "status", Map::new()).await, Ok(json!(12)));
    assert!(matches!(client.pick(Some(13)), Err(Error::NoSuchRevit { pid: 13, .. })));
    let one = client.only(Some(12));
    assert_eq!(status(&one).await, Ok(json!(12)));
    assert!(matches!(one.pick(Some(11)), Err(Error::NoSuchRevit { pid: 11, .. })), "the other is not to be touched");
}

#[tokio::test(flavor = "multi_thread")]
async fn an_open_dialog_is_named_and_nothing_is_sent() {
    let prefix = fake::prefix();
    let _server = FakeAddin::start(&prefix, 1, |r| {
        assert_eq!(r["op"], "ping", "the work must not be sent");
        ok(r, json!({"busy_with": "Options", "engine": "test"}))
    });
    let Err(Error::Busy { dialog, .. }) = status(&fake::client(&prefix)).await else { panic!("must be busy") };
    assert_eq!(dialog.as_deref(), Some("Options"));
}

#[tokio::test(flavor = "multi_thread")]
async fn busy_without_a_dialog() {
    let (_server, client, _) = addin(1, |r| error(&r["id"], "busy", "Revit is busy"));
    assert_eq!(status(&client).await, Err(Error::Busy { dialog: None, message: "Revit is busy".into() }));
}

#[tokio::test(flavor = "multi_thread")]
async fn long_work_is_fetched_later() {
    let (_server, client, _) = addin(5, |r| match r["op"].as_str() {
        Some("result") => Answer::Line(json!({"id": r["job"], "ok": true, "result": "done"}).to_string()),
        _ => error(&r["id"], "still_running", "still going"),
    });
    let Err(Error::StillRunning { pid, job }) = status(&client).await else { panic!("must still run") };
    assert_eq!(pid, 5);
    let revit = client.pick(Some(pid)).unwrap();
    assert_eq!(client.result(&revit, &job).await, Ok(json!("done")));
}

#[tokio::test(flavor = "multi_thread")]
async fn a_refusal_keeps_code_place_and_details() {
    let (_server, client, _) = addin(1, |r| {
        Answer::Line(json!({"id": r["id"], "ok": false, "error": {"code": "bad_args", "message": "Wrong", "where": "commands[0]", "details": [1]}}).to_string())
    });
    let expected = Error::Refused { code: "bad_args".into(), message: "Wrong".into(), place: Some("commands[0]".into()), details: Some(Box::new(json!([1]))), others: None };
    assert_eq!(status(&client).await, Err(expected));
}

#[tokio::test(flavor = "multi_thread")]
async fn garbage_is_not_an_answer() {
    for line in ["not json", "{}", r#"{"id":"other","ok":true,"result":1}"#] {
        let (_server, client, _) = addin(1, move |_| Answer::Line(line.to_owned()));
        assert!(matches!(status(&client).await, Err(Error::Garbage(_))), "{line}");
    }
    let prefix = fake::prefix();
    let _server = FakeAddin::start(&prefix, 1, |_| Answer::Line("[]".into()));
    assert!(matches!(status(&fake::client(&prefix)).await, Err(Error::Garbage(_))));
}

#[tokio::test(flavor = "multi_thread")]
async fn a_closed_or_silent_connection_leaves_the_outcome_unknown() {
    for silent in [false, true] {
        let (_server, client, _) = addin(1, move |_| if silent { Answer::Silent } else { Answer::Close });
        assert!(matches!(status(&client).await, Err(Error::Lost(_))), "silent: {silent}");
    }
    let prefix = fake::prefix();
    let _server = FakeAddin::start(&prefix, 1, |_| Answer::Close);
    assert!(matches!(status(&fake::client(&prefix)).await, Err(Error::Unreachable(_))), "nothing was sent");
}

#[tokio::test(flavor = "multi_thread")]
async fn a_revit_that_hangs_or_dies_is_told_from_a_lost_answer() {
    let prefix = fake::prefix();
    let _hung = FakeAddin::start(&prefix, 9, |_| Answer::Silent);
    assert_eq!(status(&fake::client(&prefix)).await, Err(Error::Silent { pid: 9 }));
    let (server, client, _) = addin(8, |_| Answer::Silent);
    let asked = tokio::spawn(async move { status(&client).await });
    tokio::time::sleep(std::time::Duration::from_millis(300)).await;
    server.stop().await;
    assert_eq!(asked.await.unwrap(), Err(Error::Gone { pid: 8 }));
}

#[tokio::test(flavor = "multi_thread")]
async fn a_restarted_revit_is_found_again() {
    let (first, client, prefix) = addin(21, |r| ok(r, json!(21)));
    assert_eq!(status(&client).await, Ok(json!(21)));
    first.stop().await;
    let _second = FakeAddin::start(&prefix, 22, |r| if r["op"] == "ping" { pong(r) } else { ok(r, json!(22)) });
    // Connections of the old server close on their own a moment later.
    tokio::time::sleep(std::time::Duration::from_millis(200)).await;
    assert_eq!(status(&client).await, Ok(json!(22)));
}
