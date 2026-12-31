# Archi MCP

**Version 0.2.0**, December 31, 2026 · [Download](https://github.com/one-aisama/archi-mcp/releases/latest) · [All changes](CHANGELOG.md)

An MCP server that lets AI agents work in Autodesk Revit 2025. It works with any agent that speaks MCP: Claude Code, Claude Desktop, Codex, Grok Build, Cursor or your own.

The agent reads the model, finds the command it needs, tries a change, sees what came out and keeps it. Archi has about 600 commands for Revit, from walls and roofs to sheets, schedules, rebar and pipes, and for everything else it runs C# code against the Revit API. It also reads DWG, DXF, PDF and IFC drawings and writes Word and Excel files.

![A small house grows in Revit step by step: slab, walls, doors and windows, roof, a plan with dimensions, a sheet](docs/archi.gif)

*Built in Revit 2025.1 with the commands of Archi; every picture is what `revit_view` gave after the step. The steps were sent by a script, the words above them show what you would ask an agent.*

It is a tool and nothing more: there are no building codes, no design rules and no prescribed workflow inside. What to build is up to you and your agent.

## New in 0.2.0

- If a batch has several mistakes, the reply lists all of them at once, not one at a time.
- `archi --read-only`: an agent that can look at the model and cannot change it.
- A family out of a 3D model (`.obj`), with its materials and its outline on plans.
- Terrain types, room heights, tinted textures, lengths in feet and inches.
- Categories are understood in English in a Revit of any language.
- Rounded wall corners, windows under a concrete belt and own doors and windows turned the other way are no longer refused.
- Three roundabout ways for `code.run` to reach files are closed.

The whole list is in [CHANGELOG.md](CHANGELOG.md). To update from 0.1.0, run `install.ps1` of the new release.

## How it works

```
your agent  <-- MCP -->  archi.exe  <-- named pipe -->  add-in inside Revit 2025
```

- **Trial first.** `revit_run` with `mode: "trial"` builds everything in the real model, measures it and undoes it. `apply` does the same and keeps it.
- **Measured results.** After building, every element is read back and compared with the request to 0.1 mm. If something differs, the whole batch is undone and the reply says what differs.
- **One batch, one Undo.** Either all commands of a batch are done or none. If some are wrong, the reply lists all the mistakes at once.
- **The work of people is protected.** What a person made or edited by hand is not changed without their permission.
- **The agent learns the tool from the tool.** The server carries a guide in ten topics. The agent gets it with `archi_guide`, as MCP resources, as a prompt or as a skill.

## What you need

- Windows 10 or 11, 64-bit.
- Autodesk Revit 2025. Other versions are not supported. Archi was checked in Revit 2025.1. The update 2025.5 moves Revit from .NET 8 to .NET 10: Archi compiles for both, and what can be checked without Revit works on .NET 10, but it has not yet been run in 2025.5 itself. If you have it, [tell how it goes](https://github.com/one-aisama/archi-mcp/issues).
- An agent that can use MCP servers.

Archi has to be on the same computer as Revit. The agent can be on another one, also on a Mac or on Linux: see [docs/remote.md](docs/remote.md). Reading drawings and writing documents work without Revit.

## Install

1. Download the archive from [Releases](https://github.com/one-aisama/archi-mcp/releases) and unpack it, or [build it yourself](#build-it-yourself).
2. In the unpacked folder run:

   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1 -Connect claude-code
   ```

   `-Connect` takes one or more of `claude-code`, `claude-desktop`, `codex`, `grok`, `cursor`, separated by commas. No administrator rights are needed. With `-ReadOnly` these agents can only look: see [Safety](#safety).
3. Start Revit. It asks whether to trust the add-in Archi, because it is not signed. Choose **Always Load**.
4. Check it:

   ```powershell
   & "$env:LOCALAPPDATA\Programs\Archi\archi.exe" doctor
   ```

Run `install.ps1` of a newer release to update. `install.ps1 -Remove` removes everything except your models and drawings.

### Connect an agent by hand

`<exe>` is the full path to `archi.exe`, usually `C:\Users\<you>\AppData\Local\Programs\Archi\archi.exe`. The installer puts ready settings into the folder `agents` beside it.

| Agent | How |
|---|---|
| Claude Code | `claude mcp add --scope user archi -- <exe>` |
| Codex | `codex mcp add archi -- <exe>` |
| Grok Build | `grok mcp add archi -- <exe>` |
| Claude Desktop | `mcpServers.archi.command` in `%APPDATA%\Claude\claude_desktop_config.json` |
| Cursor | `mcpServers.archi.command` in `~/.cursor/mcp.json` |
| Any other | an MCP server on stdio: the command is `<exe>`, no arguments |

For an agent that may only read, add the argument `--read-only` after `<exe>`.

## Try it

Open a project in Revit and ask your agent:

- "What is in this model? List the levels, the wall types and all warnings."
- "Build a 6 by 4 m room with a door and two windows on Level 1. Show me a trial first."
- "Put dimensions on the plan of Level 1 and place it on an A3 sheet."
- "Move this wall 2' 6\" to the east and tell me what else that changes."
- "Read plan.dwg and tell me which walls and openings you see."
- "Find all doors without a fire rating and write them to an Excel file."

## Tools

| Tool | What it does |
|---|---|
| `archi_guide` | How to work with the tools, by topics |
| `revit_status` | Is Revit running, what is open, the result of a long job |
| `revit_file` | New, open, save, close a file |
| `revit_read` | Elements, parameters, types, walls with layers, schedules |
| `revit_commands` | Search the commands and show their fields |
| `revit_run` | Run commands: trial or apply |
| `revit_view` | A picture of a view, a sheet or the whole model |
| `drawing_read` | Walls, openings, rooms, tables and exact lines from DWG, DXF, PDF and IFC |
| `drawing_view` | A picture of a drawing with what was recognized on it |
| `document` | Write Word and Excel files |

The guide itself is in [skills/archi](skills/archi/SKILL.md). To use it as a skill, copy this folder into the skills folder of your agent.

## Safety

- `archi.exe --read-only` gives the agent only the tools that change nothing: it reads models and drawings and takes pictures, and that is all. The tools that change a model or write files are not even shown.
- The add-in listens on a named pipe of your Windows account. Nothing listens on the network until you start `archi serve`, and even that listens on `127.0.0.1` only.
- Archi sends nothing to its authors: there is no telemetry. What the tools answer goes to your agent and so to the provider of its model.
- `code.run` runs C# that the agent wrote. It gets the open model and nothing else: code that uses files, the network, processes or reflection is refused before it runs. This is a guard against mistakes, not a wall against somebody who attacks: use models and agents that you trust.
- An agent makes mistakes. Work on a copy when the file matters, and look at the result yourself. Archi checks that the model is what was asked for, not that the design is right or safe to build.

## Limits

- Revit 2025 only, and only while it is running. Archi works in the same window as you, one job at a time.
- Units: commands take millimeters, or feet and inches as text (`12' 6 1/2"`). What Archi reads and reports is in millimeters, whatever the units of the project are.
- Drawings: scanned PDF files give only a picture. Words in drawings are understood in English and Russian.
- Fields of title blocks are recognized only in the layout of GOST R 21.101.

## Build it yourself

You need Rust, and for the add-in Revit 2025, the .NET it runs on (it comes with Revit) and Visual Studio Build Tools 2022. Run the commands in Git Bash from the root of the repository:

```bash
RUSTFLAGS="-C target-feature=+crt-static" cargo build --release -p archi-mcp
bash revit/build.sh all
powershell -File setup/pack.ps1 -Out release
powershell -NoProfile -ExecutionPolicy Bypass -File release/install.ps1
```

`cargo test --workspace` tests the server without Revit. `python testbed/live.py --revit` goes through all tools in a running Revit, in a new file of its own.

| Folder | What is there |
|---|---|
| `crates/mcp` | the program `archi`: the MCP server, the tools, the search of commands |
| `crates/revit` | the connection to the add-in |
| `crates/drawings` | reading of DWG, DXF, PDF and IFC |
| `crates/core` | shared types |
| `revit/host` | the add-in that Revit loads |
| `revit/engine` | the commands; replaced without a restart of Revit |
| `skills/archi` | the guide for agents |
| `setup` | installer and packing |
| `testbed` | drawings for the tests |

To add a command, read [docs/building-commands.md](docs/building-commands.md).

## License

[MIT](LICENSE). Autodesk and Revit are trademarks of Autodesk, Inc. This project is not affiliated with Autodesk and does not contain its libraries.
