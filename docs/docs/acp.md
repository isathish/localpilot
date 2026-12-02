---
title: Zed, JetBrains & Neovim (ACP)
description: Use the LocalPilot agent from Zed, JetBrains IDEs and Neovim through the Agent Client Protocol, with your local models.
permalink: /docs/acp/
keywords: agent client protocol, ACP agent, Zed external agent, JetBrains ACP, Neovim AI agent, avante acp, local AI agent Zed
---

`localpilot --acp` runs the LocalPilot agent as an [Agent Client Protocol](https://agentclientprotocol.com) server: JSON-RPC over stdin and stdout, one message per line. Editors that speak ACP start it as a subprocess and show the conversation, tool calls, plans and approval prompts in their own UI. The agent is the same one as in VS Code and the terminal: same tools, skills, rules, memory, MCP servers and providers.

The [Visual Studio extension](visual-studio.md) uses this same server: it bundles the CLI and starts `localpilot --acp` itself, so the steps below are only for other editors.

You need the `localpilot` command on your PATH (**LocalPilot: Install 'localpilot' CLI in PATH** in VS Code). Settings come from the same places as for the CLI (see [Terminal & CLI](terminal-and-cli.md#settings)).

## Zed

Add an agent server to Zed's `settings.json`:

```json
{
  "agent_servers": {
    "LocalPilot": {
      "command": "localpilot",
      "args": ["--acp"]
    }
  }
}
```

Open the Agent Panel and start a new **LocalPilot** thread. Use the full path (for example `/Users/you/.local/bin/localpilot`) if Zed does not see your shell's PATH.

## JetBrains IDEs

In IDEs with ACP support in the AI Assistant, add the agent to `~/.jetbrains/acp.json`:

```json
{
  "agent_servers": {
    "LocalPilot": {
      "command": "/Users/you/.local/bin/localpilot",
      "args": ["--acp"]
    }
  }
}
```

LocalPilot then appears in the AI chat's agent picker.

## Neovim

Plugins that drive ACP agents take the same command. With avante.nvim:

```lua
require('avante').setup({
  provider = 'localpilot',
  acp_providers = {
    localpilot = { command = 'localpilot', args = { '--acp' } },
  },
})
```

CodeCompanion.nvim and other ACP clients work the same way: point them at `localpilot --acp`.

## What the editor gets

- **Sessions.** Each new thread is a LocalPilot session saved for its folder, like a CLI session: `localpilot -r` and VS Code's history (marked **CLI**) list it, and the editor can reopen it (`session/load` replays the conversation).
- **Streaming.** The answer, the model's reasoning, each tool call with its status and output, and the agent's checklist (as the plan) stream into the editor.
- **Approvals.** Nothing is approved automatically: every file edit, command, network call or MCP tool call becomes a permission prompt with **Allow**, **Always allow … in this session** and **Reject**. "Always" never covers deletes, and your organization's policy still applies. In this mode `approvals.*` settings of `always` or `safe` count as `ask` (a kind set to `never` stays refused), and auto mode's reviewer model is off. Start with `localpilot --acp --yes` only if you want every action approved.
- **Mode and model.** The editor's mode picker offers Agent, Multitask, Debug, Plan and Ask; the model picker lists the models of your providers. Both are also offered as session config options.
- **Context.** Text, files the editor embeds, file links and images are passed to the agent.
- **Editor buffers.** When the editor offers its file system (`fs.readTextFile` / `fs.writeTextFile`), the agent reads files through it, unsaved changes included, and saves its edits through it, so they land in the editor's buffer and its undo history.
- **Cancel.** Stopping in the editor stops the run, as Ctrl+C does in the terminal. The prompt answers `cancelled`, and a permission prompt still open counts as refused.
- **Folders.** `cwd` in `session/new` and `session/load` must be an absolute path to an existing folder.
- **Slash commands.** After `session/new` and `session/load` the agent sends `available_commands_update` with the commands it handles: `/mode`, `/model`, `/compact`, `/cost`, `/context`, `/clear`, `/skills`, `/agents`, `/memory`, `/mcp`, `/commands`, `/skill`, `/agent`, then your skills, custom commands and MCP prompts, each with its input hint. A prompt that starts with one of them works as in the terminal: `/cost` and the other reports come back as the answer without a model request, `/mode` and `/model` switch the chat (the editor's pickers follow through `config_option_update`), and skills and custom commands run a turn with their prompt and model. Without `--yes`, a custom command's `allowed-tools` do not skip the editor's approval prompt, and each of its `` !`command` `` lines asks before it runs. Any other `/word` is sent as typed.

### LocalPilot extensions

The agent also serves a few extension methods (ACP reserves names starting with `_`). Clients can check for them in `agentCapabilities._meta.localpilot.methods` in the `initialize` result (the list holds only the methods this build serves), and `_meta.localpilot.slashCommands: true` says the agent advertises and runs slash commands as described above:

| Method | Params | Result |
|---|---|---|
| `_localpilot/session/list` | `cwd` | `sessions`: `sessionId`, `title`, `updatedAt` (ms), `messageCount`, `pinned` |
| `_localpilot/session/rename` | `sessionId`, `cwd`, `title` | `{}` |
| `_localpilot/session/delete` | `sessionId`, `cwd` | `{}` (a chat that is running a prompt is refused) |
| `_localpilot/code/plan` | `code`, `current` (the file's text, absent for a new file) | `kind`: `create`, `replace`, `merge` (with `text`, `from`, `to`), `partial` or `same`; the same rules as **Apply** on a code block in VS Code |
| `_localpilot/complete` | `prefix` (text before the cursor), `suffix`, `path`, `language` | `text` to insert at the cursor (empty: nothing to add), `model`; the completion model's fill-in-the-middle with the post-processing of VS Code's gray text |
| `_localpilot/edit` | `target` (whole lines to rewrite), `instruction`, `before`, `after` (up to 40 lines each), `path`, `language`, `editor` | `code`: the replacement for `target`; an error when the reply was cut off |
| `_localpilot/commitMessage` | `cwd` (in a Git repository), `notes` | `message`, `staged` (false: it describes unstaged changes), `empty: true` when there is nothing to describe |
| `_localpilot/session/steer` | `sessionId`, `text`, `images` (base64, optional) | `queued: true` and an `id` when a prompt runs (the loop reads the message at its next step), else `queued: false` |
| `_localpilot/session/unsteer` | `sessionId`, `id` | `removed`: false when the loop already read it |
| `_localpilot/session/stopWorker` | `sessionId`, `childId` | `stopped`: one background worker of the running prompt stops, the rest go on |
| `_localpilot/session/turns` | `sessionId` | `turns`: `n`, `index` (message index), `prompt`, `checkpoint` (files can be restored), `files` |
| `_localpilot/session/rewind` | `sessionId`, `cwd`, `index`, `type`: `both`, `workspace` (files) or `task` (conversation) | `ok`, `message`, `prompt` (the turn's message); `session/load` then replays the rewound chat |
| `_localpilot/session/pin` | `sessionId`, `cwd`, `pinned` | `pinned` |
| `_localpilot/session/export` | `sessionId`, `cwd` | `title`, `markdown` |
| `_localpilot/session/search` | `cwd`, `query` | `sessions`: `sessionId`, `title`, `updatedAt`, `snippet` (the matching line), `pinned` |
| `_localpilot/mentions/search` | `cwd`, `query` (what follows `@`) | `items`: `ref`, `label`, `detail`, `kind` (`file`, `folder`, `special` for `codebase`/`workspace`/`git`, `url`) |

`session/set_mode` (and `/mode`) also take `auto` (each message picks its mode with the task router) and the specialists (`architect`, `review`, `test`, `refactor`, `explain`, `terminal`, `project`), which run in their base mode. A prompt's `@codebase`, `@workspace`, `@git` and `@https://…` mentions are read and attached (a URL after a network approval).

**Chat events.** A client that sets `clientCapabilities._meta.localpilot.events: true` in `initialize` also receives `_localpilot/session/event` notifications, `{ sessionId, event: { kind, … } }`: `context` (`contextTokens`, `contextWindow`), `usage` after each turn (`in`, `out`, `cached`, `costUsd`, `durationMs`, `model`, the chat's `totalTokens` and `totalCostUsd`), `worker` (`childId`, `status`, `agent`, `label`, `activity`), `plan_ready` (`title`, `summary`, `file`, `steps`), `steer` (`ids` the loop read), `steer_leftover` (`texts` it never read; send them as the next prompt), `auto_mode`, `compaction`, `memory`, `route`, `retry`, `budget` and `recovery`. Finished tool calls carry `_meta.localpilot` (`exitCode`, `durationMs`, `tests` with `passed`, `failed`, `skipped`, `failures`), and a running command's `tool_call_update` carries its output so far. Clients that do not opt in get none of this.

Settings and management (used by the Visual Studio extension's **LocalPilot Settings** page). Each one runs the CLI's own command, the same code as `localpilot providers`, `secrets`, `mcp` and `/settings`, and the action methods answer `{ ok, message }` with what the command printed. Secret values are write-only: no method returns one.

| Methods | What they do |
|---|---|
| `_localpilot/manage/info`, `_localpilot/manage/dashboard` (`days`) | Version, Node.js, config, log and secret-store paths; usage totals from the local telemetry store (runs, tokens, cost, tool calls, top models) |
| `_localpilot/providers/list` (`probe`), `/presets`, `/add` (`target`, `id`, `key`, `name`), `/test` (`id`), `/setKey` (`id`, `key` or `remove`), `/setEnabled` (`id`, `enabled`), `/remove` (`id`) | Providers with key state and reachability, and `localpilot providers …` |
| `_localpilot/models/list`, `/setDefault` (`id`), `/pull` (`model`, `target`: `ollama`, `docker` or `lmstudio`), `/jobs`, `/cancel` (`jobId`), `/startOllama` | Models of every provider, the default model, and downloads with progress through the model manager (a name the runtime would refuse is refused) |
| `_localpilot/models/gallery` (`source`: `ollama`, `docker` or `huggingface`; `q`, `capability`, `sort`, `page`), `/galleryTags` (`source`, `name`) | The model gallery: search results (`models`, `hasMore`, or `error`), and a model's versions, each with the downloads it offers (`installs`: `target` and `ref` for `/pull`) |
| `_localpilot/settings/get`, `/set` (`key`, `value`) | `defaultModel`, `approvals.*`, `approvals.dangerousAlwaysAsk`, `maxIterations` (5–500), `memory.enabled`, `telemetry.enabled`, saved to `~/.localpilot/config.json`. `get` also returns `locked` and `disabledOptions` (what the organization's policy decides); `set` refuses those. A config.json changed by another process is re-read first |
| `_localpilot/mcp/list`, `/add` (`name`, `target`, `scope`), `/setEnabled`, `/remove`, `/auth` (`name`) | `localpilot mcp …`; `auth` signs in to a remote server in the system browser |
| `_localpilot/skills/list`, `/setEnabled` (`name`, `enabled`), `/remove` (`name`) | Installed skills (with their `SKILL.md` path and whether they can be deleted) and subagents; disabling writes `skills.disabled` |
| `_localpilot/secrets/list`, `/set` (`name`, `value`), `/delete` (`name`) | The encrypted secret store: names, what uses each, dates |
| `_localpilot/memory/list`, `/save` (`name`, `content`, `scope`), `/delete` (`name`, `scope`) | Instruction files in force and memory notes; `save` writes a note (replacing one with that name) |

The usual CLI options apply: `-C <dir>` for the default folder, `-m <provider/model>`, `--no-mcp`, `--trust-workspace`, `--data-dir`. Logs go to stderr and to the CLI log file (`localpilot doctor log`); stdout carries protocol messages only.
