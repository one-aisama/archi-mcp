//! `archi serve`: the same tools over HTTP for an agent on another computer. It listens on this computer only; the way in
//! from the network is an encrypting front (Tailscale Serve, an SSH tunnel, a reverse proxy with TLS).

use std::net::SocketAddr;
use std::sync::Arc;

use axum::Router;
use axum::extract::{Request, State};
use axum::http::{StatusCode, header};
use axum::middleware::{self, Next};
use axum::response::{IntoResponse, Response};
use rmcp::transport::streamable_http_server::session::local::LocalSessionManager;
use rmcp::transport::{StreamableHttpServerConfig, StreamableHttpService};
use tokio::net::TcpListener;

use crate::server::Archi;

pub const ADDRESS: &str = "127.0.0.1:8340";
/// A shorter key can be guessed.
const SHORTEST_KEY: usize = 32;

/// What the holder of a key may do.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Role {
    Full,
    /// Only the tools that change nothing.
    Reader,
}

pub struct Keys {
    pub full: String,
    pub read: Option<String>,
}

impl Keys {
    fn role(&self, given: &[u8]) -> Option<Role> {
        let fits = |key: &str| same(given, format!("Bearer {key}").as_bytes());
        match () {
            () if fits(&self.full) => Some(Role::Full),
            () if self.read.as_deref().is_some_and(fits) => Some(Role::Reader),
            () => None,
        }
    }
}

/// Takes the same time whether the first letter differs or the last one.
fn same(a: &[u8], b: &[u8]) -> bool {
    a.len() == b.len() && a.iter().zip(b).fold(0, |d, (x, y)| d | (x ^ y)) == 0
}

pub fn check(at: &str, keys: &Keys) -> Result<SocketAddr, String> {
    let at: SocketAddr = at.parse().map_err(|_| format!("the address '{at}' has to look like {ADDRESS}"))?;
    if !at.ip().is_loopback() {
        return Err("Archi listens on this computer only (127.0.0.1): from outside it is reached through an encrypting front, see docs/remote.md".into());
    }
    if [Some(&keys.full), keys.read.as_ref()].into_iter().flatten().any(|k| k.len() < SHORTEST_KEY) {
        return Err(format!("the key of the service is shorter than {SHORTEST_KEY} characters: make a new one, archi key new serve-key"));
    }
    if keys.read.as_ref() == Some(&keys.full) {
        return Err("the key for reading and the full key have to differ".into());
    }
    Ok(at)
}

/// Works until `stop` is done. `hosts` are the names of this computer besides the local ones.
pub async fn run(archi: Arc<Archi>, listener: TcpListener, keys: Keys, hosts: Vec<String>, stop: impl Future<Output = ()> + Send + 'static) -> Result<(), String> {
    let mut config = StreamableHttpServerConfig::default().enforce_origin_validation();
    config.allowed_hosts.extend(hosts);
    // Every request stands on its own, so a restart of either side loses nothing.
    config.legacy_session_mode = false;
    config.json_response = true;
    let service = StreamableHttpService::new(move || Ok(archi.clone()), Arc::new(LocalSessionManager::default()), config);
    let routes = Router::new().nest_service("/mcp", service).layer(middleware::from_fn_with_state(Arc::new(keys), guard));
    axum::serve(listener, routes).with_graceful_shutdown(stop).await.map_err(|e| e.to_string())
}

async fn guard(State(keys): State<Arc<Keys>>, mut request: Request, next: Next) -> Response {
    let given = request.headers().get(header::AUTHORIZATION).map(|v| v.as_bytes()).unwrap_or_default();
    let Some(role) = keys.role(given) else {
        return (StatusCode::UNAUTHORIZED, "the key of the Archi service is needed").into_response();
    };
    request.extensions_mut().insert(role);
    next.run(request).await
}

#[cfg(test)]
mod tests {
    use archi_revit::Client;
    use serde_json::{Value, json};

    use super::*;
    use crate::bridge::Bridge;

    const FULL: &str = "full-0123456789012345678901234567890";
    const READ: &str = "read-0123456789012345678901234567890";

    fn keys() -> Keys {
        Keys { full: FULL.into(), read: Some(READ.into()) }
    }

    #[test]
    fn listens_only_here_and_only_with_long_keys() {
        assert!(check(ADDRESS, &keys()).is_ok());
        assert!(check("0.0.0.0:8340", &keys()).is_err());
        assert!(check("192.168.1.2:8340", &keys()).is_err());
        assert!(check(ADDRESS, &Keys { full: "short".into(), read: None }).is_err());
        assert!(check(ADDRESS, &Keys { full: FULL.into(), read: Some(FULL.into()) }).is_err());
    }

    fn ask(bridge: &Bridge, message: Value) -> Value {
        serde_json::from_str(&bridge.pass(&message.to_string()).expect("an answer")).unwrap()
    }

    fn talk(url: &str) {
        let start = |version: &str| json!({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": version, "capabilities": {}, "clientInfo": {"name": "test", "version": "1"}}});
        let all = crate::tools::list_tools();
        let harmless = all.iter().filter(|t| crate::tools::reads(&t.name)).count();
        for (key, tools, may_change) in [(FULL, all.len(), true), (READ, harmless, false)] {
            let bridge = Bridge::new(url, key.into()).unwrap();
            assert_eq!(ask(&bridge, start("2025-06-18"))["result"]["serverInfo"]["name"], "archi");
            assert_eq!(bridge.pass(&json!({"jsonrpc": "2.0", "method": "notifications/initialized"}).to_string()), None);
            let list = ask(&bridge, json!({"jsonrpc": "2.0", "id": 2, "method": "tools/list"}));
            let list = list["result"]["tools"].as_array().unwrap();
            assert_eq!(list.len(), tools);
            assert_eq!(list.iter().any(|t| t["name"] == "revit_run"), may_change);
            let changed = ask(&bridge, json!({"jsonrpc": "2.0", "id": 3, "method": "tools/call", "params": {"name": "revit_run", "arguments": {}}}));
            assert_eq!(changed["result"]["structuredContent"]["error"]["code"] == "not_allowed", !may_change, "{changed}");
        }
        let wrong = Bridge::new(url, "x".repeat(40)).unwrap();
        assert!(ask(&wrong, start("2025-06-18"))["error"]["message"].as_str().unwrap().contains("the key does not fit"));
    }

    #[tokio::test(flavor = "multi_thread")]
    async fn an_agent_reaches_the_tools_through_the_network_with_its_key() {
        let archi = Arc::new(Archi::new(Client::new("archi.test.serve.", Default::default()), std::env::temp_dir().join("archi-serve-test")));
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let url = format!("http://{}/mcp", listener.local_addr().unwrap());
        let (stop, stopped) = tokio::sync::oneshot::channel::<()>();
        let server = tokio::spawn(run(archi, listener, keys(), Vec::new(), async { drop(stopped.await) }));
        tokio::task::spawn_blocking(move || talk(&url)).await.unwrap();
        stop.send(()).unwrap();
        server.await.unwrap().unwrap();
    }

    #[test]
    fn the_key_does_not_go_without_encryption() {
        assert!(Bridge::new("http://pc.local/mcp", FULL.into()).is_err());
        assert!(Bridge::new("https://user@pc.local/mcp", FULL.into()).is_err());
        assert!(Bridge::new("https://pc.tailnet.ts.net/mcp", FULL.into()).is_ok());
    }
}
