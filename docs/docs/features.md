---
title: Features
description: Everything LocalPilot does in VS Code, from setup to models, Auto mode and the agent, parallel work, change review, self-healing, tools, the CLI, the dashboard, and conversations, memory and encrypted sync, with links to the details.
permalink: /docs/features/
---

![LocalPilot agent session in VS Code: read cart.js and its test, a +1/−1 edit, npm test passing in the LocalPilot Agent terminal, and Apply to workspace / Discard]({{ '/assets/screenshots/hero-agent.png' | relative_url }})

LocalPilot is a coding agent for VS Code. It reads your project, edits files, runs commands and tests, and shows you every diff before you keep it. It runs on models on your machine. You can also add a cloud model with your own key, and automatic picks keep preferring local models. This page lists every feature in the order you meet them. Each section links to the details.

## 1. Get set up

- **First-run setup.** A three-step welcome checks the usual local ports, lists the servers it found and their models, recommends a model, and sets an approval preset. No server running? It links to adding a custom endpoint or a cloud API. See [Getting started]({{ '/docs/getting-started/' | relative_url }}).
- **Automatic model setup.** With no model anywhere, one click installs or starts Ollama, without admin rights, and downloads a starter model sized for your RAM and GPU, smallest first.
- **Background services.** LocalPilot starts a local Ollama that is installed but stopped and keeps it running while VS Code is open, and Redis when Redis storage is on. A request that needs a stopped Ollama starts it first, in VS Code and in the CLI, and a chat set to a local model is never moved to a cloud model because its server is down. Failed restarts back off. *LocalPilot: Show Background Services* shows their state. Opt in to `localpilot.supervisor.autoInstall` to install Ollama and a starter model without being asked.
- **Models are picked up as they appear.** Servers are re-checked in the background, so a model you pull or a server you start shows up within seconds.

## 2. Pick your models

![Settings → Providers: providers grouped under Local and Cloud, each card showing where it runs, its API and its status]({{ '/assets/screenshots/settings-providers.png' | relative_url }})

- **Local servers, detected automatically:**
  - Ollama, LM Studio, llama.cpp, vLLM, SGLang, Docker Model Runner, Jan, LocalAI and KoboldCpp
  - GPT4All and text-generation-webui as one-click presets in **Settings → Providers**
  - model servers running in Docker containers
- **Cloud APIs with your own key:**
  - OpenAI, Anthropic (Claude), Google Gemini, OpenRouter, Groq, Mistral, DeepSeek and xAI
  - Together, Fireworks, Cerebras, Hugging Face, NVIDIA NIM, Moonshot, Alibaba Qwen, Azure OpenAI, Amazon Bedrock, Ollama Cloud and more

  Claude uses its native API, with tool use, thinking and prompt caching. See [Cloud models]({{ '/guides/cloud-models-vscode/' | relative_url }}).
- **Azure OpenAI lists your deployments.** The model picker shows the resource's deployments, each with the context window, vision support and prices of the model behind it. Claude deployments on Azure go through Anthropic's Messages API on the same resource. See [Azure OpenAI and Claude on Azure]({{ '/docs/models/' | relative_url }}#azure-openai-and-claude-on-azure).
- **Gateways.** OmniRoute and LiteLLM run on your machine and forward to many cloud providers. They are treated as cloud. See [OmniRoute & LiteLLM]({{ '/guides/omniroute-vscode/' | relative_url }}).
- **Keys stay out of settings.json.** A pasted key goes to LocalPilot's encrypted secret store (AES-256-GCM, unlocked by your OS keychain, shared with the CLI), and settings hold only `${secret:<id>}`. A key in an environment variable is copied in once. The provider card says when a key is missing, never what it is.
- **Local first, cloud when you choose.** Cloud models are marked **cloud** everywhere. Auto, subagents, images and ghost text prefer local models and use a cloud model only when nothing local fits, or when you pick it.
- **Model manager.** **Settings → Models** shows what this machine can run (a model budget from RAM and GPU), what is installed, and which model handles which task. It installs from a curated catalog to Ollama, Docker Model Runner or LM Studio.
- **Model gallery.** Search the Ollama library, Docker Hub's `ai/` models and Hugging Face GGUF repositories. Every size is marked *fits*, *tight* or *too big*.
- **Automatic routing.** Images go to a vision model, ghost text to a small fill-in-the-middle model, Plan mode to an optional reasoning model, and read-only subagents to a small fast model. An offline model falls back to the best available one. With no network at all, a banner and a status-bar item say *Offline: using local models only*, and chats on a cloud model use a local one until the network is back.
- **Thinking chosen per task** (`localpilot.thinking`: `auto`). More reasoning for Plan and Debug, medium for the agent, light for Ask and subagents, none for quick helpers.
- **Learns which models work for you.** Local run history (finished runs, speed, errors, accepted completions) ranks your installed models per role. Auto routing follows the rankings, with Undo (`localpilot.models.autoTune`).
- **Fast local starts.** The model loads when you focus the chat box. Models already in memory are preferred. Ollama starts with flash attention and a q8_0 KV cache, which uses about half the memory of f16.
- **Huge MoE models with colibri.** A running `coli serve` is detected. Memory fit uses only the part that stays in RAM. See the [colibri guide]({{ '/guides/colibri-vscode/' | relative_url }}).
- **Failures handled for you.**
  - Cloud rate limits are waited out as long as the provider asks.
  - Parameters a model rejects are adjusted, and the fix is remembered.
  - A rejected key or an exhausted quota is reported at once, with where to fix it.
  - One failure, one card: what happened, the next step, **Retry** and the fix that fits (**Pick another model**, **Start Ollama**, **Check provider**, **Set API key**), with the provider's own error under **Details**. Each button acts.
  - *The provider rejected the request* (a model, deployment or API it does not accept) is told apart from *the model server is unavailable*, and a model that is not on its server says so and points to installing it. See [Troubleshooting]({{ '/docs/troubleshooting/' | relative_url }}).
  - When the model keeps failing mid-turn, the turn continues once on the first usable `localpilot.routing.fallbackModels` entry.

See [Models & providers]({{ '/docs/models/' | relative_url }}).

## 3. Work with the agent

- **Auto mode, five core modes and seven specialists.**
  - **Auto** (the default for new chats) picks the mode for each message from what it asks, for example *Auto → Debug · describes an error*, and with model Auto also the model: a reasoning model for plans and reviews, a small fast one for a quick question.
  - **Agent** edits and runs commands.
  - **Multitask** splits work across background workers.
  - **Debug** reproduces a bug before fixing it.
  - **Plan** writes a plan without editing.
  - **Ask** answers read-only.
  - Specialists: **Architect**, **Review**, **Test**, **Refactor**, **Explain**, **Terminal** and **Project**.

  See [Agent modes]({{ '/docs/agent-modes/' | relative_url }}).

  <p><img src="{{ '/assets/screenshots/auto-mode.png' | relative_url }}" alt="A message in Auto mode with the note Auto → Debug · describes an error under it" width="420"></p>
- **Questions before it starts.** For a new feature or an open-ended request, the agent reads the code first. Then it asks up to four questions in one card. Each option explains itself and one is marked **Recommended**. You answer with <kbd>1</kbd>–<kbd>9</kbd> and <kbd>Enter</kbd>, or **Skip**. Clear requests start at once (`localpilot.clarify.questions`).
- **Understands terse requests.** "fix this" or "make it faster" gets a snapshot of your editor, errors and git state. The agent states how it understood the request before acting.
- **Improve prompt** (<kbd>⌘I</kbd> / <kbd>Ctrl+I</kbd>). It rewrites your draft into a precise request that names the real file, function or selection. It never adds requirements. <kbd>⌘Z</kbd> brings your original back.
- **Misspelled names corrected.** `dicee.py` → `dice.py`, `rollDise` → `rollDice`, matched against your workspace before the agent starts (`localpilot.prompts.autoCorrect`).
- **A transcript you can follow.**
  - Reasoning, steps and status stream live.
  - A one-line work strip says what the agent is doing.
  - Bursts of read-only steps (reads, searches, symbol lookups, web lookups, diagnostics) fold into one row, "Explored 7 files · 3 searches", and the view stays pinned to the bottom when groups fold away.
  - Web results show as link cards.
  - ```` ```mermaid ```` blocks in answers are drawn as diagrams (bundled, offline), with **Source**, **Copy source** and **Open in reader**.
  - File links in answers are checked: a path that names no file in the workspace shows as plain code instead of a link that would fail.
  - Stack-trace frames in answers and command output (Python, JavaScript, Java, .NET, Go, Rust, Ruby) open the file at that line; a Debug answer ends with a **Debug report** card: symptom, root cause, fix and whether the fix was verified.
  - While the model thinks for more than a few seconds, a short tip about a feature shows under the status line (`localpilot.showTips`).
- **Task header.** A card under the tabs shows the chat's first prompt (click to expand it), the folder or isolated worktree it runs in, its tokens and, for priced cloud models, its cost, plus **Copy** and **Delete** (the tooltip gives the size on disk). Fold it away with its chevron; it stays folded.
- **A welcome screen that says how the chat will run.** A new chat shows a mode card (the mode's icon, name, what it does and whether it edits files; in Auto, how it picks a mode per message), where it runs (folder, branch, model status), starters, actions for the open file, saved prompts and recent chats. Click the card to change the mode. In a wide editor tab it sits in a centred column.
- **What's new.** After an update, the empty chat shows the top items of the new version's changelog once, with **Open changelog**. Nothing is fetched from the network.
- **Every answer shows its model and speed,** with Copy, **Regenerate**, Open as document and **Trace**: the run's model calls, tool calls, retries, fallbacks and approvals in order with durations, exportable as JSON (kept on this machine). A failed answer keeps **Retry** and **Change model**.
- **Quote and find your place.** Select text in an answer and click **Quote**. The quote shows above the input (✕ removes it) and is sent in front of your reply as a `> ` block. When you scroll up past your last request, a strip at the top shows it; click the strip to jump back to it.
- **Conversations.** Every chat is kept and searchable in the conversation navigator (see [Keep, find and sync your work](#10-keep-find-and-sync-your-work)), with fork, pin, rename and export. **Edit** any of your messages, or use **Restore checkpoint** to restore the files, the conversation, or both ([details](#checkpoints)). Restore checkpoint applies to chats that edit the workspace directly; in an isolated worktree chat use **Discard**, or **Edit** and **Reset Chat** to rewind only the conversation.
- **Prompt library.** Keep the prompts you reuse. Write one in the message box and choose ⋯ → **Save as prompt…** (or the bookmark on a message you sent), name it, and save it for this workspace (`.localpilot/commands/<name>.md`, shareable through git) or just for you (`~/.localpilot/commands`). ⋯ → **Prompt library…** or `/prompts` lists them with search and a Workspace / You / Plugins filter; click one to insert it, or edit and delete it. Each saved prompt also runs as `/name`, and the welcome screen shows the first few.
- **Marketplace.** Settings → **Marketplace** (or ⋯ → **Marketplace…**) searches skills, MCP servers, plugins and subagents together, shows where each comes from and whether it is installed, and installs it ([details]({{ '/docs/skills-and-agents/#marketplace' | relative_url }})).
- **Slash commands.** `/help`, `/model`, `/mode`, `/compact` (or `/smol`), `/newtask` (continue in a new chat that starts from a summary of this one), `/deep-planning <task>` (investigate, ask, then write `implementation_plan.md`), `/team <task>` (split the work for background workers and the shared board), `/newrule` (or `/init`, write a project rule file in `.localpilot/rules/`), `/<skill-name> <task>`, `/clear`, `/skills`, `/agents`, `/commands`, `/prompts`, `/skill`, `/agent`, `/memory`, `/permissions`, `/hooks`, `/context`.
- **Nothing scrolls sideways.** Text, paths, URLs, model ids and table cells wrap or shorten (the full value is in the tooltip) in the chat, Settings and the viewers. Code, terminal output, file lists and diffs wrap long lines by default; each block has a **Wrap** button to switch it off. In a narrow side bar answer tables become a card per row, and buttons show icons when space is short and labels when there is room.
- **Appearance.** **Settings → Appearance** (or **Appearance…** in the chat's **⋯** menu) sets density (`comfortable` or `compact`), text size (`small`, `default` or `large`, code included) and motion (`system` or `reduced`), with a live sample. Changes apply at once. See [Configuration]({{ '/docs/configuration/' | relative_url }}).
- **Usage and cost.** `/cost` (or `/usage`) shows the chat's totals: tokens with cache reads and writes, cost and where it came from, unpriced and estimated requests, reasoning tokens, per model, subagents and side requests. Each answer's footer shows what that turn used. A cloud model without a known price is shown as unpriced, never as free.
- **The chat goes where you want it.** Primary or Secondary Side Bar, bottom Panel or an editor tab (**Move Chat To…**). It works the same in each, down to narrow widths.

![A finished agent turn: a step summary (read, searched, edited +6 −4, ran pytest), the answer with a list, inline code and a syntax-highlighted code block with Copy, Insert and Save actions]({{ '/assets/screenshots/chat-rendering.png' | relative_url }})

## 4. Stay in control

- **Approvals.** Commands and deletes ask first by default, while edits and web access are allowed. Each action can be set to Always, Ask or Never, or use a preset: *Careful*, *Balanced* or *Autonomous*.
- **Auto mode** (⚡ in the status bar). A small local model reviews actions that would ask for approval, and approves the ones that clearly serve your request inside the project. Pushes, `sudo`, recursive deletes, publishing and writes to secrets or `.git` always ask. The reviewer can only approve, never deny.
- **Pause, steer, stop.** Pause after the current step, type a correction the agent reads when it resumes, or stop. Works for the whole run or a single subagent. While it runs, <kbd>Enter</kbd> adds your message to the run and <kbd>Alt+Enter</kbd> (**Send after this turn**) queues it for the next turn; a hint under the message box says so. A banner lists queued messages so you can cancel or edit them before they are sent.
- **Spending limits.** `localpilot.budget.maxCostUsdPerRun`, `maxTokensPerRun` and `maxCostUsdPerChat` (CLI `--max-budget-usd`, `--max-tokens`) warn at 80% and stop the run at 100%.
- **Permission rules and hooks.** Claude Code `settings.json` allow, ask and deny rules and hooks apply as written.
- **Safe commands.** Destructive commands are detected. Stop and timeouts kill the whole process tree.
- **Self-healing.** After each change the agent runs your build, type checks, tests and linters, reads what failed and fixes it, within a budget of attempts, before it reports the task as done. You can roll fix attempts back. See [Self-healing]({{ '/docs/self-healing/' | relative_url }}).

## 5. Run work in parallel

![Three agents running in parallel: a tab per task, pause and stop for each, the Agents panel and the status bar count]({{ '/assets/screenshots/parallel-agents.png' | relative_url }})

- **Run Tasks in Parallel** (<kbd>⌘⇧⌥P</kbd>) starts one agent per task, each in its own tab.
- **Isolated worktrees.** In a git repository each agent works in its own git worktree (`localpilot.worktrees.mode`). Apply or discard its result one file at a time from the changes card, or all at once with **Apply all** / **Discard all**.
- **Best of N.** Run one task on 2 to 8 models, compare the results and keep the best.
- **Task queue.** *LocalPilot: Queue Agent Task…* lines tasks up, each with its own mode and model, optionally waiting for others to succeed first. They run one at a time or side by side (`localpilot.queue.concurrency`). The queue survives a reload.
- **Several models at once.** A busy model's extra work goes to a comparable idle model that fits alongside it (`localpilot.routing.parallelModels`).
- **One writer per file.** Parallel workers of one chat share the workspace, so the first worker to write a file holds it until it finishes; another worker's write to that file is refused (nothing is written) and reported, instead of silently overwriting. Workers in isolated worktrees never contend.
- **Agents panel.** A live overview: **Needs you** (waiting for an approval or an answer, or changes to review), **Running**, **Queue** and **Recent**, each agent with its status, elapsed time, model, changed files and cost, and inline Pause, Stop, Review Changes, Accept / Reject and Apply / Discard.
- **One status vocabulary.** Running · Waiting for you · Paused · Done · Failed · Stopped, each with its own icon, in the agents strip under the tabs, on worker lanes, in the task header and in the Agents panel.

See [Parallel agents & change review]({{ '/docs/parallel-agents/' | relative_url }}).

## 6. Review every change

![Side-by-side diff of the agent's edit, opened from the changed-file list in the chat]({{ '/assets/screenshots/review-diff.png' | relative_url }})

- **See an edit before you approve it.** When an edit asks for approval, a side-by-side diff (`Original ↔ LocalPilot (proposed)`) of exactly what `edit_file`, `write_file` or `apply_patch` will write opens next to the approval card, without taking focus. It closes when you approve or deny, and an approved file then opens normally. The `write_file` card itself shows the diff (or the first 200 lines of a new file). `localpilot.diffPreview`: `onApproval` (default), `always` (also for edits approved automatically) or `off`.
- Each file is snapshotted before the agent edits it. Changed lines are highlighted in open editors.
- The changes card above the chat box lists every changed file. Open a diff, or accept or reject per file or all at once. The right side of the review diff is the file itself, so you can change it before accepting; the file is then marked *edited by you* in the list and on its edit card in the chat.
- **Apply a code block.** A code block that names a file (in the fence, such as ```` ```ts src/app.ts ````, on the line just before it, or in a first-line comment) has **Apply**. It opens the proposed change in a diff and asks before writing. A block that is only part of the file replaces the matching function or section; if LocalPilot cannot tell where it goes, you choose between asking the agent to merge it and replacing the whole file. A block without a file applies to the active editor. When the named file does not exist, the button reads **Create**: you confirm or change the path and the file is created. Either way the change lands in the changes card for review (**M** or **A**) and is part of the message's checkpoint. With `localpilot.diffPreview` set to `off`, Apply writes without the preview diff and the change still waits for review.
- Changes are tracked per session, so rejecting one agent's work never touches another's.
- <a id="checkpoints"></a>**Checkpoints.** For each message you send, LocalPilot records the state of the workspace right before the agent's first change: an edit, a delete, a delegation or a command that is not read-only. A turn that only reads takes none and its first request is not held up by git; restoring to before such a turn uses the next turn's checkpoint, which holds the same files. In a git repository this is a private ref, `refs/localpilot/checkpoints/<chat>/<turn>`, made with `git stash create` plus a commit of the untracked (not ignored) files, so changes made by `run_command` are captured too. Your branches, index and `git stash list` are not touched, and chats in an isolated worktree are checkpointed inside the worktree. Outside git, the files the agent edits are snapshotted to disk, so **Restore checkpoint** still works after a reload. In a multi-root workspace only the first folder is checkpointed (a warning says so). The refs and snapshots are deleted with the chat, in VS Code and with `localpilot history delete` (which prints how much they held, and separately the size of the chat's command logs). **Settings → Memory & history** includes them in the **On disk** figure: the snapshots plus the git objects that only checkpoints keep (git frees those at its next `gc` once the refs are gone). Leftovers from deleted or old CLI chats are removed once they have had no new checkpoint for 14 days, so a chat still in use in another window on the same repository keeps its refs. A file larger than 20 MB is snapshotted in memory only, so it can be restored until the window reloads. Turn git checkpoints off with `localpilot.checkpoints.enabled`.
- **Restore checkpoint.** The **Restore checkpoint** button on one of your messages opens a menu:
  - **Restore files only** puts the files back as they were before that message and keeps the chat.
  - **Restore chat only** removes that message and the turns after it, and leaves the files as they are.
  - **Restore both** does both.

  A restore that removes messages puts the message's text, images and attachments back in the composer. In a git repository, files come back from the git checkpoint, so files created or deleted by shell commands are restored too. Before restoring, LocalPilot saves your current state with `git stash push --include-untracked -m "localpilot pre-restore"`, so you can get it back with `git stash pop`. LocalPilot refuses to restore if HEAD has moved past the checkpoint (for example, after the agent made a commit), because that would lose commits. Ignored files are never touched. If the agent is still running, it is stopped first. The button is disabled when there is no checkpoint for that message. When checkpoints are off, clicking it opens the setting.
- **Edit a past message.** Click one of your messages (or its **Edit** pencil) to edit it in place. You can change the text and remove its images and attachments; **Esc** cancels, and nothing is removed until you choose:
  - **Reset Chat** (or **Enter**) removes that message and the turns after it, sends the edited message, and leaves the files as they are.
  - **Reset Code** also puts the files back to the checkpoint taken before that message, then sends the edit. It shows a spinner while LocalPilot checks for the checkpoint, and is disabled when there is none.

  An empty edit is refused.
- **View changes.** When the latest turn changed at least one file, its answer shows a **View changes** button. It opens every file changed since your last message in one multi-file diff, including files changed by commands. **Review all** in the changes panel does the same for every file the chat changed. Files outside the workspace are left out. Files over 50 MB are compared as empty.
- **Ship it as a pull request.** `/pr` checks what changed, runs the checks that cover it, commits on a new branch, pushes and opens a pull request with a description of what changed and how it was verified. `/fix-ci` reads the failing checks of the branch, reproduces the failure locally, fixes it and pushes. Behind them are tools the agent also uses on its own: `git_status`, `git_commit` (asks like any edit), `git_push` (asks like a terminal command; never force-pushes, and refuses the default branch unless you ask), `pull_request` (create, view, list, comment) and `ci_status` (workflow runs, the log lines of failed steps, re-run). Pull requests and CI use the [GitHub CLI](https://cli.github.com) (`gh auth login` once). Commands run without a shell, so nothing in a commit message or branch name is executed. A project's own `.claude/commands/pr.md` replaces the built-in `/pr`.

## 7. Context, memory, tools and skills

- **Long tasks in small windows.** A per-model token budget prunes old tool output first, then summarises older turns. An 8k model still finishes. See [Context]({{ '/docs/context/' | relative_url }}).
- **@ mentions.** `@workspace`, `@selection`, `@problems`, `@git`, `@editors`, `@terminal`, files, `file#L10-L20` ranges and folders, with fuzzy search across the whole workspace.
- **Your rules, as they are.** `AGENTS.md`, `CLAUDE.md`, `.cursorrules`, `.cursor/rules`, `.github/copilot-instructions.md` and `.localpilot/rules.md`.
- **Memory.** Six kinds: project and developer notes the agent saves and recalls in later sessions, plus conversation, task, knowledge and agent memory, all in the **Memory manager** with versions, Trash and size limits so they stay useful. See [Conversations, memory & sync]({{ '/docs/continuity/#memory' | relative_url }}) and [Memory & planning]({{ '/docs/memory-and-planning/' | relative_url }}).
- **Context library.** Named sets of files, folders, snippets, notes and earlier chats; attach one with `#context:name`, or an earlier chat with `#chat:`. **What did the model see?** shows exactly what a turn sent.
- **Tools:**
  - files: read, edit, write, list, delete, and `apply_patch` (one `*** Begin Patch` patch that updates, adds, moves and deletes several files after a single approval; context is matched exactly, then ignoring trailing and then surrounding whitespace, and line endings are kept). `edit_file` takes `replace_all` (every occurrence, for renames) and `edits` (several replacements to one file, applied in order, all or nothing, after one approval)
  - **read before edit:** `edit_file`, `write_file` and `apply_patch` change an existing file only after the agent read it in this chat with `read_file` (its own writes count), and refuse when the file changed since (you typed in it, a command or another chat wrote it), asking the agent to read it again. New files are exempt
  - search: ripgrep (`grep_search` with `output_mode` `content` / `files_with_matches` / `count`, context lines, `multiline`, a language `type` and `head_limit`), symbols and references, a repository map
  - shell (`run_command`; `command_output` and `kill_command` check on and stop the commands it left running in the background), diagnostics, and a checklist
  - web search (DuckDuckGo, SearXNG, Brave, Tavily) and fetch
  - a headless browser for screenshots and DevTools inspection
  - subagents, and any MCP server's tools

  Models without native tool calling use a text protocol. LocalPilot also switches a model to it, and remembers that, when its server refuses native tools (vLLM without `--enable-auto-tool-choice`, llama.cpp without `--jinja`) or when the model keeps writing its calls as text; set it yourself with `"protocol": "text"` or `"native"` in a provider's `modelOverrides`. Tool calls a server passes through unparsed in the model's own format (Qwen3-Coder XML, Mistral `[TOOL_CALLS]`, Llama `<|python_tag|>`, DeepSeek tool tokens, Hermes `<tool_call>`) are still recognised. Tool schemas are cleaned up for each provider (Gemini's schema subset, local servers' simpler JSON Schema), and a tool call that hangs is stopped after `localpilot.tools.timeoutSeconds` (5 minutes; time waiting for your approval does not count) or within two seconds of Stop. With many MCP tools the model loads them on demand with `tool_search`. See [MCP]({{ '/docs/mcp/' | relative_url }}).
- **Skills and subagents.** 14 built-in skills load when a request matches them. Install more from GitHub, or let a recurring request become a new skill. Ten subagents are built in: `clarifier`, `explore`, `planner`, `coder`, `tester`, `debugger`, `fixer` (started by self-healing), `reviewer`, `docs` and `researcher`. Add your own in `.localpilot/agents/`. See [Skills & subagents]({{ '/docs/skills-and-agents/' | relative_url }}).
- **Agent map.** **LocalPilot: Open Agent Map** draws Auto, the modes, specialists, subagents, skills, tools and MCP servers with the model each one runs on and how work flows between them. Type a message to see the route Auto takes, and change models, skills, approvals and servers from the map ([details]({{ '/docs/skills-and-agents/#agent-map' | relative_url }})).
- **Claude Code compatibility.** Skills, agents, custom commands, plugins, permission rules and hooks from `.claude/` work unchanged. See [Claude Code compatibility]({{ '/docs/claude-code-compatibility/' | relative_url }}).
- **Images and browser.** Capture a region, window or screen (<kbd>⌘⌥⇧S</kbd>), or paste or drop an image. Images go to a vision model. The agent can screenshot and inspect web pages and local dev servers. See [Screenshots & images]({{ '/docs/images/' | relative_url }}).

## 8. In the editor, terminal and CLI

- **Inline edit** (<kbd>⌘⌥K</kbd>) rewrites a selection in place, with Keep and Undo. In a terminal, the same key writes a command.
- **Light bulb and context menu.** Explain, Fix, Refactor, Generate Tests, Document Selection, Fix Errors in File. The light bulb also offers **Add to LocalPilot Chat**, **Explain Selection with LocalPilot** and **Refactor Selection with LocalPilot** (and **Edit with LocalPilot…** when text is selected); with nothing selected they take the cursor line and 3 lines either side. **Fix with LocalPilot** is the preferred quick fix when the line has errors or warnings.
- **Inline completions.** Ghost text from a small fill-in-the-middle model. A cloud model is used only if you choose one for completions; then the code around the cursor goes through chat.
- **Commit messages.** The sparkle button in the Source Control title writes the message straight into the commit box with one model call (no agent, no tools): it uses the staged diff, else all changes (cut at 5,000 characters), treats any text already in the box as notes, and follows the commit conventions in your project rules. With several repositories with changes it asks which one, or **All**. While it writes, the button becomes **Stop**. **Commit with Agent…** (in the Source Control **⋯** menu) runs the old agent session instead.
- **Jupyter notebooks.** In a `.ipynb` notebook, the toolbar's **Generate Cell with LocalPilot** asks what to add and has the agent insert a cell after the selected one; each cell's title bar has **Explain Cell** (starts a chat) and **Improve Cell** (asks what to change, then replaces the cell). The agent edits cells with the `notebook_edit` tool (insert, replace or delete by cell number; asks like any edit), so it never rewrites the notebook JSON; it sees the cell's type, source, execution count and text outputs plus the two cells on either side. In the CLI, `notebook_edit` edits the `.ipynb` file directly.
- A **[Markdown reader]({{ '/docs/viewers/' | relative_url }})** for long answers and the plans and reports the agent writes, with Mermaid diagrams, math, scroll sync with the source and an "Open With…" editor for any `.md` file.
- **Agent terminal.** Commands run in a visible **LocalPilot Agent** terminal. Right-click any terminal for **Explain Terminal Output**, **Fix Failed Command** or **Add Terminal Output to Chat**.
- **Visual Studio.** The same agent in Visual Studio 2022 version 17.14 and later, and Visual Studio 2026: a chat docked next to Solution Explorer (<kbd>Ctrl+\</kbd>, <kbd>Ctrl+L</kbd>), approval cards, edits through the editor with Undo and **Diff**, **Keep** and **Undo** per file, slash commands, **Apply** on code blocks, **Chats** with Rename and Delete, a setup bar that fixes common problems, and a **LocalPilot Settings** page. See [Visual Studio]({{ '/docs/visual-studio/' | relative_url }}).
- **Zed, JetBrains and Neovim.** `localpilot --acp` serves the agent over the Agent Client Protocol, with approvals, slash commands and editor buffers. See [ACP]({{ '/docs/acp/' | relative_url }}).
- **The `localpilot` CLI.** It is the same agent in any shell, with approvals, a REPL, isolation in a worktree, skills, `models` and `doctor`. `localpilot providers` adds and checks local and cloud providers and sets keys in the encrypted secret store it shares with VS Code; `localpilot secrets` manages that store. See [Terminal & CLI]({{ '/docs/terminal-and-cli/' | relative_url }}).

## 9. Measure, configure, extend

- **Dashboard.** Runs, tokens, speed and first-token time per model, tool failures, accepted completions, provider health, **Model tuning** and a live log. Everything stays in `~/.localpilot/telemetry`, or optionally in your own Redis. See [Dashboard]({{ '/docs/dashboard/' | relative_url }}).
- **Settings.** The gear in the chat toolbar opens one page for everything. **Search settings** (<kbd>⌘F</kbd> or <kbd>/</kbd>) jumps to any setting. Each value shows whether it comes from User or Workspace settings. See [Configuration]({{ '/docs/configuration/' | relative_url }}).
- **Provider manager.**
  - Configured providers grouped under Local and Cloud, with live status.
  - **Add a provider** by kind (On this machine, Cloud APIs, Gateways) or by search.
  - A **Get an API key** link for each cloud provider, and **Test connection** to list a provider's models.
  - **Default model** picks from the discovered models (**Other…** for any id); Azure cards show **Deployments**; **Remove key** and **Remove provider** do what they say.
- **VS Code platform.**
  - `@localpilot` in the built-in Chat view (`/agent`, `/ask`, `/plan`, `/multitask`, `/debug`).
  - Your models in VS Code's language-model picker, with cloud ones labelled.
  - An extension API: `runPrompt`, `runParallel`, `runBestOfN`, `queue`, `send`, `stop`, `applyWorktree`, `listModels`. See [Development]({{ '/docs/development/' | relative_url }}).
- **Private by default.** No account and no telemetry upload. Code goes only to the providers you configure. See [Privacy]({{ '/privacy/' | relative_url }}).
- **Rate LocalPilot.** After you have used it for a while, a small card asks how it is working, shows the Marketplace rating and opens the review form; **LocalPilot: Rate LocalPilot** does it any time.

## 10. Keep, find and sync your work

- **Conversation navigator.** All, Pinned, Favorites, Archived and Trash with counts, this project or every project, tags, and **Select** for several at once. Conversations of other projects open in the current window.
- **Search everything you said and saw.** Titles, your messages, answers, code blocks and error output, with filters such as `in:code`, `in:errors`, `from:user`, `project:`, `tag:`, `model:`, `before:` and `after:`.
- **Branches, not overwrites.** Editing a prompt or regenerating keeps the earlier version (`‹ 1/2 ›`). **Regenerate with another model** and **Compare** the answers side by side; **Continue from here** and **Duplicate from here** on any message.
- **Trash and versions.** Deleted conversations and notes stay in Trash for 30 days; earlier titles, pins and tags are kept for 90 days and can be restored.
- **Export, import and share.** Markdown, HTML, PDF or JSON; import a JSON export; share a conversation as an encrypted file opened with a one-time code.
- **Checkpoints page.** Every checkpoint of the project with the files each turn changed: **View changes**, **Restore…** (files and chat, files only, chat only) and **Open chat**.
- **Crash recovery.** A run that a crash or a closed window cut off comes back with what it did, its changed files, **Resume** and **Restore checkpoint**; an answer cut off mid-sentence comes back as a **Partial answer** with **Continue**.
- **End-to-end encrypted sync.** Conversations, memory, context sets, attachments, agent runs, checkpoints, custom commands and a few preferences sync between your computers through a cloud-drive folder, a Git repository, S3-compatible storage or WebDAV. It is encrypted on your machine with your passphrase (AES-256-GCM); there is no LocalPilot server or account. Offline changes wait and go out later; conflicts are listed with a choice, never silently lost.
- **Backups and data management.** Automatic backups, **Back up now** and **Restore from file…**, a rebuildable search index, and `localpilot data`, `history`, `memory` and `sync` in the terminal. Chats from 1.6 are imported automatically.

<p><img src="{{ '/assets/screenshots/sync-manager.png' | relative_url }}" alt="The Sync manager: three conflicts to resolve and the devices list" width="420"></p>

See [Conversations, memory & sync]({{ '/docs/continuity/' | relative_url }}).
- **Web access switch.** Set `localpilot.webSearch.enabled` to `false` and the agent gets no `web_search`, `web_fetch` or browser tools, and `@https://…` mentions are not fetched. Your model providers keep working.
- **Response language.** `localpilot.preferredLanguage` makes the agent answer in one of 18 languages, in the chat and the CLI, while code and commands stay as written.

Small local models are weaker than frontier cloud models. Give them precise instructions and review more. Or pick a cloud model for the hard tasks and keep local models for the rest.
