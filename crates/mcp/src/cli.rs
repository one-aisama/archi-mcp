//! What `archi` does when it is started with words: `doctor`, `guide`, `serve`, `connect`, `key`, `version`.

use std::io::BufRead;
use std::path::Path;
use std::sync::Arc;

use crate::bridge::Bridge;
use crate::secrets;
use crate::serve::{self, Keys};
use crate::server::Archi;
use crate::settings::{Settings, env};

pub const HELP: &str = "archi - an MCP server that lets AI agents work in Autodesk Revit

  archi                          MCP server on stdin and stdout: this is how an agent starts it
  archi --read-only              the same without the tools that change the model or write files
  archi doctor                   what of the installation works, what does not and what to do
  archi guide [<topic>]          how to work with the tools: the topics, or one of them
  archi serve [127.0.0.1:8340]   the same tools over HTTP, for an agent on another computer
  archi connect <address>        on the computer of the agent: an MCP server that talks to archi serve
  archi key new <name>           make up a key, store it and show it once (serve-key, serve-read-key)
  archi key set <name> [--file <file>]   store a key from a file or from the keyboard
  archi key delete <name>|all    delete
  archi key list                 which keys are stored, without their values
  archi version

Keys are kept in the Windows Credential Manager. Names: serve-key, serve-read-key, remote-key";

fn known(name: &str) -> Result<&str, String> {
    secrets::NAMES.contains(&name).then_some(name).ok_or_else(|| format!("there is no key '{name}'. There are: {}", secrets::NAMES.join(", ")))
}

fn typed() -> Result<String, String> {
    eprintln!("Type the value and press Enter (it is not shown):");
    let mut line = String::new();
    secrets::hide_input(true);
    let read = std::io::stdin().lock().read_line(&mut line);
    secrets::hide_input(false);
    read.map_err(|e| e.to_string())?;
    Ok(line)
}

pub fn key(words: &[&str]) -> Result<(), String> {
    match words {
        ["list"] => secrets::NAMES.iter().filter(|n| secrets::get(n).is_some()).for_each(|n| println!("{n}")),
        ["delete", "all"] => {
            for name in secrets::NAMES {
                secrets::delete(name)?;
            }
        }
        ["delete", name] => println!("{}", if secrets::delete(known(name)?)? { "deleted" } else { "there was no such key" }),
        ["new", name] => {
            let value = secrets::random_key()?;
            secrets::set(known(name)?, &value)?;
            eprintln!("The key is stored. It is shown once; take it to the computer of the agent with archi key set remote-key:");
            println!("{value}");
        }
        ["set", name, rest @ ..] => {
            let name = known(name)?;
            let value = match rest {
                [] => typed()?,
                ["--file", file] => std::fs::read_to_string(file).map_err(|e| format!("{file}: {e}"))?,
                _ => return Err(HELP.into()),
            };
            secrets::set(name, value.trim_start_matches('\u{feff}').trim())?;
            eprintln!("stored");
        }
        _ => return Err(HELP.into()),
    }
    Ok(())
}

/// The key from the variable, or from the store of Windows.
fn secret(variable: &str, name: &str) -> Option<String> {
    env(variable).or_else(|| secrets::get(name))
}

pub async fn serve(archi: Archi, settings: &Settings, address: Option<&str>) -> Result<(), String> {
    let full = secret("ARCHI_SERVE_KEY", "serve-key").ok_or("there is no key of the service: archi key new serve-key")?;
    let keys = Keys { full, read: secret("ARCHI_SERVE_READ_KEY", "serve-read-key") };
    let at = serve::check(address.or(settings.serve.address.as_deref()).unwrap_or(serve::ADDRESS), &keys)?;
    let listener = tokio::net::TcpListener::bind(at).await.map_err(|e| format!("{at}: {e}"))?;
    eprintln!("Archi listens on http://{}/mcp. To stop: Ctrl+C", listener.local_addr().map_err(|e| e.to_string())?);
    serve::run(Arc::new(archi), listener, keys, settings.serve.hosts.clone(), async { drop(tokio::signal::ctrl_c().await) }).await
}

pub fn connect(url: &str) -> Result<(), String> {
    let key = secret("ARCHI_REMOTE_KEY", "remote-key").ok_or("there is no key: store the one that the computer with Revit gave, archi key set remote-key")?;
    Bridge::new(url, key)?.run(std::io::stdin().lock(), std::io::stdout())
}

/// Files of pictures and long replies.
pub fn scratch() -> std::path::PathBuf {
    std::env::temp_dir().join(Path::new("archi"))
}
