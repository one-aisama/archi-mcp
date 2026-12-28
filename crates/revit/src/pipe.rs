//! One connection to one pipe.

use std::time::Duration;

use serde_json::Value;
use tokio::io::{AsyncBufReadExt, AsyncReadExt, AsyncWriteExt, BufReader};
use tokio::time::{Instant, sleep, timeout};

use crate::system;

/// A reply longer than this is not a reply.
const MAX_LINE: u64 = 64 * 1024 * 1024;

pub(crate) struct Pipe(BufReader<system::Client>);

/// Why nothing came through.
#[derive(Debug)]
pub(crate) enum Broken {
    /// The other side is there and does not move.
    Late(String),
    Closed(String),
}

impl Broken {
    pub fn why(self) -> String {
        match self {
            Self::Late(why) | Self::Closed(why) => why,
        }
    }
}

impl Pipe {
    pub async fn open(name: &str, limit: Duration) -> Result<Self, Broken> {
        let until = Instant::now() + limit;
        loop {
            match system::connect(name).await {
                Ok(client) => return Ok(Self(BufReader::new(client))),
                Err(e) if system::is_busy(&e) && Instant::now() < until => sleep(Duration::from_millis(50)).await,
                Err(e) if system::is_busy(&e) => return Err(Broken::Late(e.to_string())),
                Err(e) => return Err(Broken::Closed(e.to_string())),
            }
        }
    }

    pub async fn send(&mut self, request: &Value, limit: Duration) -> Result<(), Broken> {
        let line = format!("{request}\n");
        match timeout(limit, self.0.get_mut().write_all(line.as_bytes())).await {
            Ok(written) => written.map_err(|e| Broken::Closed(e.to_string())),
            Err(_) => Err(Broken::Late("the request was not taken in time".to_owned())),
        }
    }

    pub async fn receive(&mut self, limit: Duration) -> Result<Vec<u8>, Broken> {
        let mut line = Vec::new();
        let mut bounded = (&mut self.0).take(MAX_LINE);
        match timeout(limit, bounded.read_until(b'\n', &mut line)).await {
            Ok(Ok(_)) if line.ends_with(b"\n") => Ok(line),
            Ok(Ok(_)) => Err(Broken::Closed("the connection closed".to_owned())),
            Ok(Err(e)) => Err(Broken::Closed(e.to_string())),
            Err(_) => Err(Broken::Late(format!("no answer for {} s", limit.as_secs()))),
        }
    }
}
