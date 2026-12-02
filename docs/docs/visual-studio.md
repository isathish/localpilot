---
title: Visual Studio
description: LocalPilot in Visual Studio 2022 and Visual Studio 2026, the local AI coding agent with chat, approvals, edits through the editor with Undo, and right-click Explain and Fix, on Ollama, LM Studio or your own key.
permalink: /docs/visual-studio/
keywords: Visual Studio AI agent, SSMS AI assistant, SQL Server Management Studio extension, Visual Studio 2026 extension, Visual Studio local LLM, Ollama Visual Studio, Copilot alternative Visual Studio, offline AI Visual Studio
---

The **LocalPilot** extension for Visual Studio runs the same agent as VS Code and the `localpilot` CLI, with the same tools, skills, rules, memory, MCP servers, providers and settings, in a chat window inside Visual Studio. The extension bundles the CLI and talks to it over the [Agent Client Protocol](acp.md), so nothing else needs installing except Node.js.

## Install

You need:

- **Visual Studio 2022 version 17.14 or later, or Visual Studio 2026**: Community, Professional or Enterprise, on x64 or Arm64.
- **[Node.js](https://nodejs.org/en/download) 18.17 or newer.** The LTS is recommended (22.13 or newer also reads PDFs). Visual Studio Code's own runtime cannot be used for this.
- **A model.** For example [Ollama](https://ollama.com) with `ollama pull qwen3:8b`, LM Studio, llama.cpp or vLLM, or a cloud key (OpenAI, Claude, Gemini, OpenRouter, Groq and others). LocalPilot finds local servers on their usual ports.

Then install the extension in one of two ways:

- **[Visual Studio Marketplace]({{ site.vs_marketplace }}).** In Visual Studio, open **Extensions > Manage Extensions**, search for **LocalPilot**, choose **Install** and restart Visual Studio.
- **GitHub release.** Download `localpilot-visualstudio-<version>.vsix` from the [latest release](https://github.com/isathish/localpilot/releases/latest), close Visual Studio and double-click the file.

For SQL Server Management Studio 21 and 22, which need a separate package, see [SQL Server Management Studio](#sql-server-management-studio).

## First run

LocalPilot opens by itself, like Copilot Chat: when Visual Studio starts, the **LocalPilot** tab docks next to Solution Explorer, with or without a solution. Close it and it stays closed until the next start; turn **Show the chat when Visual Studio starts** off in **Tools > Options > LocalPilot** to keep it closed. To open it any time:

- **View > LocalPilot Chat**, next to Error List and Output.
- The **LocalPilot Chat** button on the Standard toolbar.
- **Extensions > LocalPilot Chat**.
- <kbd>Ctrl+\</kbd>, <kbd>Ctrl+L</kbd> (the same chord style as Copilot Chat's <kbd>Ctrl+\</kbd>, <kbd>Ctrl+C</kbd>; <kbd>Ctrl+Alt+L</kbd> is Solution Explorer in Visual Studio). Change it in **Tools > Options > Environment > Keyboard** (command `LocalPilot Chat`).

The agent starts in the open solution's folder. **With no solution or folder open**, it starts in `%USERPROFILE%\LocalPilot` and the window says *No folder open: chatting without project files. Open a folder or solution to let LocalPilot edit it.* You can still ask questions. When you then open a solution, an empty chat moves to its folder by itself; a chat that already has messages shows **Start a new chat there**, so nothing is lost.

The strip at the top shows the state (a gold dot while **Starting LocalPilot…**, green **Ready · model**, red when it is not running) and the working folder. Starting and every turn also show in the Task Status Center at the bottom left, where cancelling a turn stops it.

When something needs setting up, a bar under the strip says what is wrong and offers the fix (every problem also has **Help**, which opens this page):

| Problem | Actions |
|---|---|
| Node.js missing or too old | **Download Node.js**, **Restart LocalPilot**, details with every `node.exe` tried |
| The bundled agent is missing | Details; reinstall the extension |
| The model server does not answer, or no models are found | **Start Ollama** (starts Ollama the way VS Code does, or runs `ollama serve`; opens the download page when Ollama cannot be started), **Open settings**, **Retry** |
| The agent stopped | **Restart LocalPilot**, **Open settings**, the agent's last log lines |

The agent's log is in the **Output** window, under **LocalPilot**.

Providers and models come from LocalPilot's own settings (see [Settings](#settings)). If you already use LocalPilot in VS Code or the terminal, Visual Studio uses the same servers, keys and default model.

## Chat

An empty chat shows what LocalPilot does and four suggestions (**Explain this project**, **Find and fix a bug**, **Write unit tests**, **Review my changes**) that send a ready prompt. Type in the box at the bottom and press <kbd>Enter</kbd> to send; <kbd>Shift+Enter</kbd> adds a line. While the agent works, **Send** becomes **Stop** (<kbd>Esc</kbd> also stops).

Context goes with your message:

- **The current file**: the chip above the box names the file in the editor you last used. It is sent with the message while ticked; untick it to leave it out.
- **A selection**: right-click code, **LocalPilot > Ask LocalPilot** (focuses the chat) or **Add Selection to Chat** (stays in the editor).
- **Files**: **Add files** (the paper clip) opens a file picker, **Add File to LocalPilot Chat** in Solution Explorer adds the selected file, and `#file:src/Program.cs` (or `#file:"My Folder/a.md"`) in your message adds a file by its path from the working folder.
- **`@` mentions**: type `@` to list the solution's files and folders (fuzzy: `@prsr` finds `Parser.cs`), plus `@codebase` (the project's structure, imports and the files related to your message), `@workspace` (the file tree), `@git` (status and diff) and a web page (`@https://…`, fetched after your approval). <kbd>Up</kbd>/<kbd>Down</kbd> move, <kbd>Enter</kbd> or <kbd>Tab</kbd> picks, <kbd>Esc</kbd> closes. A file or folder becomes a chip above the box; the others stay in your text and are read when you send.
- **Images**: **Add images** (the picture button) attaches PNG, JPEG, GIF or WebP files, and **Paste image** (<kbd>Ctrl+Shift+V</kbd> in the box) attaches the image on the clipboard, such as a screenshot from <kbd>Win+Shift+S</kbd>. Images go to models that see them; with another model, LocalPilot switches to one that does when your providers have one.

Your messages appear on the right, LocalPilot's answers on the left with a progress line while they stream. The list follows the newest text while the answer streams; scroll up to read and it stays where you are, with **Jump to latest** to catch up (and follow again). Each code block has:

- **Copy**.
- **Insert at cursor**: replaces the selection in the editor you last used, one <kbd>Ctrl+Z</kbd>.
- **Apply to *file***, when the block names a file (```` ```ts src/a.ts ````, a path on the line before it, or a `// src/a.ts` comment on its first line, the same rules as VS Code). LocalPilot works out whether the block is the whole file or a part of it (a part replaces the function it matches), shows the change in Visual Studio's diff viewer (a new file is only confirmed) and writes it after you confirm. The file then waits in **Changes to review** with Diff, Keep and Undo. A part it cannot place offers **Ask LocalPilot to merge it** or **Replace all of *file***. **Apply…** on a block that names no file asks for the active file or a file you pick.

**Slash commands**: type `/` in the box to list the commands LocalPilot offers (`/compact`, `/cost`, `/context`, `/clear`, `/mode`, `/model`, `/skills`, `/memory`, your skills and custom commands…). <kbd>Up</kbd>/<kbd>Down</kbd> move, <kbd>Enter</kbd> or <kbd>Tab</kbd> picks, <kbd>Esc</kbd> closes. A picked command becomes a chip in front of the box: type its input (for example what `/compact` should keep) and press <kbd>Enter</kbd>. `/cost` and the other reports answer at once, without a model request. They work as in the terminal.

Below the answer you see:

- **Thinking**: the model's reasoning, collapsed. Click it to expand.
- **Steps**: one row per tool call (*Read Program.cs*, *Edit Program.cs*, *$ dotnet build*…) with a status icon and Waiting / Running / Done / Failed. Expand a row for the output, or use the open button to open its file. A command's output streams while it runs; when it ends the row shows its exit code and, for a test run, the passed and failed counts (the failing tests head the output), with **Re-run**, which asks the agent to run it again.
- **Usage**: a line under each answer with the tokens in and out, the cost (for priced cloud models), the time and the model. `~` marks an estimate.
- **Prepared plan**: in Plan mode, the checklist is saved to `.localpilot/plans/` and shown as a card. **Build** switches to Agent mode and runs it (independent steps in parallel), **Open plan** opens the file.
- **Workers**: in Multitask mode, or when the agent hands work to parallel subagents, a panel above the box shows one lane per worker: what it works on, what it is doing now, and **Stop** for that worker alone.
- **Tasks**: the agent's checklist, above the box, with how many are done, updated as it works.
- **Changes to review**: every file the agent wrote (see [Edits and Undo](#edits-and-undo)).
- **Notes**: compaction, notes saved to memory, a fallback model answering, a model request being retried, a spending limit, and self-healing's progress (one note per problem, updated in place).
- **Errors** have **Retry**, which sends the message again, and **Retry with**, which switches the chat to the model you pick and sends it again.

Below the box are **Mode** (**Agent** reads, edits and runs commands; **Ask** gives read-only answers; **Plan** is read-only and writes a plan; **Debug** reproduces a bug and proves the fix; **Multitask** splits work across background workers; **Auto** lets each message pick its mode and says which and why; the specialists **Architect**, **Review**, **Test**, **Refactor**, **Explain**, **Terminal** and **Project** add their playbook to the mode they run in, see [Agent modes](agent-modes.md)) and **Model** (any model of your providers, for this chat).

**While LocalPilot works** you can keep typing. <kbd>Enter</kbd> (or **Send**) adds your message to the running turn: the agent reads it at its next step, and it appears in the conversation marked *Added while LocalPilot worked*. <kbd>Alt+Enter</kbd> (or **After turn**, next to **Stop**) sends it after the turn instead, as its own message. Waiting messages are listed above the box with **Edit** (back into the box) and **Remove**; a message the agent had no step left to read goes out after the turn, and **Stop** puts everything still waiting back in the box. A slash command typed during a turn always waits for the turn to end.

**Context**: the strip at the top shows how full the model's context window is, with **Compact** (summarizes older messages, as `/compact`), and the chat's tokens and cost so far.

**Checkpoints** (top right, next to **Chats**) lists your messages, newest first. Every message is a checkpoint: **Restore** puts the files back and rewinds the conversation to before it, **Files** puts only the files back, **Chat** rewinds only the conversation. A restore asks first, and the message goes back in the box so you can change it and send it again. Files come back from the git checkpoint LocalPilot records for each turn in a repository (commands' changes included), otherwise from the agent's snapshots of the files it edited.

**Chats** (top right) lists the chats of this folder, newest first, from the same store as the CLI and VS Code. Pick one to reopen it with its messages, **Rename** it, **Delete** it (after a confirmation), or choose **New chat**. The search box filters by title and, from two characters on, searches the messages too, showing the matching line. The star marks a favourite, listed first (VS Code shows it pinned), and **Export** saves the chat as a Markdown file and opens it. With an older LocalPilot CLI that cannot list chats, the list shows the chats started from Visual Studio in this folder, without Rename and Delete. Chats are saved like CLI sessions, so `localpilot -r` in the same folder and VS Code's history (marked **CLI**) list them too.

The window's toolbar has **New chat**, **Stop**, **Restart LocalPilot**, **Move Chat** and **LocalPilot Settings** (the gear). Everything works from the keyboard: <kbd>Tab</kbd> moves through the window, underlined letters are access keys (<kbd>Alt+S</kbd> sends), and every icon button has a name for screen readers.

## Approvals

Nothing is changed without asking. Before an edit, a command, a network call or an MCP tool, an approval card appears in the chat with what the agent wants to do (a diff of the edit, the command line…) and:

- **Allow once**: this action only.
- **Allow for this chat**: this kind of action (edits, commands, network, MCP) for the rest of the chat. Not offered for deletes, destructive commands or approvals your organization's policy makes mandatory.
- **Deny**: the agent is told you declined and continues without it.

**Stop** while a card is open answers it as cancelled. Your organization's LocalPilot policy still applies, and a kind set to `never` in your settings stays refused. To approve everything without asking, add `--yes` to **Extra CLI arguments** (not recommended).

## Edits and Undo

The agent reads and writes files through Visual Studio, not behind its back:

- **Reads** see your unsaved changes: if a file is open with edits you have not saved, the agent reads the editor's text.
- **Writes** go through the editor: the file is opened (unless you turn that off), its text is replaced as one edit and saved. <kbd>Ctrl+Z</kbd> in that file undoes the agent's change, and source control, the solution and the Error List see it like any edit.
- **New files** are created on disk and opened (unless you turn that off).

**Changes to review** lists every file the agent wrote, with:

- **Diff**: Visual Studio's diff viewer, the file before the agent's first edit against the file now.
- **Keep**: accept the change and take the file off the list.
- **Undo**: put the file back the way it was before the agent changed it (through the editor, so <kbd>Ctrl+Z</kbd> brings the change back); a file the agent created is deleted.
- **Keep all** / **Undo all** for every file at once (Undo all asks first).

In the editor, a file that is still in Changes to review shows what changed:

- The lines the agent added or changed are highlighted until you keep or undo the change. The color is **Highlighted Written Reference** in Tools > Options > Environment > Fonts and Colors.
- The editor's bottom bar, next to the line and column, says how many lines changed, with **Diff**, **Keep** and **Undo**.

Both can be turned off in Tools > Options > LocalPilot.

Commands the agent runs (`dotnet build`, `dotnet test`, `npm test`…) run in the solution folder on your machine, after your approval.

## Context menu commands

Right-click in the editor and open **LocalPilot**, or right-click a file in Solution Explorer:

| Command | Where | What it does |
|---|---|---|
| **Ask LocalPilot** | editor | Attaches the selected lines (or the whole file when nothing is selected) to the chat box and focuses it; type your question and send. |
| **Add Selection to Chat** (<kbd>Ctrl+\</kbd>, <kbd>Ctrl+'</kbd>) | editor | The same, but focus stays in the editor so you can collect several pieces. |
| **Complete Here** (<kbd>Ctrl+\</kbd>, <kbd>Ctrl+Enter</kbd>) | editor | The completion model writes what comes next at the cursor (the same request as VS Code's gray-text completions) and it is inserted as one edit: <kbd>Ctrl+Z</kbd> takes it out. Mid-line it adds one line and stops before the text after the cursor. |
| **Edit with LocalPilot...** (<kbd>Ctrl+\</kbd>, <kbd>Ctrl+I</kbd>) | editor | Describe a change ("add error handling", "convert to async/await"). LocalPilot rewrites the selected lines, or 15 lines on each side of the cursor, opens the change in the diff viewer and asks before applying it. The edit goes through the editor and joins Changes to review, so **Undo** puts the file back. |
| **Explain Selection**, **Fix Selection**, **Refactor Selection**, **Generate Tests**, **Generate Docs** | editor | Sends the selected code (or the file) to the chat with VS Code's prompt for the task. Explain changes nothing; the others edit files, so a chat in Ask or Plan mode switches to Agent mode first. |
| **Explain with LocalPilot** | editor, Solution Explorer | Asks the agent to explain the file and how it fits into the project, without changing anything. |
| **Fix Errors with LocalPilot** | editor, Solution Explorer | Asks the agent to fix the file's errors and warnings. Extensions cannot read the Error List, so the agent builds or type-checks the project to see them, fixes them and builds again to confirm. |
| **Add File to LocalPilot Chat** | Solution Explorer | Adds the file to the chat box. |
| **LocalPilot Chat** | editor | Opens the chat. |

The shortcuts are scoped to the text editor; change them in Tools > Options > Environment > Keyboard (search for `LocalPilot`).

**CodeLens.** In languages whose CodeLens lists methods (C#, Visual Basic), a **LocalPilot** CodeLens sits above each method and constructor. Click it for **Explain**, **Fix**, **Edit...**, **Generate tests**, **Generate docs** and **Add to chat** on that method. CodeLens must be on (Tools > Options > Text Editor > All Languages > CodeLens).

**Generate Commit Message with LocalPilot** (<kbd>Ctrl+\</kbd>, <kbd>Ctrl+G</kbd>, in the Extensions and Tools menus) writes a commit message for the solution's repository, in one model call: for the staged changes, or for all changes when nothing is staged, following the commit rules in your project's instruction files (Conventional Commits otherwise). Git Changes has no API for extensions, so the message is copied to the clipboard and shown: paste it into the commit box.

What Visual Studio does not let an out-of-process extension do, and what LocalPilot does instead:

| VS Code | Visual Studio |
|---|---|
| Gray-text completions as you type | **Complete Here** on a shortcut. Visual Studio's inline suggestions have no API for extensions. |
| Light-bulb actions (<kbd>Ctrl+.</kbd>) | The **LocalPilot** CodeLens and the editor's **LocalPilot** menu. There is no light-bulb API for out-of-process extensions. |
| Inline chat box in the editor | **Edit with LocalPilot...** asks in a dialog and shows the result in the diff viewer. |
| Fix a problem from the Problems panel | **Fix Errors with LocalPilot**: extensions cannot read the Error List, so the agent builds to see the errors. |
| Commit message in the Source Control box | **Generate Commit Message** copies it for Git Changes. |

## Native Visual Studio integration

LocalPilot also uses Visual Studio's own menus, toolbars and windows, so you can work with it without opening the chat first.

| Where | What you get |
|---|---|
| **View > Toolbars > LocalPilot** | A toolbar whose first button shows what the agent is doing and the current model, for example **LocalPilot: Working… (qwen3:8b)**, **LocalPilot: Waiting for your approval** or **LocalPilot: Not running**. Click it to open the chat, where the approval card or the setup bar is waiting. The toolbar also has **LocalPilot Chat**, **Ask LocalPilot**, **Add Selection to Chat**, **New Chat**, **Stop**, **Restart LocalPilot** and **LocalPilot Settings**. |
| Solution Explorer: the solution, a project or a folder | **LocalPilot > Ask LocalPilot** adds the node to the chat box and focuses it. **Explain with LocalPilot** asks for an overview of the solution, project or folder without changing anything. **Add to LocalPilot Chat** adds the node and keeps focus in Solution Explorer. When several nodes are selected, the command uses the one you right-clicked: out-of-process extensions only receive the active selection. |
| Document tab (right-click) | **LocalPilot > Add File to LocalPilot Chat** and **Explain with LocalPilot** for the document in that tab. |
| Task Status Center (bottom left) | **Starting LocalPilot** and each turn (**LocalPilot is working**). While an approval card is open, the entry says **Waiting for your approval:** and what the approval is for. Cancelling the entry stops the turn. |
| **Output > LocalPilot** | The agent's log, with times: each start (Node.js, CLI and folder), when a turn starts or ends, approvals, and errors. |
| **Extensions > What's New in LocalPilot** | Opens the release notes. After an update, the first chat shows a one-line notice. The last version you ran is stored in `%LOCALAPPDATA%\LocalPilot\visualstudio-version.txt`; nothing is sent anywhere. |
| Feature Search (<kbd>Ctrl+Q</kbd>) | Finds LocalPilot's commands by name (type `LocalPilot`) and its settings in Tools > Options. |

Visual Studio's own status bar, InfoBars (yellow bars above the editor) and Error List are not available to out-of-process extensions in Visual Studio 2022 17.14 or Visual Studio 2026 (the VisualStudio.Extensibility SDK up to 18.12 has no API for them). That is why the agent's state appears on the LocalPilot toolbar and in the Task Status Center, an open approval brings the chat forward without taking focus, and **Fix Errors with LocalPilot** builds the project to see the errors. All icons are Visual Studio image monikers, which follow the color theme, including the high-contrast themes.

### Keyboard shortcuts

Every LocalPilot command can be given a shortcut in **Tools > Options > Environment > Keyboard**: type `LocalPilot` in **Show commands containing**. The commands are:

| Command | Default shortcut |
|---|---|
| LocalPilot Chat | <kbd>Ctrl+\</kbd>, <kbd>Ctrl+L</kbd> |
| Ask LocalPilot (selection; Solution Explorer node) | none |
| Add Selection to Chat | <kbd>Ctrl+\</kbd>, <kbd>Ctrl+'</kbd> |
| Complete Here | <kbd>Ctrl+\</kbd>, <kbd>Ctrl+Enter</kbd> |
| Edit with LocalPilot... | <kbd>Ctrl+\</kbd>, <kbd>Ctrl+I</kbd> |
| Generate Commit Message with LocalPilot | <kbd>Ctrl+\</kbd>, <kbd>Ctrl+G</kbd> |
| Add File to LocalPilot Chat / Add to LocalPilot Chat | none |
| Explain with LocalPilot | none |
| Fix Errors with LocalPilot | none |
| New Chat, Stop, Restart LocalPilot | none |
| LocalPilot Settings | none |
| What's New in LocalPilot | none |

Out-of-process extensions cannot set a command's canonical name, so Visual Studio names these commands itself. If `LocalPilot` finds nothing, search for the command's display name from the table.

## Settings

**View > LocalPilot Settings** (also in the Tools and Extensions menus, the gear in the LocalPilot window's toolbar, and **Open settings** in the setup bar) opens LocalPilot's settings as a document tab, with the same sections as VS Code's Settings page. Each change goes through the bundled CLI, so it is saved where the CLI and VS Code read it (`~/.localpilot/config.json`, the encrypted secret store, the MCP server files):

| Section | What you can do |
|---|---|
| **Dashboard** | Runs (done, stopped, failed), tokens, model calls, cost (cloud calls without a known price are counted as unpriced) and tool calls over the last 30 days, and the models you used most |
| **Providers** | Every provider, showing whether it is reachable, how many models it has, how long it took to answer and the state of its key. **Test**, **Enable** or **Disable**, **Save key** (the field is masked and copy, cut and undo are off; the key goes to the encrypted secret store and is never shown again), **Remove key**, **Remove**, and **Add and test** from a preset or a URL, with an optional key |
| **Models** | All models of your providers, with **Set as default**. **Download** an Ollama model (for example `qwen3:8b`) with a progress bar and **Cancel**, or **Start Ollama** |
| **Model gallery** | Search the Ollama library, Docker Hub's `ai/` models and GGUF models on Hugging Face; **Versions** lists a model's sizes and quantizations with a **Download** button for each runtime that can install it (Ollama, Docker Model Runner, LM Studio), with progress below |
| **Agent & approvals** | The **Careful**, **Balanced** and **Autonomous** presets, a level for each kind of action (Ask, Allow, Block, and Allow safe commands for the terminal), **Destructive commands always ask**, **Max steps per message** (5 to 500), **Use memory notes** and local usage recording. These are your LocalPilot settings, shared with the CLI and VS Code. What your organization's policy locks is shown and cannot be changed. Inside Visual Studio every action still shows an approval card, and Block stays refused |
| **Skills & subagents** | Installed skills (built-in, yours, the project's and your organization's) with **Enable** / **Disable** (the skill stays on disk), **Open** its `SKILL.md`, and **Delete** for your own; the subagents the agent can delegate to |
| **MCP servers** | Servers from your file, the project's `.mcp.json`, settings, plugins and your organization, each with its transport. **Enable**, **Disable** or **Remove** the ones in your file or the project, **Sign in** to a remote server in your browser, and **Add server** from a command line or URL, in your file or the project's `.mcp.json` |
| **Secrets** | Where the store is and how it is protected. Each secret shows what uses it and when it changed, with **Replace** (masked) and **Delete** (after a confirmation), and **Store** adds a new one. Values are never shown |
| **Memory & history** | The instruction files in force and the memory notes, with **Edit** (opens the note in the editor) and **Delete**, and **Write a note** for this project or every project. Chats are managed from **Chats** in the LocalPilot window |
| **Advanced** | LocalPilot and Node.js versions, the agent's path, the settings, MCP and log files (with **Open**) and where the secret store is. Also **Restart LocalPilot** |

**Tools > Options > LocalPilot** keeps what Visual Studio needs to start the agent:

| Setting | Default | What it does |
|---|---|---|
| **Node.js path** | empty | `node.exe` (or its folder) to run LocalPilot with. Empty: Node.js 18.17 or newer is found on `PATH` and in the usual install folders (nodejs.org installer, nvm-windows, Volta, fnm, Scoop, Chocolatey). |
| **Extra CLI arguments** | empty | Added after `--acp`, for example `-m ollama/qwen3:8b`, `--no-mcp`, `--trust-workspace` or `--data-dir D:\lp`. **Restart LocalPilot** to apply. |
| **Default mode** | Agent | The mode a new chat starts in. |
| **Show the chat when Visual Studio starts** | on | Open the chat next to Solution Explorer at startup, with or without a solution. |
| **Open edited files in the editor** | on | Edits go through the editor (with Undo) by opening each file the agent changes. Off: files that are not open are written on disk. |
| **Highlight the lines LocalPilot changed** | on | Highlight the added and changed lines of files still in Changes to review. |
| **Show the review bar in edited files** | on | The line count with **Diff**, **Keep** and **Undo** in the editor's bottom bar. |
| **Show the LocalPilot CodeLens** | on | The **LocalPilot** CodeLens above methods. |
| **Preview Edit with LocalPilot in the diff viewer** | on | Open the proposed change in the diff viewer before **Edit with LocalPilot** asks to apply it. |

Complete Here, Edit with LocalPilot and Generate Commit Message use the models of your LocalPilot settings: completions go to the completion model (`inlineCompletion.model`, else the smallest code model that fits your machine), the others to the default model. Because you run them yourself, one request at a time, Complete Here may use a cloud model when that is what routing picks; VS Code's gray text never does unless you choose one for it.

### Chat position and appearance

**Tools > Options > LocalPilot > Chat position and appearance** decides where the chat opens and how it looks. Changes apply to the open chat at once, and colours always come from your Visual Studio theme (Light, Dark, Blue and High Contrast).

| Setting | Default | What it does |
|---|---|---|
| **Chat position** | Beside Solution Explorer | Where the chat opens: **Beside Solution Explorer** (a tab in its group), **Right of the Editor** or **Left of the Editor** (a pane of its own), **Bottom, with Output and Error List**, **Editor Tab** or **Floating Window**. Changing it moves an open chat. |
| **Density** | Comfortable | **Compact** tightens the space around messages, cards and the message box. Shared, see below. |
| **Text size** | Default | **Small** and **Large** use Visual Studio's 90% and 111% environment font sizes, so they follow Tools > Options > Environment > Fonts and Colors. Applies to the chat and LocalPilot Settings. Shared. |
| **Motion** | System | **System** animates the progress bar while LocalPilot writes, unless Windows has animations turned off; **Reduced** shows a still bar. Shared. |
| **Chat font** | empty | A font family for the chat. Empty uses Visual Studio's environment font. |
| **Code font** | Cascadia Mono, Consolas, Courier New | The font of code blocks and step output. Set it to your editor font to match the editor. |
| **Message width** | Full | **Readable** (about 100 characters) and **Narrow** (about 75) centre the conversation, which helps when the chat is an editor tab. |
| **Show suggestions on the welcome screen** | on | The **Try** list on an empty chat. |
| **Tool steps** | Collapsed | **Expanded** shows each step's output, **Hidden** shows only answers, approvals and notices. |
| **Compact message box** | off | The message box starts one line high. |
| **Accent colour** | Subtle | **Accent** outlines your messages in the theme's accent colour. Pending approvals always use it. |
| **Rounded corners** | off | Rounds messages, code blocks, approvals and the message box. |

**Density**, **Text size** and **Motion** are LocalPilot's shared `appearance.density`, `appearance.textSize` and `appearance.motion` settings. The agent reads them as the CLI does: `~/.localpilot/config.json` first, then VS Code's `localpilot.appearance.*` user settings. Each time the agent starts, Visual Studio compares its values with the agent's: a value you changed in Visual Studio since the last start is saved to `config.json` (so SSMS and the CLI get it), and a value changed elsewhere is taken into Tools > Options. VS Code itself reads only its own settings, so a change made in Visual Studio does not reach VS Code, and once `config.json` has a value it wins over VS Code's for Visual Studio and SSMS. With a CLI older than this release, Visual Studio keeps its own values.

**Moving the chat.** **Window > Move LocalPilot Chat To** (next to **Reset Window Layout**, and in the **Extensions > LocalPilot** menu) and the chat toolbar's **Move Chat** button move the chat to any of the positions above and save it as **Chat position**. **Reset Chat Position** puts it back beside Solution Explorer. You can still drag the window anywhere, and Visual Studio remembers where you leave it.

How it works: the out-of-process VisualStudio.Extensibility API fixes a tool window's default position when the extension is built and has no call to dock or float a window that is open. Each position is therefore its own LocalPilot window (with the same chat inside), and moving the chat closes one and opens another. Visual Studio remembers where you drag each of them, so a position you dragged elsewhere earlier opens where you left it. **Window > Reset Window Layout** resets them all.

Anything the page does not cover is in `%USERPROFILE%\.localpilot\config.json` (**Open settings file** in Advanced). The keys are listed in [Terminal & CLI](terminal-and-cli.md#settings). After a change that affects how the agent starts, press **Restart LocalPilot**.

## SQL Server Management Studio

SQL Server Management Studio (SSMS) is built on the Visual Studio shell, but it cannot use the Visual Studio extension. SSMS loads only classic in-process VSSDK packages. The Visual Studio extension is an out-of-process VisualStudio.Extensibility extension: SSMS's `VSIXInstaller.exe` passes that kind of package to the Visual Studio Installer, which does not recognize SSMS and rejects it (`UnsupportedProduct`). LocalPilot therefore ships a second, in-process package for SSMS, **LocalPilot for SQL Server Management Studio**, with the same bundled agent and the same settings.

| SSMS | Visual Studio shell | LocalPilot |
|---|---|---|
| **SSMS 22** (22.x, current) | Visual Studio 2026 (18.x), 64-bit, x64 and Arm64 | `localpilot-ssms-<version>.vsix` |
| **SSMS 21** (21.x) | Visual Studio 2022 (17.14), 64-bit | `localpilot-ssms-<version>.vsix` |
| SSMS 20 and earlier | Visual Studio 2017 Isolated Shell, 32-bit | Not supported |

Microsoft does not support third-party extensions in SSMS. SSMS does not block them, but it has no Marketplace and no **Manage Extensions**, and Microsoft's feedback site closes issues about third-party extensions without investigation. Report LocalPilot problems on [GitHub](https://github.com/isathish/localpilot/issues) instead.

### Install in SSMS

You need [Node.js](https://nodejs.org/en/download) 18.17 or newer and a model, the same as in Visual Studio (see [Install](#install)).

1. Download `localpilot-ssms-<version>.vsix` from the [latest release](https://github.com/isathish/localpilot/releases/latest). The Visual Studio Marketplace does not deliver extensions to SSMS.
2. Close SSMS.
3. Install the package with SSMS's own `VSIXInstaller.exe`. Double-clicking the file opens Visual Studio's installer, not SSMS's.
   - **SSMS 22**, from a command prompt opened with **Run as administrator**:
     `"C:\Program Files\Microsoft SQL Server Management Studio 22\Release\Common7\IDE\VSIXInstaller.exe" /admin localpilot-ssms-<version>.vsix`
   - **SSMS 21**:
     `"C:\Program Files\Microsoft SQL Server Management Studio 21\Common7\IDE\VSIXInstaller.exe" localpilot-ssms-<version>.vsix`

   If you installed SSMS somewhere else, use the `Common7\IDE` folder of that installation.
4. Start SSMS and open **View > Other Windows > LocalPilot Chat** or **Tools > LocalPilot Chat**, or press <kbd>Ctrl+\</kbd>, <kbd>Ctrl+L</kbd>.

To remove LocalPilot, run the same `VSIXInstaller.exe` with `/uninstall:LocalPilot.Ssms.4b62db89-7292-4122-bd47-0337c6489160` (add `/admin` for SSMS 22).

### Use it in SSMS

Right-click in a query window:

| Command | What it does |
|---|---|
| **Explain Query with LocalPilot** | Sends the selection, or the whole query when nothing is selected, and asks the agent to explain it step by step. The answer points out anything that could be slow or wrong and what to check in the execution plan. The agent is told not to run the query or change files. |
| **Add Query to LocalPilot Chat** | Puts the selection, or the whole query, in the chat box so you can type your own question. |

Both commands include the query window's **server and database**, read from the window's title, and the kind of server: SQL Server, Azure SQL Database, Azure SQL Managed Instance, Azure Synapse Analytics or SQL in Microsoft Fabric. SSMS has no public API for a query window's connection, and LocalPilot does not use SSMS's private assemblies. If a database name contains a dot, the title cannot be split reliably and the database may be reported wrongly. A window that is not connected is sent as "not connected". Query results and credentials are never sent.

The chat window works like the Visual Studio chat ([Chat](#chat), [Approvals](#approvals), [Edits and Undo](#edits-and-undo)):

- **Status strip**: whether LocalPilot is starting, working or ready, with the model, and the working folder (click it to open the folder). **Chats** lists the chats in this folder: open one, or **Rename** and **Delete** it. **New chat**, **LocalPilot Settings** (the gear) and **Restart** are next to it.
- **Setup bar**: a missing Node.js (**Download Node.js**, **Restart LocalPilot**), a model server that does not answer or no models (**Start Ollama**, **Open settings**, **Retry**), and an agent that stopped (**Restart LocalPilot**, **Open settings**, with the agent's last log lines under **Details**).
- **Welcome**: an empty chat offers four T-SQL starters: write a query, explain the query in your window, tune a slow query, review a script before it runs in production.
- **Composer**: <kbd>Enter</kbd> sends, <kbd>Shift+Enter</kbd> adds a line and <kbd>Esc</kbd> stops. The query window you are working in is a chip (its query or selection, with its server and database) that goes with your message; clear its check box to leave it out. **Add files** and **Add the query** add more chips, and `#file:path` adds a file. Type `/` for LocalPilot's commands (`/compact`, `/cost`, `/mode`, your skills…): <kbd>Up</kbd> and <kbd>Down</kbd> move, <kbd>Enter</kbd> or <kbd>Tab</kbd> picks, <kbd>Esc</kbd> closes. The mode and model pickers are under the box.
- **Answers**: every code block has **Copy**, **Insert** and **Apply**. **Insert** puts the code at the cursor of the active query window, replacing its selection, as one Undo step. **Apply** writes the block to the file it names, or, when it names none, to the active query window or a file you pick. SSMS's own diff viewer shows the change first and nothing is written until you confirm. In a query window, <kbd>Ctrl+Z</kbd> takes it back. An answer that ends in an error has **Retry**, and the conversation follows a streaming answer until you scroll up, then shows **Jump to latest**.
- **Approvals**: a card with **Allow once**, **Allow for this chat** and **Deny** (<kbd>Alt+A</kbd>, <kbd>Alt+C</kbd>, <kbd>Alt+D</kbd>). The window comes forward, without taking the keyboard, when an approval waits.
- **Changes to review**: every file the agent wrote, with **Diff** (SSMS's diff viewer, against the text from before the agent's first change), **Keep** and **Undo**, plus **Keep all** and **Undo all**. A file that is open in SSMS is changed in its window as one Undo step, so <kbd>Ctrl+Z</kbd> there works too.

The agent cannot run queries itself: run the query in SSMS and paste the results or messages into the chat if you want them discussed. The window uses SSMS's colours, fonts and icons, and follows the Light, Dark and Blue themes. Every button has a name and a tooltip for screen readers, and the status, setup bar and approval cards are announced when they change.

**LocalPilot Settings** (**View > Other Windows**, **Tools > LocalPilot**, the gear in the chat, or **Open settings** in the setup bar) opens a tab with the sections of the Visual Studio and VS Code Settings page: **Dashboard**, **Providers** (Test, Enable and Disable, API keys, Add, Remove), **Models** (Set as default, downloads with progress and Cancel, Start Ollama), **Model gallery**, **Agent & approvals**, **Skills & subagents**, **MCP servers**, **Secrets**, **Memory & history** and **Advanced**. API keys and secrets are typed in password boxes and go straight to LocalPilot's encrypted store. **Tools > LocalPilot** also has **New Chat**, **Stop** and **Restart LocalPilot**, which you can bind to keys in **Tools > Options > Environment > Keyboard** (search for `LocalPilot.`).

### SQL commands

The **LocalPilot SQL** menu is in the query window's right-click menu and in **Tools**. LocalPilot never runs your queries: SQL it writes is inserted for you to review and run.

| Command | What it does |
|---|---|
| **Write SQL with LocalPilot…** | Asks what you want in plain words. The answer's T-SQL is inserted at the cursor of the query window, as one Undo step, under a `-- LocalPilot:` comment that says to review it. A script that changes data or schema gets a `-- WARNING` line. If no query window is open, use **Insert** on the code block in the chat. |
| **Optimize Query** | Suggests rewrites and indexes (`CREATE INDEX` with key and `INCLUDE` columns), each with its reason and trade-off, and shows the rewritten query. |
| **Explain Execution Plan** | In a plan's XML (right-click a graphical plan, then **Show Execution Plan XML…**, or open a `.sqlplan` file as XML), explains that plan, estimated or actual. In a query window, LocalPilot asks the server for the **estimated** plan with `SET SHOWPLAN_XML ON`, which compiles the query without running it. It does this only for a read-only `SELECT`. LocalPilot sends a summary: costliest operators, warnings, missing indexes, and estimated against actual rows. |
| **Explain Error…** | In SSMS's **Messages** tab, press <kbd>Ctrl+A</kbd> and <kbd>Ctrl+C</kbd>, then run the command. The box is filled in from the clipboard when it holds a SQL Server error. The query goes with it, numbered by line, and `[Batch Start Line n]` is mapped to the window's line. |
| **Format SQL** | Reformats the selection, or the whole query, through the model. LocalPilot replaces the text only if the result has exactly the same tokens (identifiers, literals, comments and order; only whitespace and keyword case may change) and the text was not edited meanwhile. Undo reverts it. |
| **Database Object…** | Lists the database's tables, views, procedures and functions to filter and pick. The object is preselected from the name selected in the query window, or from Object Explorer's selection when Object Explorer is active and its node exposes its name (best effort). Then choose **Explain**, **Document** or **Generate tSQLt tests** (in the chat, with the object's columns, keys, indexes and source), or **Generate SELECT** / **Generate INSERT**, which LocalPilot writes from the metadata without a model and inserts into the query window. |

**Schema context.** With your consent, Optimize, Explain Plan, Explain Error, Write SQL and the object actions attach the schema of the objects the query names: columns and types, primary and foreign keys, indexes and approximate row counts. Write SQL fills up with the database's other tables and views. Schema is read from the catalog views (`sys.objects`, `sys.columns`, `sys.indexes`, `sys.foreign_keys`, `sys.partitions`, `sys.sql_modules`) and never includes table data. By default it is attached only when the chat's model runs on your machine or network. For a cloud model, the chat says it was left out.

**How LocalPilot reads the database.** LocalPilot opens its own connection to the query window's server and database with .NET Framework's SqlClient. It does not reuse SSMS's connection, because SSMS has no public API for that.
- **Windows authentication**, as the user SSMS runs as, uses integrated security.
- **SQL Server login:** LocalPilot asks for the password once. It keeps the password in memory until SSMS closes, and never saves it or sends it to a model.
- **Microsoft Entra ID** and **Windows authentication as another user** (`runas /netonly`) are not supported for this connection. The SQL commands still work, without schema or estimated plans.

Every statement LocalPilot sends:
- passes a read-only check, so it must be a `SELECT` with no keyword that could write, run code or change the session;
- runs in a transaction that is always rolled back;
- has a timeout and a row cap.

The only exceptions are the two `SET SHOWPLAN_XML` statements around an estimated plan.

**Tools > Options > LocalPilot > SQL**:

| Setting | Default | Meaning |
|---|---|---|
| **Allow read-only database queries** | True | False: LocalPilot never connects to a database. No schema context, no estimated plans, and no **Database Object…**. |
| **Schema in prompts** | `LocalModelsOnly` | `Off`, `LocalModelsOnly` (only for a model on this machine or network; an unknown model counts as cloud), or `Always`. |
| **Query timeout (seconds)** | 10 | Connection and command timeout. |
| **Most objects in schema context** | 40 | Tables and views in one prompt; the ones the query names come first. |
| **Most schema characters** | 24000 | The longest schema text in one prompt. |
| **Encrypt connection** / **Trust server certificate** | True / False | As in SSMS's connection dialog. Turn on **Trust server certificate** only for a development server you trust that has a self-signed certificate. |

What SSMS does not let LocalPilot do through a public API:
- read the **Messages** or **Results** tabs, so you copy the errors;
- use the query window's own connection;
- add items to **Object Explorer**'s right-click menu.

Community extensions do these through SSMS's private assemblies (`SqlWorkbench.Interfaces`, `SQLEditors`), which Microsoft marks as unsupported and which change between SSMS versions.

**Tools > Options > LocalPilot > Chat position and appearance** has **Chat position** (**Docked**, **Bottom, with the Output window**, **Document tab** or **Floating window**), the shared **Density**, **Text size** and **Motion** (kept in step with `~/.localpilot/config.json` as in Visual Studio), **Chat font**, **Code font**, **Message width**, **Tool steps** (shown or hidden), **Compact message box**, **Accent colour** and **Rounded corners**. **OK** applies them to the open chat. SSMS moves the chat's own window: **Window > Move LocalPilot Chat To** docks it, tabs it with Output, makes it a document tab or floats it, and **Reset Chat Position** docks it beside Solution Explorer again. SSMS remembers where you drag it. The SSMS chat has no animations, so **Motion** only matters for the other editors.

**Tools > Options > LocalPilot > General** has **Node.js path**, **Extra CLI arguments** and **Default mode** (`agent`, `ask` or `plan`), with the same meaning as in Visual Studio, plus **Open edited files** (off by default, because in SSMS a `.sql` file opens in a new query window) and **Show the chat for approvals**. The agent works in the open solution's folder, or in `%USERPROFILE%\LocalPilot` when none is open, which is the usual case in SSMS. Providers, models, approvals and MCP servers are shared with the CLI, VS Code and Visual Studio through `~/.localpilot/config.json`, so a change on any of their Settings pages, or with `localpilot` in a terminal, applies here too. The agent's log is in **Output > LocalPilot**.

### Native SSMS integration

SSMS runs LocalPilot in process, so it also uses SSMS's status bar, InfoBars and Error List:

| Where | What you get |
|---|---|
| Status bar | **LocalPilot: Ready (model)**, **Working…**, **Waiting for your approval** or **Not running**, with the standard animation while the agent starts or works. The text is written only when the state changes. The status bar cannot be clicked, so use the toolbar's status button to open the chat. |
| **View > Toolbars > LocalPilot** | A status button that opens the chat, plus **LocalPilot Chat**, **Explain Query**, **Add Query to Chat**, **Fix Errors with LocalPilot**, **New LocalPilot Chat**, **Stop LocalPilot**, **LocalPilot Output** and **LocalPilot Options**. |
| InfoBars | A setup problem (Node.js missing, the agent stopped, no models) shows a bar on the chat window with **Download Node.js**, **Restart LocalPilot** or **Retry**, **Options** and **Show log**. An approval that waits while the chat is hidden shows a bar above the documents with **Review in the chat**. After an update, a bar says **LocalPilot was updated to …** with a **What's new** link. A bar you close stays closed until the problem or the approval changes. |
| Error List | Right-click it and choose **Fix Errors with LocalPilot**. The errors and warnings of the active query (or every row, when the active query has none) go to the chat with the query's text. |
| Document tab | **Explain Query with LocalPilot** and **Add Query to LocalPilot Chat** on a query's tab. |
| Task Status Center | **LocalPilot is working** while a turn runs, with **Waiting for your approval:** while an approval is open. Cancelling it stops the turn. |
| **Output > LocalPilot** | The log, with times; **Tools > LocalPilot Output** opens it. |
| **Tools > What's New in LocalPilot** | The release notes. The last version you ran is stored in `%LOCALAPPDATA%\LocalPilot\ssms-version.txt`; nothing is sent anywhere. |

In **Tools > Options > Environment > Keyboard**, the SSMS commands are `LocalPilot.ExplainQuery`, `LocalPilot.AddQueryToChat`, `LocalPilot.FixErrors`, `LocalPilot.NewChat`, `LocalPilot.Stop`, `LocalPilot.ShowOutput`, `LocalPilot.Options`, `LocalPilot.WhatsNew` and `LocalPilot.Status`, and the chat is `View.LocalPilotChat` (<kbd>Ctrl+\</kbd>, <kbd>Ctrl+L</kbd>) or `Tools.LocalPilotChat`.

### Other Visual Studio products

| Product | LocalPilot |
|---|---|
| Visual Studio 2022 17.14+ and Visual Studio 2026: Community, Professional, Enterprise | The Visual Studio extension (above). SQL Server Data Tools (SSDT), SSIS, SSAS and SSRS projects are Visual Studio workloads, so they are covered too. |
| SSMS 21 and 22 | LocalPilot for SQL Server Management Studio. |
| Visual Studio Build Tools, Team Explorer | Not supported. Build Tools has no IDE, and Team Explorer has no editor to chat in. |
| Azure Data Studio | Retired by Microsoft on February 28, 2026. Use VS Code with the MSSQL extension and [LocalPilot for VS Code](getting-started.md). |
| Visual Studio for Mac | Retired by Microsoft in August 2024. Use VS Code. |

## Troubleshooting

**"Node.js is needed" / "LocalPilot needs Node.js 18.17.0 or newer"**: install the LTS from [nodejs.org](https://nodejs.org/en/download), then **Restart LocalPilot**. If Node.js is installed somewhere unusual, set **Node.js path** in **Tools > Options > LocalPilot**. The message lists every `node.exe` it tried.

**The status stays red after starting**: the box shows the agent's last log lines. Common causes are a broken `config.json` (fix it or rename it) and an unknown option in **Extra CLI arguments**. The full log is in **Output > LocalPilot** and in `%USERPROFILE%\.localpilot\cli.log`.

**No models in the picker, or "Could not reach the model server"**: the setup bar offers **Start Ollama**; otherwise start your model server, or add one in **LocalPilot Settings > Providers**, then **Retry**. `localpilot doctor` in a terminal checks every server.

**The agent works in the wrong folder**: it starts in the open solution's folder, or `%USERPROFILE%\LocalPilot` when none is open. After switching solutions, **New chat** (or **Start a new chat there**) restarts it in the new folder.

**The chat opens at every start**: that is the default, like Copilot Chat. Turn off **Tools > Options > LocalPilot > Show the chat when Visual Studio starts**.

**<kbd>Ctrl+\</kbd>, <kbd>Ctrl+L</kbd> does nothing**: another extension may use the chord. Assign a different shortcut to `LocalPilot Chat` in **Tools > Options > Environment > Keyboard**.

**Diff does nothing, or says the diff tool was not found**: it uses Visual Studio's `vsDiffMerge.exe`, and `devenv /diff` when that is missing. A minimal installation without the Team Explorer component may have neither; open the file and use Git's diff instead.

**The chat stopped following the answer**: you scrolled up, so it keeps your place. Press **Jump to latest** (or send a message with the **Send** button) and it follows again.

Report problems at [GitHub issues](https://github.com/isathish/localpilot/issues) with the **Output > LocalPilot** log.
