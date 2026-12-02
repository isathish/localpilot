---
layout: docs
title: Local AI coding agent for Visual Studio 2026 (GitHub Copilot alternative)
description: LocalPilot is a free, MIT-licensed AI coding agent for Visual Studio 2022 17.14 and later and Visual Studio 2026. It runs on Ollama, LM Studio or your own cloud key, with approvals, edit review and a settings page, and no account.
permalink: /guides/visual-studio-ai-agent/
keywords: Visual Studio AI agent, Visual Studio 2026 AI, Visual Studio 2026 extension, local AI Visual Studio, Ollama Visual Studio, Copilot alternative Visual Studio, offline AI Visual Studio, Visual Studio local LLM
---

If you work in Visual Studio and want an AI coding agent that runs on your own hardware, LocalPilot has an extension for Visual Studio 2022 version 17.14 and later, and Visual Studio 2026. It is free and MIT-licensed, and it needs no account. It runs against model servers on your machine, such as Ollama, LM Studio, llama.cpp or vLLM, or against a cloud model with your own key. Your code goes only to the model servers you configure, which are all on `localhost` by default. The trade-off is the same as anywhere else: local models are weaker than the frontier cloud models that GitHub Copilot uses.

It is the same agent as the [VS Code extension]({{ site.marketplace }}) and the `localpilot` CLI, with the same tools, skills, rules, memory, MCP servers, providers and settings. If you already use LocalPilot elsewhere, Visual Studio picks up the same servers, keys and default model.

## Install

You need Visual Studio 2022 version 17.14 or later, or Visual Studio 2026 (Community, Professional or Enterprise, x64 or Arm64), and [Node.js](https://nodejs.org/en/download) 18.17 or newer.

1. In Visual Studio, open **Extensions > Manage Extensions**, search for **LocalPilot** and install it, or get it from the [Visual Studio Marketplace](https://marketplace.visualstudio.com/items?itemName=localpilot.localpilot-visualstudio). Restart Visual Studio.
2. Serve a model, for example:

   ```bash
   ollama pull qwen3:8b
   ```

   LocalPilot finds Ollama, LM Studio, llama.cpp and vLLM on their usual ports. For a cloud model, add the provider in **View > LocalPilot Settings > Providers** and paste the key.
3. The **LocalPilot** chat docks next to Solution Explorer when Visual Studio starts. Open it any time with **View > LocalPilot Chat** or <kbd>Ctrl+\</kbd>, <kbd>Ctrl+L</kbd>.

If something is missing, a bar under the chat's status line names it and offers the fix: **Download Node.js**, **Start Ollama**, **Open settings**, **Retry** or **Restart LocalPilot**.

## What you get

- **A chat where Copilot Chat would be.** Docked next to Solution Explorer, with or without a solution open. Without one, it chats in `%USERPROFILE%\LocalPilot` and moves to your solution's folder when you open one.
- **Modes and models.** Agent, Ask, Plan, Debug and Multitask, and any model of your providers for each chat.
- **Approvals.** Every edit, command, network call and MCP tool waits for **Allow once**, **Allow for this chat** or **Deny**.
- **Edits you can review and undo.** The agent reads your unsaved buffers and writes through the editor, so <kbd>Ctrl+Z</kbd> and source control see each change. Every changed file has **Diff** (Visual Studio's diff viewer), **Keep** and **Undo**, plus **Keep all** and **Undo all**.
- **Context.** The current file, **Ask LocalPilot** and **Add Selection to Chat** in the editor, **Add File to LocalPilot Chat** in Solution Explorer, a file picker, and `#file:path` in your message.
- **Code blocks.** **Copy**, **Insert at cursor**, and **Apply** to the file the block names, shown in the diff viewer before it is written.
- **Slash commands.** Type `/` for `/compact`, `/cost`, `/context`, `/mode`, `/model`, `/skills`, `/memory`, your skills and custom commands.
- **Chats.** Reopen, rename and delete earlier chats. They are shared with the CLI and VS Code's history.
- **LocalPilot Settings.** **View > LocalPilot Settings** opens a page with a usage and cost dashboard, providers (Test, Enable, Disable, masked keys in the encrypted store), models (Set as default, Ollama downloads), approval presets, MCP servers, secrets, memory and paths. Everything is saved where the CLI and VS Code read it.
- **Right-click actions.** **Explain with LocalPilot** and **Fix Errors with LocalPilot** in the editor and Solution Explorer.

## Compared with GitHub Copilot in Visual Studio

| | LocalPilot | GitHub Copilot |
|---|---|---|
| Models | Any local or self-hosted model, or a cloud key you add | Cloud models from GitHub's service |
| Account needed | No | GitHub sign-in |
| Works with no internet | Yes, once a model is downloaded | No |
| Agent with approvals | Yes | Yes |
| Cost | Free (MIT) | Free tier and paid plans |
| Answer quality | Depends on your local model and hardware, or the cloud model you pick | Frontier cloud models |

Features and plans change, so check GitHub's documentation before you decide. The [GitHub Copilot alternative]({{ '/guides/github-copilot-alternative/' | relative_url }}) guide covers the trade-offs in more depth.

## What to know

- **Node.js is required.** The extension bundles the LocalPilot CLI and runs it with your Node.js. Set **Node.js path** in **Tools > Options > LocalPilot** if it is installed somewhere unusual.
- **Model strength.** A 7B–14B local model handles focused fixes and explanations; large refactors go better with a 32B model or a cloud model.
- **Some features are VS Code only for now.** Parallel agents in worktrees, inline completions and the Markdown and PDF viewers are in the VS Code extension.

Next: [Visual Studio]({{ '/docs/visual-studio/' | relative_url }}) · [Models & providers]({{ '/docs/models/' | relative_url }}) · [Troubleshooting]({{ '/docs/troubleshooting/' | relative_url }}#visual-studio)
