# VM smoke test

Run it before each release, on a Windows VM, with the real AutoCAD and OpenCode (TST-08,
[#41](https://github.com/Ximaz/autocad-mcp/issues/41)). It checks what the automated tests can't:
AutoCAD's interface, OpenCode and the model. Then paste the results into the release issue: the
draft release's checklist asks for its link.

Later milestones add their checks after the M1 checks.

## Before you start

You need:

- a VM snapshot with Windows 10 or 11 x64, AutoCAD 2026 and OpenCode (ENV-01,
  [#15](https://github.com/Ximaz/autocad-mcp/issues/15)), where autocad-mcp was never installed;
- no internet access on the VM: only the Ollama server can be reached;
- the release's `autocad-mcp.zip`, from the draft release. Check its SHA-256 as the
  [README](../../README.md#1-download-and-check-the-zip) says;
- a test drawing, saved with a name, with a few entities. Write down its units and how many
  entities of each type it has, to compare with the answers.

Restore the snapshot, then copy the zip and the test drawing to the VM.

## M1 checks

A check passes only if everything under "Must happen" happens.

### 1. Install

Install autocad-mcp and configure OpenCode exactly as the [README](../../README.md#install) says.
Start AutoCAD and open the test drawing.

Must happen:

- `install.cmd` asks for administrator rights, says that autocad-mcp is installed, and removes the
  extracted `autocad-mcp` folder after a key press;
- AutoCAD shows no security prompt about autocad-mcp, and no error on its command line;
- the plugin's log, `%LOCALAPPDATA%\autocad-mcp\logs\plugin-<date>-<process ID>.log`, has
  `Started in ... ms.` and `Listening on autocad-mcp.<user SID>.<process ID>.`

### 2. MCPSTATUS

Type `MCPSTATUS`, then press F2 to see all of it.

Must happen:

- `autocad-mcp plugin <version>` shows the release's version;
- `Pipe: autocad-mcp.<user SID>.<process ID>` ends with AutoCAD's process ID (Task Manager,
  Details tab, `acad.exe`);
- `Connected servers: 0`.

### 3. OpenCode lists the tools

Start OpenCode. In a command prompt, run `opencode mcp list`. With the desktop app, run
`opencode-cli.exe mcp list` from the app's folder: it doesn't add the command to the `PATH`. Then
ask OpenCode: **Which autocad tools can you use?**

Must happen:

- `mcp list` shows `autocad` as `connected`;
- the answer names `get_drawing_info` and `use_drawing`.

### 4. Describe the selected drawing

In OpenCode, ask: **Use the drawing selected in AutoCAD, and describe it.**

Must happen:

- OpenCode asks whether to allow `autocad_use_drawing`, then `autocad_get_drawing_info`. Allow
  each once;
- the answer gives the test drawing's file name and units, and the same entity counts as yours;
- `MCPSTATUS` shows `Connected servers: 1` and `Last failed requests: none`.

### 5. OpenCode before AutoCAD

Close AutoCAD and OpenCode. Start OpenCode only, and ask: **Use the drawing selected in AutoCAD,
and describe it.** Then start AutoCAD, open the test drawing, and ask the same question again in
the same conversation.

Must happen:

- the first answer says that AutoCAD is not running, or that the plugin is not loaded;
- the second answer is right, as in check 4, without restarting OpenCode.

## Results

Copy this into the release issue, and fill it in. The issue is public: write no IP address or
computer name (CONST-00, [#1](https://github.com/Ximaz/autocad-mcp/issues/1)). The logs and
`MCPSTATUS` already hide your Windows SID and user folders.

```
Smoke test (docs/testing/smoke-test.md), M1 checks
Release: <tag>, autocad-mcp.zip SHA-256 <hash>
Windows: <10 or 11>, build <build>, <language>
AutoCAD: 2026, update <update>, <language>
OpenCode: <version>, <desktop app or command line>
Model: <model>

1. Install: <pass or fail>
2. MCPSTATUS: <pass or fail>
3. OpenCode lists the tools: <pass or fail>
4. Describe the selected drawing: <pass or fail>
5. OpenCode before AutoCAD: <pass or fail>

Notes: <anything unexpected, with the log lines>
```
