//! What an agent has to know about the tools themselves: the files of `skills/archi`, carried inside of the program. The same texts are given by
//! the tool `archi_guide`, as resources, as a skill for the clients that take skills from servers, and by `archi guide` on the command line.

use rmcp::ErrorData;
use rmcp::model::{GetPromptRequestParams, GetPromptResult, GetSkillResult, Prompt, PromptArgument, PromptMessage, ReadResourceResult, Resource, ResourceContents, Role, SkillFrontmatter, SkillResource, SkillResources};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};

use crate::args::Args;
use crate::reply::{Refusal, Reply};

const MARKDOWN: &str = "text/markdown";
const NAME: &str = "archi";
/// The first of them is where one starts, and what the skill opens with.
pub const START: &str = "start";

struct Topic {
    name: &'static str,
    file: &'static str,
    text: &'static str,
}

macro_rules! topics {
    ($($name:literal => $file:literal),+ $(,)?) => {
        const TOPICS: &[Topic] = &[$(Topic { name: $name, file: $file, text: include_str!(concat!("../../../skills/archi/", $file)) }),+];
    };
}

topics! {
    "start" => "SKILL.md",
    "reading" => "reading.md",
    "commands" => "commands.md",
    "running" => "running.md",
    "modeling" => "modeling.md",
    "sheets" => "sheets.md",
    "code" => "code.md",
    "drawings" => "drawings.md",
    "documents" => "documents.md",
    "errors" => "errors.md",
}

impl Topic {
    /// Without the head of a skill, which is for the programs that keep skills.
    fn body(&self) -> &'static str {
        self.text.strip_prefix("---\n").and_then(|rest| rest.split_once("\n---\n")).map_or(self.text, |(_, body)| body).trim()
    }

    /// The first line of a topic is its title.
    fn title(&self) -> &'static str {
        self.body().lines().next().unwrap_or_default().trim_start_matches("# ")
    }

    fn uri(&self) -> String {
        format!("skill://{NAME}/{}", self.file)
    }
}

fn named(name: &str) -> Option<&'static Topic> {
    let name = name.trim().to_lowercase();
    let bare = name.trim_end_matches(".md");
    TOPICS.iter().find(|t| t.name == bare || t.file.eq_ignore_ascii_case(&name))
}

fn names() -> Vec<&'static str> {
    TOPICS.iter().map(|t| t.name).collect()
}

/// The names of the topics, for the schema of the tool.
pub fn topics() -> Vec<&'static str> {
    names()
}

pub fn read(mut args: Args) -> Result<Reply, Refusal> {
    let asked = args.text("topic")?;
    let name = asked.as_deref().unwrap_or(START);
    let topic = named(name).ok_or_else(|| Refusal::at(format!("There is no topic '{name}'. There are: {}", names().join(", ")), "topic"))?;
    let mut reply = Reply::new(json!({ "topic": topic.name, "text": topic.body() }));
    if topic.name == START {
        reply.data.insert("topics".into(), TOPICS.iter().skip(1).map(|t| json!({ "topic": t.name, "about": t.title() })).collect::<Vec<_>>().into());
        reply.next("Before a kind of work you have not done yet, read its topic: archi_guide with topic");
    }
    Ok(reply)
}

/// For the command line.
pub fn print(words: &[&str]) -> Result<String, String> {
    match words {
        [] => Ok(TOPICS.iter().map(|t| format!("{:<10} {}", t.name, t.title())).collect::<Vec<_>>().join("\n")),
        [name] => named(name).map(|t| t.body().to_owned()).ok_or_else(|| format!("there is no topic '{name}'. There are: {}", names().join(", "))),
        _ => Err("one topic at a time".into()),
    }
}

/// The head of SKILL.md, between its lines of three dashes.
fn described() -> &'static str {
    let head = TOPICS[0].text.strip_prefix("---\n").and_then(|rest| rest.split_once("\n---\n")).map_or("", |(head, _)| head);
    head.lines().find_map(|line| line.strip_prefix("description: ")).unwrap_or_default().trim_matches('"')
}

pub fn skill() -> rmcp::model::Skill {
    let hash = |text: &str| Sha256::digest(text.as_bytes()).iter().map(|b| format!("{b:02x}")).collect::<String>();
    let files = TOPICS.iter().map(|t| SkillResource::new(t.uri(), format!("sha256:{}", hash(t.text)), t.text.len() as u64)).collect();
    rmcp::model::Skill::new(TOPICS[0].uri(), SkillFrontmatter::new(NAME, described()), SkillResources::Files(files))
}

pub fn get_skill(uri: &str) -> Result<GetSkillResult, ErrorData> {
    let skill = skill();
    if skill.uri == uri { Ok(GetSkillResult::new(skill)) } else { Err(ErrorData::resource_not_found(format!("There is no skill {uri}"), None)) }
}

pub fn resources() -> Vec<Resource> {
    TOPICS.iter().map(|t| Resource::new(t.uri(), t.name).with_title(t.title()).with_mime_type(MARKDOWN).with_size(t.text.len() as u64)).collect()
}

pub fn resource(uri: &str) -> Result<ReadResourceResult, ErrorData> {
    let topic = TOPICS.iter().find(|t| t.uri() == uri).ok_or_else(|| ErrorData::resource_not_found(format!("There is nothing at {uri}"), None))?;
    Ok(ReadResourceResult::new(vec![ResourceContents::text(topic.text, uri).with_mime_type(MARKDOWN)]))
}

/// A person starts the work by a command of the client.
pub fn prompts() -> Vec<Prompt> {
    let task = PromptArgument::new("task").with_description("What has to be done in Revit").with_required(true);
    vec![Prompt::new("revit", Some("Do a task in the open Revit model, step by step and with a trial before every change"), Some(vec![task])).with_title("Work in Revit")]
}

pub fn prompt(request: &GetPromptRequestParams) -> Result<GetPromptResult, ErrorData> {
    if request.name != "revit" {
        return Err(ErrorData::invalid_params(format!("There is no prompt '{}'", request.name), None));
    }
    let task = request.arguments.as_ref().and_then(|a| a.get("task")).and_then(Value::as_str).filter(|v| !v.trim().is_empty()).ok_or_else(|| ErrorData::invalid_params("The task is not given", None))?;
    let text = format!("Work with the tools of Archi as this guide says.\n\n{}\n\nTask: {task}", TOPICS[0].body());
    Ok(GetPromptResult::new(vec![PromptMessage::new_text(Role::User, text)]))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn every_topic_has_a_title_and_is_reached_by_its_name_and_its_file() {
        for topic in TOPICS {
            assert!(topic.body().starts_with("# "), "{}", topic.name);
            assert_eq!(named(topic.name).unwrap().file, topic.file);
            assert_eq!(named(topic.file).unwrap().name, topic.name);
            assert_eq!(print(&[topic.name]).unwrap(), topic.body());
        }
        assert!(described().len() > 100, "the skill has to say when it is needed");
        assert!(read(Args::new([("topic".to_owned(), json!("walls"))].into_iter().collect())).is_err());
    }

    /// A guide that names what is not there leads astray.
    #[test]
    fn the_guide_names_only_commands_that_exist() {
        let all: Vec<Value> = serde_json::from_str(include_str!("../tests/data/commands.json")).unwrap();
        let known: Vec<&str> = all.iter().map(|c| c["name"].as_str().unwrap()).collect();
        let kinds: std::collections::HashSet<&str> = known.iter().filter_map(|n| n.split_once('.')).map(|(kind, _)| kind).collect();
        for topic in TOPICS {
            for word in topic.text.split(|c: char| !(c.is_ascii_alphanumeric() || c == '_' || c == '.')).map(|w| w.trim_matches('.')) {
                let Some((kind, action)) = word.split_once('.') else { continue };
                if kinds.contains(kind) && !["md", "rvt", "json", "dll", "exe"].contains(&action) {
                    assert!(known.contains(&word), "{} names {word}", topic.file);
                }
            }
        }
    }
}
