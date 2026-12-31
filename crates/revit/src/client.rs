use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use serde_json::{Map, Value, json};

use crate::pipe::{Broken, Pipe};
use crate::{Error, system};

/// One running Revit with the add-in.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Instance {
    pub year: u16,
    pub pid: u32,
    pub pipe: String,
}

#[derive(Clone, Debug, PartialEq)]
pub struct Ping {
    /// Title of the window Revit is waiting for.
    pub busy_with: Option<String>,
    pub engine: String,
}

#[derive(Clone, Copy, Debug)]
pub struct Limits {
    pub connect: Duration,
    /// The add-in answers a ping without waiting for Revit.
    pub ping: Duration,
    /// How long the add-in holds a request before it says `busy` or `still_running`.
    pub work: Duration,
    /// How much longer than that we wait for the line itself.
    pub grace: Duration,
}

impl Default for Limits {
    fn default() -> Self {
        Self { connect: Duration::from_secs(3), ping: Duration::from_secs(10), work: Duration::from_secs(45), grace: Duration::from_secs(5) }
    }
}

/// A connection is opened for each request, so a restarted Revit needs nothing special.
#[derive(Clone, Debug)]
pub struct Client {
    prefix: String,
    limits: Limits,
    only: Option<u32>,
}

impl Default for Client {
    fn default() -> Self {
        Self::new("archi.revit.", Limits::default())
    }
}

impl Client {
    /// Pipes are named `<prefix><year>.<pid>`.
    pub fn new(prefix: impl Into<String>, limits: Limits) -> Self {
        Self { prefix: prefix.into(), limits, only: None }
    }

    /// Works with this Revit alone and does not see the others.
    pub fn only(self, pid: Option<u32>) -> Self {
        Self { only: pid, ..self }
    }

    pub fn instances(&self) -> Result<Vec<Instance>, Error> {
        let names = system::names().map_err(|e| Error::Unreachable(format!("the list of pipes cannot be read: {e}")))?;
        let mut found: Vec<Instance> = names.iter().filter_map(|name| self.parse(name)).filter(|i| self.only.is_none_or(|pid| pid == i.pid)).collect();
        found.sort_by_key(|i| (i.year, i.pid));
        found.dedup();
        Ok(found)
    }

    fn parse(&self, name: &str) -> Option<Instance> {
        let (year, pid) = name.strip_prefix(&self.prefix)?.split_once('.')?;
        Some(Instance { year: year.parse().ok()?, pid: pid.parse().ok()?, pipe: name.to_owned() })
    }

    /// The named Revit, or the only one.
    pub fn pick(&self, pid: Option<u32>) -> Result<Instance, Error> {
        let mut running = self.instances()?;
        if running.is_empty() {
            return Err(Error::NotRunning);
        }
        match pid {
            Some(pid) => running.iter().find(|i| i.pid == pid).cloned().ok_or(Error::NoSuchRevit { pid, running }),
            None if running.len() == 1 => Ok(running.remove(0)),
            None => Err(Error::Several(running)),
        }
    }

    pub async fn ping(&self, revit: &Instance) -> Result<Ping, Error> {
        let mut pipe = self.open(revit).await?;
        self.ping_on(&mut pipe, revit).await
    }

    /// Asks Revit to do one operation and returns its result.
    pub async fn request(&self, revit: &Instance, op: &str, fields: Map<String, Value>) -> Result<Value, Error> {
        let mut pipe = self.open(revit).await?;
        // An open window means Revit will not take the request, so there is no point in waiting for it.
        if let Some(title) = self.ping_on(&mut pipe, revit).await?.busy_with {
            let message = format!("The window '{title}' is open in Revit. The request was not sent, the model was not changed");
            return Err(Error::Busy { dialog: Some(title), message });
        }
        self.exchange(&mut pipe, revit, op, fields, None).await
    }

    /// Fetches the answer of a request that returned [`Error::StillRunning`].
    pub async fn result(&self, revit: &Instance, job: &str) -> Result<Value, Error> {
        let fields = Map::from_iter([("job".to_owned(), json!(job))]);
        let answer = match self.open(revit).await {
            Ok(mut pipe) => self.exchange(&mut pipe, revit, "result", fields, Some(job)).await,
            Err(e) => Err(e),
        };
        match answer {
            Err(Error::Unreachable(_)) if self.left(revit).await => Err(Error::Gone { pid: revit.pid }),
            answer => answer,
        }
    }

    async fn open(&self, revit: &Instance) -> Result<Pipe, Error> {
        Pipe::open(&revit.pipe, self.limits.connect).await.map_err(|b| unreached(b, revit))
    }

    async fn ping_on(&self, pipe: &mut Pipe, revit: &Instance) -> Result<Ping, Error> {
        let id = new_id();
        pipe.send(&json!({"id": id, "op": "ping"}), self.limits.ping).await.map_err(|b| unreached(b, revit))?;
        let line = pipe.receive(self.limits.ping).await.map_err(|b| unreached(b, revit))?;
        let reply: Value = serde_json::from_slice(&line).map_err(|e| Error::Garbage(e.to_string()))?;
        let result = &reply["result"];
        if reply["ok"] != true || reply["id"] != id.as_str() || !result.is_object() {
            return Err(Error::Garbage("this is no answer to a check of the connection".to_owned()));
        }
        Ok(Ping {
            busy_with: result["busy_with"].as_str().map(str::to_owned),
            engine: result["engine"].as_str().unwrap_or_default().to_owned(),
        })
    }

    /// Whether Revit itself is gone. Its channel goes a moment after it.
    async fn left(&self, revit: &Instance) -> bool {
        for _ in 0..5 {
            if self.instances().is_ok_and(|all| !all.contains(revit)) {
                return true;
            }
            tokio::time::sleep(Duration::from_millis(100)).await;
        }
        false
    }

    async fn exchange(&self, pipe: &mut Pipe, revit: &Instance, op: &str, mut request: Map<String, Value>, job: Option<&str>) -> Result<Value, Error> {
        let id = new_id();
        request.insert("id".to_owned(), json!(id));
        request.insert("op".to_owned(), json!(op));
        request.insert("wait_ms".to_owned(), json!(self.limits.work.as_millis() as u64));
        pipe.send(&Value::Object(request), self.limits.connect).await.map_err(|b| unreached(b, revit))?;
        let line = match pipe.receive(self.limits.work + self.limits.grace).await {
            Ok(line) => line,
            // The request was delivered and nothing came back. When Revit itself is gone, that much is certain.
            Err(_) if self.left(revit).await => return Err(Error::Gone { pid: revit.pid }),
            Err(broken) => return Err(Error::Lost(broken.why())),
        };
        let mut reply: Value = serde_json::from_slice(&line).map_err(|e| Error::Garbage(e.to_string()))?;
        let answered = reply["id"].as_str().unwrap_or_default();
        if answered != id && Some(answered) != job {
            return Err(Error::Garbage("an answer to a request of somebody else".to_owned()));
        }
        // A question Revit asked meanwhile belongs to the answer whatever it is.
        let asked = reply["asked_by_revit"].take();
        match reply["ok"].as_bool() {
            Some(true) => {
                let mut result = reply["result"].take();
                if let (true, Some(result)) = (asked.is_array(), result.as_object_mut()) {
                    result.insert("asked_by_revit".to_owned(), asked);
                }
                Ok(result)
            }
            Some(false) => {
                let error = &mut reply["error"];
                let Some(code) = error["code"].as_str().map(str::to_owned) else {
                    return Err(Error::Garbage("a refusal without a code".to_owned()));
                };
                let mut message = error["message"].as_str().unwrap_or("without an explanation").to_owned();
                for words in asked.as_array().into_iter().flatten().filter_map(Value::as_str) {
                    message.push_str(&format!(". Revit asked: {words}"));
                }
                Err(match code.as_str() {
                    // The add-in's own `busy` has no place in the request; a `busy` of a command has one.
                    "busy" if error["where"].is_null() => Error::Busy { dialog: None, message },
                    "still_running" => Error::StillRunning { pid: revit.pid, job: job.unwrap_or(&id).to_owned() },
                    _ => Error::Refused {
                        code,
                        message,
                        place: error["where"].as_str().map(str::to_owned),
                        details: Some(error["details"].take()).filter(|d| !d.is_null()).map(Box::new),
                        others: Some(error["also_refused"].take()).filter(|o| !o.is_null()).map(Box::new),
                    },
                })
            }
            None => Err(Error::Garbage("the answer has no field ok".to_owned())),
        }
    }
}

/// Nothing was delivered.
fn unreached(broken: Broken, revit: &Instance) -> Error {
    match broken {
        Broken::Late(_) => Error::Silent { pid: revit.pid },
        Broken::Closed(why) => Error::Unreachable(why),
    }
}

/// Unique among all clients of one Revit: the add-in keeps unfinished work under this number.
fn new_id() -> String {
    static COUNTER: AtomicU64 = AtomicU64::new(0);
    let time = SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |d| d.as_millis());
    format!("a{}-{time}-{}", std::process::id(), COUNTER.fetch_add(1, Ordering::Relaxed))
}
