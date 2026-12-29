# autocad-mcp

autocad-mcp lets an AI assistant work with the drawing open in AutoCAD 2026. It connects
[OpenCode](https://opencode.ai), an AI assistant that runs on your computer, to AutoCAD through
the Model Context Protocol (MCP). The model runs on your own [Ollama](https://ollama.com) server,
so it works on computers with no internet access.

What it is not:

- **Not a cloud service.** Nothing leaves your network: OpenCode talks to your Ollama server, and
  autocad-mcp itself makes no network connection.
- **Not a way to run code.** The assistant can only use autocad-mcp's tools. None of them runs
  commands, LISP or scripts in AutoCAD.

For now, it has one tool, which describes the open drawing: its file, units, extents and what it
contains.

## How it works

```
OpenCode  --(starts)-->  AutocadMcp.Server.exe  --(named pipe)-->  plugin, inside AutoCAD
```

OpenCode starts the server itself when it needs it. The server passes each request to the plugin,
which runs it in AutoCAD. Only your Windows account can connect to the plugin.

## Requirements

- **Windows 10 or 11, 64-bit.**
- **AutoCAD 2026.** AutoCAD LT can't load plugins, and other versions of AutoCAD aren't supported.
- **OpenCode**, desktop app or command line, on the same computer as AutoCAD. Tested with OpenCode
  2.4.2.
- **An Ollama server** that this computer can reach, with the `gpt-oss:20b` model. At a
  32,768-token context, the model needs about 13 GB of GPU memory, so a 16 GB GPU works. Set
  `OLLAMA_CONTEXT_LENGTH=32768` on the Ollama server: the OpenCode template expects that context.
  `ministral-3:14b` is being compared as an alternative
  ([#79](https://github.com/Ximaz/autocad-mcp/issues/79)).
- **Administrator rights** for the installation only.

## Install

### 1. Download and check the zip

On a computer with internet access, download `autocad-mcp.zip` from the
[releases page](https://github.com/Ximaz/autocad-mcp/releases). Check that it wasn't damaged or
changed: in PowerShell, run

```powershell
Get-FileHash .\autocad-mcp.zip
```

The hash must be the same as the `sha256` shown next to the file on the release page. Then copy the
zip to the AutoCAD computer.

Extracting the zip gives one folder, `autocad-mcp`. Its `SHA256SUMS` file lists the hash of every
other file in it, if you need to check them after copying.

### 2. Install the plugin

1. Close AutoCAD and OpenCode.
2. Extract the zip, open the `autocad-mcp` folder, and double-click `install.cmd`.
3. Windows asks to allow changes: choose **Yes**.
4. When it says that autocad-mcp is installed, press a key. The extracted `autocad-mcp` folder is
   removed.

The plugin is now in `C:\Program Files\Autodesk\ApplicationPlugins\AutocadMcp.bundle`, and AutoCAD
loads it each time it starts. To install a new version, do the same with its zip: it replaces the
old one.

<details>
<summary>Installing without install.cmd</summary>

If scripts aren't allowed on the computer, install the plugin by hand, as an administrator:

1. Close AutoCAD and OpenCode.
2. Create `C:\Program Files\Autodesk\ApplicationPlugins` if it doesn't exist: installing AutoCAD
   2026 doesn't create it.
3. **Copy** the `AutocadMcp.bundle` folder from the zip into it (Ctrl+C, then Ctrl+V). Never drag
   it: on the same drive, dragging moves the folder, and a moved folder keeps its old permissions,
   so other users could change the plugin. A copy gets the permissions of Program Files, where
   only administrators can change files.
4. To update it later, delete the old `AutocadMcp.bundle` folder first, then copy the new one.

</details>

### 3. Configure OpenCode

The installed folder contains a configuration template for OpenCode,
`C:\Program Files\Autodesk\ApplicationPlugins\AutocadMcp.bundle\opencode.jsonc`. The installer
doesn't change your OpenCode settings: follow the steps at the top of the template.

1. Copy it to `%USERPROFILE%\.config\opencode\opencode.jsonc`. If that folder already has an
   `opencode.json`, move its settings into the new file, then delete it: OpenCode reads both.
2. In the new file, replace `<ollama-host>` with your Ollama server's address.
3. On a computer with no internet access, stop OpenCode from looking for updates and model lists.
   In a command prompt, run these two commands, then sign out of Windows and back in:
   ```
   setx OPENCODE_DISABLE_AUTOUPDATE 1
   setx OPENCODE_DISABLE_MODELS_FETCH 1
   ```
   With OpenCode's standalone command line instead of the desktop app, the template says what to
   do.

## Check that it works

1. Start AutoCAD and open a drawing.
2. Type `MCPSTATUS`. It shows the plugin's version, and `Connected servers: 0`. AutoCAD's command
   line only shows the last lines: press F2 to see them all.
3. Start OpenCode and ask: **Use the drawing selected in AutoCAD, and describe it.** The assistant
   only works in a drawing you name, or in the selected one when you ask for it.
4. OpenCode asks whether to allow `autocad_use_drawing`, then `autocad_get_drawing_info`: allow
   them.
5. The answer names your drawing, its units and what it contains. `MCPSTATUS` now shows
   `Connected servers: 1`.

## Saving your work

The assistant never saves your drawings. It can write a copy of the drawing it works in to a new
file (`autocad_save_copy`), but never replaces a file that already exists. The drawing itself stays
unsaved: AutoCAD still marks it as changed, and asks whether to save it when you close it. Save it
yourself, as usual.

## Undoing the assistant's changes

Each change the assistant makes is usually one step in AutoCAD's undo list, named **AutoCAD MCP**:
one Ctrl+Z undoes it, Ctrl+Y redoes it. A big change that takes more than about a second, like
deleting thousands of objects, is split into steps of about a second each, so that AutoCAD keeps
answering you meanwhile. So is, rarely, a change where AutoCAD failed on some objects. Undo it with
one Ctrl+Z per step, or choose all its **AutoCAD MCP** steps at once in the list next to AutoCAD's
Undo button. What you do in AutoCAD meanwhile stays in steps of its own.

## Choose what the assistant may do

OpenCode names each tool `autocad_<tool>`, for example `autocad_get_drawing_info`. With the
template, OpenCode asks you before each use of an autocad tool, including tools of later versions.
At that prompt, **Allow always** stops the questions for that tool in the current project.

To decide in advance, add rules after the first one in the `permissions` list of your
`opencode.jsonc`. When several rules match, the last one wins. For example, to allow every tool
that only reads, and never allow one tool:

```jsonc
"permissions": [
  { "action": "autocad_*", "resource": "*", "effect": "ask" },
  { "action": "autocad_get_*", "resource": "*", "effect": "allow" },
  { "action": "autocad_delete_entities", "resource": "*", "effect": "deny" }
]
```

`effect` is `allow`, `ask` or `deny`. Don't put autocad rules in an agent's own `permissions`:
OpenCode applies them last, so they would win over these.

To let the assistant only read drawings, set `"environment": { "AUTOCAD_MCP_READONLY": "1" }` in
the `autocad` server of your `opencode.jsonc`, then restart OpenCode. The assistant then sees only
the tools that read, and the server refuses the others without running them.

## Uninstall

1. Close AutoCAD and OpenCode.
2. In `C:\Program Files\Autodesk\ApplicationPlugins\AutocadMcp.bundle`, double-click
   `uninstall.cmd`, and choose **Yes** when Windows asks to allow changes.
3. Remove the `autocad` part of `mcp.servers` from your `opencode.jsonc`.

The logs stay in each user's `%LOCALAPPDATA%\autocad-mcp\logs`. You can delete that folder.

## Troubleshooting

### Error messages

When something goes wrong, the assistant receives a message that says what happened, and should
tell you. `MCPSTATUS` also lists the last requests that failed in AutoCAD.

| The message starts with | What to do |
|---|---|
| AutoCAD is not running, or the autocad-mcp plugin is not loaded | Start AutoCAD 2026. If it is running, type `MCPSTATUS`: if AutoCAD doesn't know the command, the plugin isn't installed or didn't load. Install it again, and look at the plugin's log. |
| Access to AutoCAD was denied | AutoCAD and OpenCode must both run as administrator, or neither. Start both normally. |
| No drawing is open in AutoCAD | Open a drawing, then ask again. |
| AutoCAD is busy | Finish or cancel the current command (Esc), or close the open dialog, then ask again. |
| AutoCAD did not answer within | AutoCAD may be busy with something long, or not responding. Check the drawing before asking again. |
| AutoCAD did not accept the connection in time | AutoCAD may be closing or not responding. At most 4 servers can connect to one AutoCAD: `MCPSTATUS` shows how many are connected. Close other OpenCode windows. |
| Several AutoCAD instances are running | Close all of them but one. |
| The server uses protocol version, or The AutoCAD plugin is older than this server | The plugin and the server come from different releases. Close AutoCAD and OpenCode, then install one release again. Check that the `command` in your `opencode.jsonc` is the installed `AutocadMcp.Server.exe`. |

If OpenCode doesn't list any autocad tool, check the `command` path in your `opencode.jsonc`. If no
`server-*.log` file was written when OpenCode started, OpenCode didn't start the server.

### Logs

The logs are in `%LOCALAPPDATA%\autocad-mcp\logs`, one file per program and per day:

| File | Written by |
|---|---|
| `plugin-<date>-<process ID>.log` | The plugin, inside AutoCAD. `MCPSTATUS` shows the current one. |
| `server-<date>-<process ID>.log` | Each server that OpenCode starts. OpenCode may start more than one. |

Files older than 7 days are deleted. Your Windows account's ID (SID) and your user folders are
replaced with placeholders, like `%USERPROFILE%`, in the logs and in `MCPSTATUS`.

## Licence

autocad-mcp is released under the [MIT licence](LICENSE). The server includes other open source
software: their licences are in `THIRD-PARTY-NOTICES.txt`, in the zip and in the installed folder.
