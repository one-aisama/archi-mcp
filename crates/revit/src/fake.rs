//! A stand-in for the add-in: a channel that answers as the test says.

use std::sync::Arc;
use std::sync::atomic::{AtomicU32, Ordering};
use std::time::Duration;

use serde_json::{Value, json};
use tokio::io::{AsyncBufReadExt, AsyncRead, AsyncWrite, AsyncWriteExt, BufReader};

use crate::system::Server;
use crate::{Client, Limits};

pub enum Answer {
    Line(String),
    /// Close the connection without a word.
    Close,
    /// Never answer.
    Silent,
}

pub fn ok(request: &Value, result: Value) -> Answer {
    Answer::Line(json!({"id": request["id"], "ok": true, "result": result}).to_string())
}

pub fn error(id: &Value, code: &str, message: &str) -> Answer {
    Answer::Line(json!({"id": id, "ok": false, "error": {"code": code, "message": message}}).to_string())
}

/// A free Revit's reply to `ping`.
pub fn pong(request: &Value) -> Answer {
    ok(request, json!({"revit": "2025", "engine": "test", "busy_with": null}))
}

/// A pipe prefix of its own, so that a test never meets a real Revit or another test.
pub fn prefix() -> String {
    static COUNTER: AtomicU32 = AtomicU32::new(0);
    format!("archi-test.{}-{}.", std::process::id(), COUNTER.fetch_add(1, Ordering::Relaxed))
}

pub fn client(prefix: &str) -> Client {
    let short = Duration::from_secs(2); // a busy computer may think for a while
    Client::new(prefix, Limits { connect: short, ping: short, work: short, grace: short })
}

/// Stops listening when dropped, like a closed Revit.
pub struct FakeAddin(tokio::task::JoinHandle<()>);

impl FakeAddin {
    /// Must be called inside a multi-threaded runtime.
    pub fn start(prefix: &str, pid: u32, script: impl Fn(&Value) -> Answer + Send + Sync + 'static) -> Self {
        let mut server = Server::open(&format!("{prefix}2025.{pid}")).expect("test pipe");
        let script = Arc::new(script);
        Self(tokio::spawn(async move {
            let mut clients = tokio::task::JoinSet::new();
            loop {
                let client = server.accept().await.expect("test client");
                clients.spawn(serve(client, script.clone()));
            }
        }))
    }

    pub async fn stop(mut self) {
        self.0.abort();
        let _ = (&mut self.0).await;
    }
}

impl Drop for FakeAddin {
    fn drop(&mut self) {
        self.0.abort();
    }
}

async fn serve(pipe: impl AsyncRead + AsyncWrite + Unpin, script: Arc<impl Fn(&Value) -> Answer>) {
    let mut pipe = BufReader::new(pipe);
    let mut line = String::new();
    loop {
        line.clear();
        if pipe.read_line(&mut line).await.unwrap_or(0) == 0 {
            return;
        }
        let request: Value = serde_json::from_str(&line).expect("the client sends JSON");
        match script(&request) {
            Answer::Line(reply) => {
                if pipe.get_mut().write_all(format!("{reply}\n").as_bytes()).await.is_err() {
                    return;
                }
            }
            Answer::Close => return,
            Answer::Silent => std::future::pending().await,
        }
    }
}
