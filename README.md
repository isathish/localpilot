<p align="center">
  <a href="https://isathish.github.io/localpilot/"><img src="media/logo.png" width="112" alt="LocalPilot logo"></a>
</p>
<h1 align="center">LocalPilot</h1>
<p align="center"><strong>The AI coding agent that runs on your machine.</strong><br>
An agent that reads your project, edits files, runs commands and tests, and shows you every diff — inside VS Code and Visual Studio, powered by models you serve with <b>Ollama</b>, <b>LM Studio</b>, <b>llama.cpp</b>, <b>vLLM</b> or <b>Docker Model Runner</b>, or by the cloud model you choose with your own key: <b>OpenAI</b>, <b>Claude</b>, <b>Gemini</b>, <b>OpenRouter</b>, <b>Groq</b>, <b>Mistral</b>, <b>DeepSeek</b> and more. No accounts, no telemetry sent anywhere, and your code never leaves your machine unless you add a cloud provider.</p>
<p align="center">
  <a href="https://marketplace.visualstudio.com/items?itemName=localpilot.localpilot-agent"><img src="https://img.shields.io/badge/Install-VS%20Code%20Marketplace-0078d4?style=for-the-badge" alt="Install from the VS Code Marketplace"></a>
  <a href="https://marketplace.visualstudio.com/items?itemName=localpilot.localpilot-visualstudio"><img src="https://img.shields.io/badge/Install-Visual%20Studio%20Marketplace-68217a?style=for-the-badge" alt="Install from the Visual Studio Marketplace"></a>
  <a href="https://github.com/isathish/localpilot/releases/latest/download/localpilot.vsix"><img src="https://img.shields.io/badge/Download-VSIX-f2a33a?style=for-the-badge&logo=github&logoColor=white" alt="Download the VSIX"></a>
  <a href="https://isathish.github.io/localpilot/docs/getting-started/"><img src="https://img.shields.io/badge/Read-the%20docs-8b5cf6?style=for-the-badge&logo=readthedocs&logoColor=white" alt="Documentation"></a>
</p>
<p align="center">
  <a href="https://github.com/isathish/localpilot/actions/workflows/ci.yml"><img src="https://img.shields.io/github/actions/workflow/status/isathish/localpilot/ci.yml?branch=main&label=CI&logo=githubactions&logoColor=white&style=flat-square" alt="CI status"></a>
  <a href="https://github.com/isathish/localpilot/releases/latest"><img src="https://img.shields.io/github/v/release/isathish/localpilot?label=release&color=f2a33a&style=flat-square" alt="Latest release"></a>
  <a href="https://github.com/isathish/localpilot/releases"><img src="https://img.shields.io/github/downloads/isathish/localpilot/total?label=downloads&color=0078d4&style=flat-square" alt="VSIX downloads"></a>
  <a href="LICENSE"><img src="https://img.shields.io/github/license/isathish/localpilot?color=22c55e&style=flat-square" alt="MIT license"></a>
</p>
<p align="center">
  <a href="https://isathish.github.io/localpilot/">Website</a> ·
  <a href="https://isathish.github.io/localpilot/#compare">Compare</a> ·
  <a href="CHANGELOG.md">Changelog</a>
</p>

---


<p align="center"><img src="https://isathish.github.io/localpilot/assets/screenshots/hero-agent.png" alt="LocalPilot in VS Code: the agent read cart.js and its test, fixed applyDiscount with a one-line edit, ran npm test (2 passing) in the LocalPilot Agent terminal and offers Apply to workspace / Discard" width="900"></p>
<p align="center"><sub>Captured from a real session: <code>gpt-oss:20b</code> in Ollama fixed a failing test in 37 s, ran the suite and asked for review.</sub></p>

## Why LocalPilot?

**It costs nothing per month, and you can check for yourself that it is private.**

| Per developer | LocalPilot | GitHub Copilot Pro / Pro+ / Max | Cursor Plus / Premium / Super | Claude Pro / Max |
|---|---|---|---|---|
| Per month | **$0** | $10 / $39 / $100 | $8 / $30 / $100 | $20 / $100–200 |
| Team of 10, per year | **$0** | $1,200 / $4,680 / $12,000 | $960 / $3,600 / $12,000 | $2,400 / $12,000+ |
| Works with the network unplugged | **Yes** | No | No | No |
| Where your code is processed | **Your laptop** | Vendor cloud | Vendor cloud | Vendor cloud |

<sub>Published list prices for individual plans (USD) at the time of writing; vendors change plans and limits often. With LocalPilot you pay only for your own electricity — a 7B coding model needs ~8 GB RAM, 14B–32B models 16–32 GB.</sub>

**Three checks, under a minute.** Turn off Wi‑Fi: LocalPilot keeps editing and running tests. Open *Settings → Providers*: every address is `localhost` unless you added one. Read the source: it is MIT-licensed, and `npm test` runs against your own Ollama.

- **Private and offline.** Your code only reaches the model servers you list, and the defaults are `localhost`. Cloud providers are opt-in, marked **cloud** everywhere, and automatic picks still prefer local models. No account, no telemetry SDK, no update check; the Dashboard's metrics live in `~/.localpilot/telemetry` and never leave the disk (`localpilot.telemetry.enabled: false` turns them off). The only other outbound calls are ones you control: the skill registry index from GitHub (`localpilot.skills.autoInstall: off` stops it), the web tools (`localpilot.approvals.network: ask` confirms each request, `never` blocks them), and model downloads you start yourself.
- **A full agent.** It reads, searches, edits, runs commands and tests, retries when something fails and asks before anything risky.
- **Written for local models.** A text fallback for models without tool calling, and context trimming so 8k to 32k windows still finish long tasks.
- **Parallel agents.** Run several at once, see every file each one touched, keep or undo per agent.
- **Pause, steer, stop.** Pause any agent after its current step, type new instructions it picks up on resume, or stop it — for the whole run or a single parallel subagent.
- **Multitask like Cursor — locally.** Split work across agents or run one task on several models and keep the best; every agent works in its own git worktree so nothing collides, and you apply what you like. The launcher suggests tasks for your project and autocompletes as you type.
- **Works with your existing setup.** Reads `AGENTS.md`, `CLAUDE.md`, `.cursorrules`, `.github/copilot-instructions.md`, `.claude/skills` and `.claude/agents` as they are.
- **Free, MIT licensed.**

## Install

**From the VS Code Marketplace (recommended)** — search for **LocalPilot Agent** in the Extensions view, or:

```bash
code --install-extension localpilot.localpilot-agent
```

**From a GitHub release**

```bash
curl -L -o localpilot.vsix https://github.com/isathish/localpilot/releases/latest/download/localpilot.vsix
code --install-extension localpilot.vsix
```

Requires VS Code 1.104+.

**Visual Studio 2022 (17.14 and later) and Visual Studio 2026** — install [LocalPilot for Visual Studio](https://marketplace.visualstudio.com/items?itemName=localpilot.localpilot-visualstudio) from the Visual Studio Marketplace (**Extensions > Manage Extensions**, search for **LocalPilot**), or the `localpilot-visualstudio-<version>.vsix` attached to each [GitHub release](https://github.com/isathish/localpilot/releases/latest). It needs [Node.js](https://nodejs.org/en/download) 18.17 or newer. The chat docks next to Solution Explorer; <kbd>Ctrl+\\</kbd>, <kbd>Ctrl+L</kbd> opens it. See the [Visual Studio guide](https://isathish.github.io/localpilot/docs/visual-studio/).

**Serve a model** — or let LocalPilot do it: with no model found it offers **Set up automatically**, which starts or installs Ollama and downloads a starter coder model sized for your machine. Any of these works too (running servers are auto-detected, including ones in Docker):

```bash
ollama pull gemma4:e4b && ollama serve               # Ollama  → :11434
# LM Studio → Developer tab → Start server             → :1234
# llama-server -m model.gguf --port 8080               → :8080
# vllm serve google/gemma-4-12B-it                     → :8000
# docker model pull ai/gemma4:e4b                      → Docker Model Runner :12434
# ./start-here.sh   (github.com/JustVugg/colibri)      → colibri :8000, huge MoE models from disk
# docker run -p 11434:11434 ollama/ollama              → any model-server container
```

In VS Code, open the LocalPilot icon in the Activity Bar (or <kbd>⌘⇧L</kbd> / <kbd>Ctrl+Shift+L</kbd>; from inside an editor, <kbd>Ctrl+Alt+L</kbd>, or <kbd>Ctrl+Cmd+L</kbd> on Mac) and ask for a change — **Auto** picks the best tool-capable model it found.

## Features

| | |
|---|---|
| **Auto mode & 12 modes** | **Auto** (the default for new chats) picks the mode for each message from what it asks (*Auto → Debug · describes an error*) and, with model Auto, the model. Or pick one: Agent, Ask, Plan, Debug, Multitask, and the specialists Architect, Review, Test, Refactor, Explain, Terminal and Project. |
| **Self-healing** | After each change the agent runs the build, type checks, tests and linters, fixes what it broke within an attempt budget, and can roll fix attempts back. |
| **Parallel agents & multitasking** | Chat tabs run independently; `Run Tasks in Parallel` (<kbd>⌘⇧⌥P</kbd>) spawns one agent per task. The **Agents** panel shows live status and changed files. |
| **Pause / steer / stop** | **Pause** (<kbd>⌥Esc</kbd>) holds an agent after its current step; anything you type while it is paused or running is queued and read at its next step; **Stop** (<kbd>Esc</kbd>) cancels. Each parallel subagent lane has its own pause and stop; pausing or stopping the parent reaches all of them. Also in the tab menu, background strip, Agents panel, Command Palette and the CLI (Ctrl+Z / Ctrl+C). |
| **Change review & checkpoints** | Every agent edit is snapshotted — Diff / Accept / Reject per file or per session, and **Restore checkpoint** on any message rewinds files and conversation (in an isolated worktree chat, use Discard, or Edit to rewind only the conversation). |
| **Zero-config providers** | Auto-detects Ollama, LM Studio, llama.cpp, vLLM, [colibri](https://github.com/JustVugg/colibri), Docker Model Runner, Jan, SGLang, KoboldCpp, the OmniRoute and LiteLLM gateways, and model servers running in **Docker containers**; new ones are added to your settings automatically. |
| **Cloud providers, your own key** | One-click presets for OpenAI, Anthropic (Claude), Google Gemini, OpenRouter, Groq, Mistral, DeepSeek, xAI, Together, Fireworks, Cerebras, Hugging Face, NVIDIA NIM, Moonshot, Alibaba Qwen, Azure OpenAI, Amazon Bedrock, Ollama Cloud and more. Keys go to an encrypted secret store shared with the CLI (AES-256-GCM, unlocked by your OS keychain), never into settings.json. Claude gets native tool use, thinking and prompt caching. Azure OpenAI lists your resource's deployments, each with the context window, vision and prices of the model behind it, and Claude deployments on Azure go through Anthropic's Messages API on the same resource. Cloud models are marked **cloud** and automatic picks (Auto, subagents, ghost text) keep preferring local ones. |
| **Huge MoE models with colibri** | A running `coli serve` is recognised even on vLLM's port :8000. LocalPilot reads its capabilities (vision, chat vs decision-only models) and KV slots, and judges memory fit by the part that stays in RAM, not the 20–1,500 GB download, so GLM-5.2, DeepSeek V4 Flash or Qwen3-Coder-30B route like any other model. Models whose experts stream from disk get patient stall timeouts and are kept for Plan mode rather than chatty subagents or ghost text. *LocalPilot: Start Colibri Server* launches the server from your checkout (`localpilot.colibri.*`). |
| **Learns which models work for you** | From local telemetry (runs finished, tok/s, time to first token, errors, completion acceptance), LocalPilot ranks your **installed** models per role. Auto routing prefers the ones that perform, and with `localpilot.models.autoTune: auto` (the default) it updates the default, Plan-mode, subagent, completion and image models itself, with Undo. A model you chose by hand is only replaced when it keeps failing. *Dashboard → Model tuning* shows the evidence; *LocalPilot: Tune Models From Usage* reviews it on demand. |
| **Model manager & auto-setup** | One-click setup installs Ollama and a smallest-first starter set sized to your RAM / GPU. **Settings → Models** shows what fits this machine, lets you enable / disable, set default or remove installed models, and installs from a curated catalog to Ollama, Docker Model Runner or LM Studio with live progress. **Settings → Model gallery** searches the whole [Ollama library](https://ollama.com/library), Docker Hub's `ai/` models (Docker Model Runner) and Hugging Face GGUF repositories (LM Studio, or `hf.co/…` on Ollama) — filter by capability, see every tag's size marked fits / tight / too big for your machine, install any of them to the runtime you pick, or pull anything by name. |
| **Background services** | Keeps a local Ollama (and Redis, when Redis storage is on) running while VS Code is open, with back-off on failed restarts. *Show Background Services* shows their state. |
| **Automatic routing** | Image turns go to a vision model, completions to the smallest FIM model, Plan mode to an optional reasoning model; an offline or disabled model falls back to the best available one. Measured usage nudges every automatic pick. |
| **One failure, one card** | A failed model request shows what happened, the next step, **Retry** and the fix that fits (**Pick another model**, **Start Ollama**, **Check provider**, **Set API key**), with the raw provider error under **Details**. "The provider rejected the request" is told apart from "the model server is unavailable", and a model missing from its server says it is not installed. |
| **Usage, cost & limits** | `/cost` shows tokens (with cache reads and writes), cost and where it came from, per model and subagent; unpriced cloud models are never shown as free. `localpilot.budget.*` (CLI `--max-budget-usd`, `--max-tokens`) warns at 80% and stops a run at 100%. |
| **Large-context management** | Per-model token budget → prune old tool outputs → LLM compaction → truncation. Live context meter; `/compact` on demand. |
| **Memory & context** | Six kinds of memory (project and developer notes in `.localpilot/memory/` and `~/.localpilot/memory/`, plus conversation, task, knowledge and agent memory) in the **Memory manager**; named context sets attached with `#context:name`, earlier chats with `#chat:`. |
| **Skills & subagents** | `SKILL.md` playbooks loaded on demand and recommended as you chat; built-in `clarifier`, `explore`, `planner`, `coder`, `tester`, `debugger`, `fixer`, `reviewer`, `docs`, `researcher`; define your own with a model and tool allow-list. Recurring requests with no skill get a one-click *Create skill*. |
| **Understands terse requests** | "fix this", "make it faster": the agent reads the editor, open files, errors and git changes, states *Understood as: …* and proceeds — asking only when two readings would materially differ. |
| **Questions before it starts** | For a new feature or an open-ended request, the agent reads the code, then asks up to four questions in one card. Each option is explained and one is **Recommended**. Answer with <kbd>1</kbd>–<kbd>9</kbd> and <kbd>Enter</kbd>, or **Skip**. Then it states a short plan and builds (`localpilot.clarify.questions`: `smart` · `interview` · `minimal`). |
| **Improve prompt & name correction** | <kbd>⌘I</kbd> rewrites your draft into a precise request that names the real file, function or selection, without adding requirements; <kbd>⌘Z</kbd> undoes it. Mistyped file names and identifiers (`dicee.py`, `rollDise`) are matched to the real ones before the agent starts. |
| **Auto-approve** | ⚡ in the status bar: a small local model reviews actions that would ask, and approves the ones that clearly serve your request inside the project. Pushes, `sudo`, recursive deletes, publishing and writes to secrets or `.git` always ask. It can only approve, never deny. |
| **Task queue** | *Queue Agent Task…* lines up tasks with their own mode and model, optionally waiting for others to succeed first. They run one at a time or side by side, each in its own worktree (`localpilot.queue.concurrency`), and the queue survives a reload. |
| **Task splitting** | Big jobs become a checklist; independent items are delegated to subagents that run in parallel (`run_todos_parallel`) while the Tasks panel ticks them off. Read-only subagents route to a small fast model automatically. |
| **Browser view, screenshots & DevTools inspection** | The agent opens URLs in VS Code's Simple Browser, screenshots pages or local dev servers with a headless Chromium (desktop / phone / full-page), and inspects them over the DevTools Protocol — console errors and exceptions, network trace with failed requests, performance metrics, layout checks, optional click/type actions — rendered as a DevTools panel in the chat and attached to vision models. |
| **Screenshots & images** | Selection area, this VS Code window, pick a window, full screen or timed capture (<kbd>⌘⌥⇧S</kbd>); paste or drop images; vision models fix what they see. |
| **PDF viewer** | PDFs open in a built-in, offline viewer with find, outline, thumbnails, page colours for dark themes and page-by-page loading of large files; **Ask** about the document or a selection, or attach a page as an image for vision models. Document scripts never run. |
| **Inline edit & terminal** | <kbd>⌘⌥K</kbd> rewrites a selection in place; in a terminal it turns English into a reviewed command. |
| **Context mentions** | `@workspace`, `@selection`, `@problems`, `@git`, `@editors`, `@file#L10-L20`, folders, drag-and-drop. |
| **Tools** | File ops, ripgrep search, symbols/references, shell, diagnostics, web search (DuckDuckGo / SearXNG / Brave / Tavily), web fetch, ask-user. |
| **MCP** | Any MCP server's tools (stdio, HTTP or SSE) are exposed to the agent automatically; status and errors in Settings. |
| **Inline completions** | Ghost text from FIM models (qwen2.5-coder, codestral, starcoder2). |
| **`localpilot` CLI & API** | `localpilot "fix the tests"` from any terminal (`--plan`, `--ask`; `--parallel "a | b"` opens the tasks as parallel agents in VS Code); other extensions can drive agents through the exported API. |
| **Visual Studio** | The same agent in Visual Studio 2022 (17.14 and later) and Visual Studio 2026: a chat docked next to Solution Explorer (<kbd>Ctrl+\\</kbd>, <kbd>Ctrl+L</kbd>), approvals, edits through the editor with **Diff**, **Keep** and **Undo** per file, slash commands, **Apply** on code blocks, **Chats** with Rename and Delete, a setup bar for missing Node.js or models, and a **LocalPilot Settings** page (providers, models, approvals, MCP servers, secrets, memory, usage). Right-click **Ask LocalPilot**, **Add Selection to Chat**, **Explain** and **Fix Errors**. [Visual Studio Marketplace](https://marketplace.visualstudio.com/items?itemName=localpilot.localpilot-visualstudio) · [guide](https://isathish.github.io/localpilot/docs/visual-studio/). |
| **Zed, JetBrains & Neovim** | `localpilot --acp` serves the agent over the Agent Client Protocol, with approvals, slash commands and editor buffers. [ACP guide](https://isathish.github.io/localpilot/docs/acp/). |
| **Appearance & narrow layouts** | **Settings → Appearance** sets density, text size and motion with a live sample. Nothing scrolls sideways: text, paths and tables wrap or shorten (full value in the tooltip), code, terminal output and diffs wrap long lines with a **Wrap** toggle on each block, and buttons turn into icons when space is short. |
| **VS Code platform** | `@localpilot` chat participant, local models in Copilot's model picker (Language Model API), light-bulb fixes, context-menu actions, commit-message generator, status-bar model switcher, Settings panel and setup wizard. |
| **Conversations** | A navigator with full-text search over messages, code and errors (`in:code`, `in:errors`, `project:`, `tag:`…), Pinned, Favorites, Archive, tags, Trash with restore and version history. Edits and regenerations become branches; **Compare** answers side by side. Export to Markdown, HTML, PDF or JSON, or share as an encrypted file. |
| **Encrypted sync & crash recovery** | Continue a chat on another computer: conversations, memory, checkpoints and more sync through a cloud-drive folder, Git, S3-compatible storage or WebDAV, end-to-end encrypted with your passphrase (no server, no account), offline-first with conflict resolution. Interrupted runs come back with **Resume**, cut-off answers with **Continue**, and every checkpoint is on one page. `localpilot history`, `memory`, `data` and `sync` in the terminal. |
| **Dashboard, metrics & logs** | *LocalPilot: Open Dashboard*: tokens and tok/s per model, time to first token, tool usage and error rates, runs by mode, inline-completion acceptance, provider uptime and a searchable live log — all computed from local files in `~/.localpilot/telemetry`; nothing is ever sent anywhere. |

## Using it

- Switch **Agent / Ask / Plan** in the composer or with `/mode`.
- Type `@` to attach context, `/` for commands: `/help`, `/model`, `/compact`, `/clear`, `/skills`, `/agents`, `/skill <name> <task>`, `/skill install <owner/repo|url>`, `/skill browse [words]`, `/agent <name> <task>`, `/context`.
- Code blocks have **Copy / Insert at cursor / Apply to file**; approvals appear inline with *Allow for session*.
- Right-click in an editor → **LocalPilot** → Explain · Fix · Refactor · Generate Tests · Add Documentation · Fix Errors in File.

## Skills, subagents and rules

```
.localpilot/skills/<name>/SKILL.md      # name + description front-matter, Markdown instructions
.localpilot/agents/<name>.md            # name, description, tools, model + system prompt body
.localpilot/commands/<name>.md          # custom slash command: prompt body with $ARGUMENTS, @file, !`cmd`
.localpilot/settings.json               # permission rules (allow/ask/deny) and hooks, Claude Code format
.localpilot/plugins/<name>/             # .claude-plugin/plugin.json bundling commands, agents, skills, hooks, MCP
.localpilot/rules.md · AGENTS.md · CLAUDE.md · .claude/CLAUDE.md · CLAUDE.local.md · .cursorrules · .github/copilot-instructions.md
```

Everything above is also read from the `.claude/` folder (and `~/.claude/`), so a repository configured for Claude Code works unchanged: `settings.json` permission rules such as `Bash(npm run test:*)`, `Edit(src/**)` or `Read(.env)` decide what runs without a prompt, what always asks and what is refused; **hooks** (`PreToolUse`, `PostToolUse`, `UserPromptSubmit`, `Stop`, `SessionStart`, …) run your shell commands with the event as JSON on stdin and block with exit code 2; `CLAUDE.md` files are loaded from user, parent and project folders with `@imports` resolved. `/permissions`, `/hooks`, `/commands` and `/memory` show what is in force. Guide: [Claude Code compatibility](https://isathish.github.io/localpilot/docs/claude-code-compatibility/).

Skills you do not have yet install themselves: requests are matched against a registry of skill repositories (`anthropics/skills`, `obra/superpowers`, `github/awesome-copilot` by default — planning, design docs, debugging, PDF/Word/PowerPoint, architecture and more) and the best match is installed and loaded as the request starts. **Settings → Skills & subagents** is the management page: search the registry and install with one click, enable / disable / open / delete installed skills, see which ones get used, and set the default mode (`auto` / `ask` / `off`); the **Skills** button under each chat overrides that mode per chat and **pins** skills to every request. You can still install from GitHub or a URL with **LocalPilot: Install Skill…** (`/skill install anthropics/skills/skills/pdf`, `localpilot skill install owner/repo`). The model only sees enabled skills' names + descriptions with a rule to use those names only; a skill that clearly matches (name or trigger phrase), is pinned or forced with `/skill` is **preloaded** into the request so it is followed rather than guessed, and `load_skill` resolves mangled names instead of failing. Subagents run with a fresh context window and return only a final report. Full guide: [Skills & subagents](https://isathish.github.io/localpilot/docs/skills-and-agents/).

## Terminal & CLI

The agent runs its commands in a visible, branded **LocalPilot Agent** terminal (shell integration), so you watch `npm test` fail and pass while the agent fixes the code. Right-click any terminal for **Explain Terminal Output** / **Fix Failed Command**, or type `@terminal` in the chat.

The `localpilot` CLI is the same agent for your shell — same tools, skills, memory, MCP servers, approvals and undo, against your local models or the cloud providers you add:

```bash
localpilot "fix the failing tests"      # agent mode, one task
localpilot --ask "what does main.ts do?"
localpilot                               # interactive session
localpilot models · localpilot doctor
localpilot providers add anthropic       # or openai, gemini, openrouter, groq, omniroute…
localpilot -m anthropic/claude-sonnet-4-6 "review the auth module"
```

Open it from VS Code (*LocalPilot: Open Terminal* — no install) or run *Install 'localpilot' CLI in PATH* for every terminal. Docs: [Terminal & CLI](https://isathish.github.io/localpilot/docs/terminal-and-cli/).

## Settings & first-run setup

LocalPilot has its own **Settings** screen (gear icon in the chat toolbar): a provider manager with **Test connection**, model and generation options, *Careful / Balanced / Autonomous* approval presets, inline completions, web search, memory & skills, and MCP servers — each value tagged with the scope it comes from and resettable individually. On first run a short **setup wizard** detects Ollama / LM Studio / llama.cpp / vLLM, recommends a model and picks an approval preset.

<p align="center"><img src="https://isathish.github.io/localpilot/assets/screenshots/settings-providers.png" alt="LocalPilot Settings — provider manager" width="800"></p>

## Configuration highlights

| Setting | Default | Purpose |
|---|---|---|
| `localpilot.providers` | Ollama, LM Studio, llama.cpp, vLLM on localhost | Local servers, gateways and cloud APIs: `type` is `ollama`, `openai` (any OpenAI-compatible API) or `anthropic`; `apiKey` is `${secret:id}`, `${env:NAME}` or the key |
| `localpilot.defaultModel` | auto | `provider/model`, e.g. `ollama/qwen2.5-coder:14b` |
| `localpilot.contextWindow` | 32768 | Requested context (Ollama `num_ctx`), capped by the model; `0` = model maximum |
| `localpilot.approvals.*` | terminal `ask` · write `always` · delete `ask` · network `always` | Autonomy level |
| `localpilot.parallel.maxConcurrency` | 4 | Concurrent tools / subagents |
| `localpilot.worktrees.mode` | always | Isolate each agent in its own git worktree (`always` / `parallel` / `off`) |
| `localpilot.inlineCompletion.enabled` | false | Ghost-text completions |
| `localpilot.mcpServers` | `{}` | MCP servers (stdio) |

All settings: [Configuration](https://isathish.github.io/localpilot/docs/configuration/).

## Recommended models

| Task | Models |
|---|---|
| Agentic coding | `gemma4:e2b/e4b/12b` (recommended), `nemotron-3.5-bolt:e4b`, `devstral`, `gpt-oss`, `mistral-small`, `qwen3` |
| Inline completions | `starcoder2:3b`, `codestral`, `qwen2.5-coder:1.5b/7b-base` |
| Screenshots / vision | `gemma4`, `nemotron-3.5-bolt`, `qwen2.5vl`, `llava`, `gemma3`, `pixtral` |

## Development

```bash
npm install
npm run compile     # type-check + lint + bundle
npm run smoke       # offline tests (mock Ollama/OpenAI servers, agent loop)
npm test            # Extension Host tests
npm run check:version      # package.json, lockfile, docs config and changelog agree
npm run release -- minor   # pick a specific bump; plain pushes to main auto-release a patch
```

Press <kbd>F5</kbd> for an Extension Development Host. Architecture notes: [Development](https://isathish.github.io/localpilot/docs/development/).

## Contributing & support

Issues and pull requests are welcome — see [open issues](https://github.com/isathish/localpilot/issues). If LocalPilot is useful to you, a GitHub star helps others find it.

LocalPilot is built and maintained by [Sathishkumar Nagarajan](https://github.com/isathish) (GitHub: [@isathish](https://github.com/isathish)).

## License

[MIT](LICENSE) © [Sathishkumar Nagarajan](https://github.com/isathish) and LocalPilot contributors.
