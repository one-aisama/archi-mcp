# An agent on another computer

Revit runs only on Windows, and the add-in and `archi.exe` have to be on the same computer as Revit. The agent does not: it can work on a Mac, on Linux or on a server and reach Archi over the network.

```
computer with Revit                                  computer of the agent
Revit 2025 + add-in  <->  archi serve  <-- encrypted -->  archi connect  <->  agent
```

## On the computer with Revit

1. Make a key. It is shown once and kept in the Windows Credential Manager.

   ```powershell
   archi key new serve-key
   ```

2. Start the service. It listens on `127.0.0.1:8340` and nowhere else.

   ```powershell
   archi serve
   ```

3. Let the other computer in through something that encrypts:
   - Tailscale: `tailscale serve 8340`. Put the name of the computer into `settings.json` beside `archi.exe`: `{"serve": {"hosts": ["pc.your-tailnet.ts.net"]}}`.
   - SSH, on the computer of the agent: `ssh -L 8340:127.0.0.1:8340 user@pc`. The address is then `http://127.0.0.1:8340/mcp`.
   - A reverse proxy with TLS. Its name goes into `serve.hosts` too.

## On the computer of the agent

An agent that can send a header needs nothing else: the address is `https://<name>/mcp`, the header `Authorization: Bearer <key>`. The service keeps no sessions.

On Windows `archi connect` keeps the key out of the settings of the agent:

```powershell
install.ps1 -AgentOnly
archi key set remote-key
```

In the settings of the agent the command is then `archi.exe` with the arguments `connect` and `https://<name>/mcp`. On other systems build `archi` with cargo and give the key in the variable `ARCHI_REMOTE_KEY`.

## Who may do what

- `serve-key` gives everything that a person at that computer can do with Archi: change models, write documents, run C# code in Revit. Give it only to people you trust.
- `serve-read-key` (`archi key new serve-read-key`) gives only the tools that change nothing. Its holder can still read any drawing on that computer whose path they know.
- A key is not sent over plain `http://` to another computer. Requests from web pages are refused.
- To change a key, make a new one and restart `archi serve`.

Paths in requests and replies are paths of the computer with Revit. Pictures come inside the reply.
