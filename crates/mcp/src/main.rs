//! The `archi` program: MCP server on stdin and stdout; with words, the commands of `cli::HELP`. Logs go to stderr only.
//! `settings.json` beside the program holds what `archi serve` needs; keys are in the store of Windows. Variables win over both.
//! `ARCHI_REVIT` is the process number of the only Revit to work with.

mod args;
mod bridge;
mod catalog;
mod cli;
mod doctor;
mod document;
mod drawing;
mod guide;
mod lengths;
mod reply;
mod revit;
mod secrets;
mod serve;
mod server;
mod settings;
#[cfg(test)]
mod tests;
mod tools;
mod words;

use std::process::ExitCode;

use rmcp::ServiceExt;

use crate::settings::env;

#[tokio::main(flavor = "current_thread")]
async fn main() -> ExitCode {
    let words: Vec<String> = std::env::args().skip(1).collect();
    let words: Vec<&str> = words.iter().map(String::as_str).collect();
    match run(&words).await {
        Ok(code) => code,
        Err(why) => {
            eprintln!("archi: {why}");
            ExitCode::FAILURE
        }
    }
}

async fn run(words: &[&str]) -> Result<ExitCode, String> {
    match words {
        ["version" | "--version"] => println!("archi {}", env!("CARGO_PKG_VERSION")),
        ["help" | "--help"] => println!("{}", cli::HELP),
        ["guide", rest @ ..] => println!("{}", guide::print(rest)?),
        ["key", rest @ ..] => cli::key(rest)?,
        ["connect", url] => cli::connect(url)?,
        [] | ["--read-only"] | ["doctor"] | ["serve"] | ["serve", _] => return start(words).await,
        _ => return Err(cli::HELP.into()),
    }
    Ok(ExitCode::SUCCESS)
}

/// The commands that need the tools themselves.
async fn start(words: &[&str]) -> Result<ExitCode, String> {
    let at = settings::path().unwrap_or_default();
    let settings = settings::load(&at)?;
    // A wrong restriction must not be taken for none.
    let only = env("ARCHI_REVIT").map(|pid| pid.trim().parse()).transpose().map_err(|_| "ARCHI_REVIT is the process number of a Revit, a whole number")?;
    let mut archi = server::Archi::new(archi_revit::Client::default().only(only), cli::scratch());
    archi.reader = words == ["--read-only"];
    match words {
        ["doctor"] => return Ok(if doctor::run(&archi, &at).await { ExitCode::SUCCESS } else { ExitCode::FAILURE }),
        ["serve", rest @ ..] => cli::serve(archi, &settings, rest.first().copied()).await?,
        _ => {
            let running = archi.serve(rmcp::transport::stdio()).await.map_err(|e| e.to_string())?;
            running.waiting().await.map_err(|e| e.to_string())?;
        }
    }
    Ok(ExitCode::SUCCESS)
}
