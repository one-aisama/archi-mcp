//! `archi connect <address>`: on the agent's computer it looks like the server on stdin and stdout and passes everything
//! to `archi serve` elsewhere. The key is read from the store of Windows, so no agent has to keep it in its settings.

use std::io::{BufRead, Write};
use std::sync::{Arc, Mutex, PoisonError};
use std::time::Duration;

use serde_json::{Value, json};
use ureq::Agent;
use ureq::http::Uri;
use ureq::tls::{RootCerts, TlsConfig, TlsProvider};

/// Longer than any work the other side holds a request for.
const PATIENCE: Duration = Duration::from_secs(120);
/// From this version on the request repeats its method and tool in headers.
const HEADERS_SINCE: &str = "2026-07-28";

#[derive(Clone)]
pub struct Bridge {
    url: String,
    key: String,
    agent: Agent,
    /// The version agreed in the handshake.
    version: Arc<Mutex<Option<String>>>,
}

impl Bridge {
    pub fn new(url: &str, key: String) -> Result<Self, String> {
        let wrong = || format!("the address '{url}' has to look like https://computer/mcp, with no name or password in it");
        let to: Uri = url.parse().map_err(|_| wrong())?;
        let (Some(scheme), Some(host)) = (to.scheme_str(), to.host()) else { return Err(wrong()) };
        if !matches!(scheme, "http" | "https") || to.authority().is_some_and(|a| a.as_str().contains('@')) {
            return Err(wrong());
        }
        if scheme == "http" && !["127.0.0.1", "localhost", "[::1]"].iter().any(|own| own.eq_ignore_ascii_case(host)) {
            return Err("the key is not sent without encryption: the address has to begin with https://".into());
        }
        let tls = TlsConfig::builder().provider(TlsProvider::NativeTls).root_certs(RootCerts::PlatformVerifier).build();
        let agent = Agent::config_builder().tls_config(tls).timeout_connect(Some(Duration::from_secs(10))).timeout_global(Some(PATIENCE)).http_status_as_error(false).max_redirects(0).build().into();
        Ok(Self { url: url.to_owned(), key, agent, version: Arc::default() })
    }

    /// One message of the agent; the answer, when one is due.
    pub fn pass(&self, line: &str) -> Option<String> {
        let message: Value = serde_json::from_str(line).ok()?;
        match self.send(line, &message) {
            Ok(answer) => answer,
            // A notification has no id and must not be answered.
            Err(why) => message.get("id").map(|id| json!({"jsonrpc": "2.0", "id": id, "error": {"code": -32000, "message": why}}).to_string()),
        }
    }

    fn send(&self, line: &str, message: &Value) -> Result<Option<String>, String> {
        let away = |e: ureq::Error| format!("Archi at {} cannot be reached: {e}. Do not repeat changes in Revit blindly", self.url);
        let method = message["method"].as_str();
        let mut request = self
            .agent
            .post(&self.url)
            .header("authorization", format!("Bearer {}", self.key))
            .header("content-type", "application/json")
            .header("accept", "application/json, text/event-stream");
        let own = message["params"]["_meta"]["io.modelcontextprotocol/protocolVersion"].as_str().map(str::to_owned);
        let agreed = self.version.lock().unwrap_or_else(PoisonError::into_inner).clone();
        if let Some(version) = own.or(agreed).filter(|_| method != Some("initialize")) {
            if version.as_str() >= HEADERS_SINCE {
                if let Some(method) = method {
                    request = request.header("mcp-method", method);
                }
                if let Some(name) = message["params"]["name"].as_str() {
                    request = request.header("mcp-name", name);
                }
            }
            request = request.header("mcp-protocol-version", version);
        }
        let mut response = request.send(line.as_bytes()).map_err(away)?;
        let status = response.status();
        let text = response.body_mut().with_config().limit(64 << 20).read_to_string().map_err(away)?;
        let sse = response.headers().get("content-type").is_some_and(|h| h.as_bytes().starts_with(b"text/event-stream"));
        let answer = if sse { events(&text) } else { serde_json::from_str::<Value>(&text).ok().filter(|v| v["jsonrpc"] == "2.0") };
        match answer {
            Some(answer) => {
                if method == Some("initialize") {
                    *self.version.lock().unwrap_or_else(PoisonError::into_inner) = answer["result"]["protocolVersion"].as_str().map(str::to_owned);
                }
                Ok(Some(answer.to_string()))
            }
            None if status.is_success() && message.get("id").is_none() => Ok(None),
            None if status.as_u16() == 401 => Err("the key does not fit: store a new one, archi key set remote-key".into()),
            None => Err(format!("Archi at {} answered {status}: {}", self.url, text.chars().take(200).collect::<String>())),
        }
    }

    /// Passes lines until the input ends. Requests go side by side, so a long one holds up nobody.
    pub fn run(&self, input: impl BufRead, output: impl Write + Send + 'static) -> Result<(), String> {
        let output = Arc::new(Mutex::new(output));
        fn write(output: &Mutex<impl Write>, text: String) {
            let mut out = output.lock().unwrap_or_else(PoisonError::into_inner);
            let _ = writeln!(out, "{text}").and_then(|()| out.flush());
        }
        std::thread::scope(|scope| {
            for line in input.lines() {
                let line = line.map_err(|e| e.to_string())?;
                // The handshake goes alone: the others need the version it agrees.
                if line.contains("\"initialize\"") {
                    self.pass(&line).into_iter().for_each(|a| write(&output, a));
                } else if !line.trim().is_empty() {
                    let output = &output;
                    scope.spawn(move || self.pass(&line).into_iter().for_each(|a| write(output, a)));
                }
            }
            Ok(())
        })
    }
}

/// The last message of a stream of events is the answer.
fn events(text: &str) -> Option<Value> {
    text.lines().filter_map(|l| l.strip_prefix("data:")).filter_map(|d| serde_json::from_str::<Value>(d.trim()).ok()).rfind(|v| v.get("id").is_some())
}
