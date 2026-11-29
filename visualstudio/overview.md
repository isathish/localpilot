# LocalPilot for Visual Studio

**The AI coding agent that runs on your machine.** LocalPilot reads your solution, edits files, runs builds and tests and asks before every change, on models you serve with **Ollama**, **LM Studio**, **llama.cpp**, **vLLM** or **Docker Model Runner**, or on **OpenAI**, **Claude**, **Gemini**, **OpenRouter**, **Groq** and more with your own key. No subscription, no account, no telemetry.

It is the same agent as [LocalPilot for VS Code](https://marketplace.visualstudio.com/items?itemName=localpilot.localpilot-agent) and the `localpilot` CLI: same tools, skills, rules, memory, MCP servers and settings.

## Features

- **LocalPilot chat** (Tools > LocalPilot Chat): streamed answers, the model's reasoning (collapsed), every tool call with its status and output, and the agent's plan.
- **Modes and models**: Agent, Ask, Plan, Debug and Multitask; pick any model of your providers.
- **Approvals**: every edit, command, network call and MCP tool waits for **Allow once**, **Always for this chat** or **Deny**.
- **Edits through the editor**: the agent reads your unsaved buffers and writes through Visual Studio's editor, so **Undo** and source control see every change. **Open diff** compares a changed file with its text before the agent touched it.
- **Context menu**: *Ask LocalPilot about Selection*, *Explain This File* and *Fix Errors in This File*, in the editor and in Solution Explorer.

## Requirements

- Visual Studio 2022 17.14 or later, or Visual Studio 2026 (Community, Professional, Enterprise; x64 and Arm64).
- [Node.js](https://nodejs.org/en/download) 18.17 or newer (the LTS is recommended).
- A model: for example [Ollama](https://ollama.com) with `ollama pull qwen3:8b`, or a cloud key.

## Learn more

- [Visual Studio guide](https://isathish.github.io/localpilot/docs/visual-studio/)
- [Website](https://isathish.github.io/localpilot/) · [Source](https://github.com/isathish/localpilot) · MIT License
