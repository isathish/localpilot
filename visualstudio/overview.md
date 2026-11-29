# LocalPilot for Visual Studio

**The AI coding agent that runs on your machine.** LocalPilot reads your solution, edits files, runs builds and tests and asks before every change, on models you serve with **Ollama**, **LM Studio**, **llama.cpp**, **vLLM** or **Docker Model Runner**, or on **OpenAI**, **Claude**, **Gemini**, **OpenRouter**, **Groq** and more with your own key. No subscription, no account, no telemetry.

It is the same agent as [LocalPilot for VS Code](https://marketplace.visualstudio.com/items?itemName=localpilot.localpilot-agent) and the `localpilot` CLI: same tools, skills, rules, memory, MCP servers and settings.

## Features

- **Right where Copilot Chat would be**: the LocalPilot chat docks next to Solution Explorer and opens when Visual Studio starts, with or without a solution. Open it from **View > LocalPilot Chat**, the Standard toolbar, **Extensions** or <kbd>Ctrl+\\</kbd>, <kbd>Ctrl+L</kbd>.
- **Works with no code open**: without a solution it chats in `%USERPROFILE%\LocalPilot`, and moves to your solution's folder when you open one.
- **A real chat**: suggestions to start from, Enter to send, streamed answers that the list follows (with **Jump to latest** when you scroll up), **Copy**, **Insert at cursor** and **Apply to file** on every code block, the model's reasoning (collapsed), every step with its status, the agent's plan, **Retry** on errors, and your chats under **Chats** with Rename and Delete.
- **Slash commands**: type `/` for `/compact`, `/cost`, `/context`, `/mode`, `/model`, your skills and custom commands, as in the CLI.
- **Context like Copilot**: the current file, **Ask LocalPilot** and **Add Selection to Chat** in the editor, **Add File to LocalPilot Chat** in Solution Explorer, a file picker, and `#file:path` in your message.
- **Modes and models**: Agent, Ask, Plan, Debug and Multitask; pick any model of your providers.
- **Approvals**: every edit, command, network call and MCP tool waits for **Allow once**, **Allow for this chat** or **Deny**.
- **Review edits**: the agent reads your unsaved buffers and writes through Visual Studio's editor, so **Undo** and source control see every change. Each changed file has **Diff** (Visual Studio's diff viewer), **Keep** and **Undo**, plus **Keep all** / **Undo all**.
- **LocalPilot Settings** (View menu): a settings page like VS Code's. Dashboard of usage and cost; providers with Test, keys (masked, encrypted) and presets; models with Set as default and Ollama downloads; approval presets and levels; MCP servers; secrets; memory; paths and logs.
- **Setup help**: a bar explains what is missing (Node.js, a model server, models) with the fix, such as **Download Node.js** or **Start Ollama**.
- **Native look**: Visual Studio's theme colours, font and icons, keyboard access keys and screen-reader names throughout.

## Requirements

- Visual Studio 2022 17.14 or later, or Visual Studio 2026 (Community, Professional, Enterprise; x64 and Arm64).
- [Node.js](https://nodejs.org/en/download) 18.17 or newer (the LTS is recommended).
- A model: for example [Ollama](https://ollama.com) with `ollama pull qwen3:8b`, or a cloud key.

## Learn more

- [Visual Studio guide](https://isathish.github.io/localpilot/docs/visual-studio/)
- [Website](https://isathish.github.io/localpilot/) · [Source](https://github.com/isathish/localpilot) · MIT License
