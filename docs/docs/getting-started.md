---
title: Getting started
description: Install LocalPilot, get a local model running, and accept your first agent edit. Includes hardware expectations.
permalink: /docs/getting-started/
---

These steps take you from nothing installed to your first accepted edit. You need VS Code 1.104 or later.

Using Visual Studio? LocalPilot has an extension for Visual Studio 2022 version 17.14 and later, and Visual Studio 2026, on the [Visual Studio Marketplace]({{ site.vs_marketplace }}). Its setup is on the [Visual Studio]({{ '/docs/visual-studio/' | relative_url }}) page; the hardware and model advice below applies to it too.

## What your machine can run

LocalPilot runs models on your own hardware, so your RAM and GPU decide which models are practical. It works out a model budget from your hardware:

| Hardware | Model budget |
|---|---|
| Apple Silicon (unified memory) | 50% of RAM up to 8 GB, 60% up to 16 GB, 70% above that |
| Dedicated GPU with 4 GB+ VRAM | About VRAM minus 1 GB, up to 1.5× VRAM when there is enough system RAM |
| CPU only | Half of RAM |

As a rough guide, a 7B coding model needs about 8 GB of RAM, and 14B to 32B models need 16 to 32 GB. **Settings → Models** shows your budget and marks each model as fits, tight or too big.

Small local models are weaker than frontier cloud models. They handle focused tasks well. Expect to break large tasks into smaller ones and to review edits carefully.

To run very large mixture-of-experts models on a normal machine, see colibri in [Models & providers]({{ '/docs/models/' | relative_url }}). Those models stream from disk and are slow.

## 1. Install the extension

Pick one:

- **Marketplace:** search for *LocalPilot Agent* in the Extensions view, or run:

  ```bash
  code --install-extension {{ site.extension_id }}
  ```

- **VSIX from GitHub:** download `localpilot.vsix` and `SHA256SUMS.txt` from the [latest release]({{ site.releases }}). Verify the file, then install it:

  ```bash
  sha256sum -c --ignore-missing SHA256SUMS.txt          # Linux, Git Bash
  shasum -a 256 -c --ignore-missing SHA256SUMS.txt      # macOS
  code --install-extension localpilot.vsix
  ```

  The check prints `localpilot.vsix: OK` when the file is intact. You can also use **Extensions view → ··· → Install from VSIX…**.

## 2. Open LocalPilot

Click the LocalPilot icon in the Activity Bar, or press <kbd>⌘⇧L</kbd> (<kbd>Ctrl+Shift+L</kbd> on Windows and Linux).

On first launch the **Setup** screen opens. Its three steps are shown at the top (**Find server**, **Choose model**, **Approvals**), with a check mark on the steps you have finished. The first one looks for running model servers on their default ports.

![Setup step 1: LocalPilot found Ollama with 3 models and Docker Model Runner with 1; LM Studio is not running. Below the list: add a custom endpoint or use a cloud API]({{ '/assets/screenshots/setup-detect.png' | relative_url }})

## 3. Get a model

**Prefer a cloud model?** In the setup screen, click **Use a cloud API…**, pick OpenAI, Claude, Gemini, OpenRouter, Groq or another provider, and paste your API key. The key goes to LocalPilot's encrypted secret store, unlocked by your OS keychain and shared with the `localpilot` CLI. See [Cloud models]({{ '/guides/cloud-models-vscode/' | relative_url }}). You can add a local model later; automatic picks then prefer it.

If you have no model server, let LocalPilot set one up:

1. In the setup screen, click the button it offers: **Install Ollama & starter model**, **Start Ollama & download starter model** or **Download starter model**. It shows which models it will download and their size.
2. Wait for the download. LocalPilot installs the official Ollama build in the background without admin rights, starts it and shows progress. If that fails, it falls back to the official install script in a terminal.

The starter model depends on your model budget:

| Budget | Agent model | Download |
|---|---|---|
| 9 GB or more | Gemma 4 e4b (tools and vision) | 6.6 GB |
| 4 to 9 GB | Gemma 4 e2b (tools and vision) | 4.6 GB |
| Under 4 GB | Llama 3.2 3b or 1b, or a tiny SmolLM2 | 2.0 GB or less |

When it also fits, LocalPilot adds `starcoder2:3b` (1.7 GB) for inline completions. Details are in [Automatic setup]({{ '/docs/models/#automatic-setup' | relative_url }}).

If you already run a server, LocalPilot detects it on these default endpoints:

| Server | Default endpoint |
|---|---|
| [Ollama](https://ollama.com) | `http://localhost:11434` |
| [LM Studio](https://lmstudio.ai) | `http://localhost:1234/v1` (start the server in the *Developer* tab) |
| [llama.cpp](https://github.com/ggml-org/llama.cpp) `llama-server` | `http://localhost:8080/v1` |
| [vLLM](https://docs.vllm.ai) | `http://localhost:8000/v1` |

Auto-detection also probes Docker Model Runner, Jan, SGLang, KoboldCpp and Docker containers of known model servers. Any other OpenAI-compatible server can be added under `localpilot.providers`. See [Models & providers]({{ '/docs/models/' | relative_url }}).

## 4. Pick a model and approval level

1. Choose a default model. The wizard recommends one that supports tool calling, which Agent mode needs.
2. Choose how much the agent may do without asking: *Careful*, *Balanced* or *Autonomous*. You can change this later.
3. Click **Finish & open chat**.

![Setup step 2: choosing a default model from the servers that were found, with the recommended one marked]({{ '/assets/screenshots/setup-model.png' | relative_url }})

![Setup step 3: Careful, Balanced (the default) or Autonomous, and an optional switch for inline completions]({{ '/assets/screenshots/setup-approvals.png' | relative_url }})

You can rerun the wizard with *LocalPilot: Open Setup*. To switch models later, use the picker under the composer or the model name in the status bar. If no model is found, the empty chat shows a **No local models found** card with **Set up automatically**, **Refresh models** and **Manage models**, and the picker says *Set up a model*.

## 5. Run your first task

1. Open a project folder.
2. Check the mode. A new chat shows it as a card under the heading, for example **Agent mode** · *Edit files, run commands, verify* · `edits files`; the same mode is the pill at the start of the composer. Click either one to change it. In **Auto** mode the card says how it picks: each message runs in Ask, Plan, Agent, Debug or a specialist, depending on what it asks.
3. Type a small, concrete task, for example:

   > Add input validation to the login form and write tests for it.

4. Watch the agent read files, edit them and run checks. With the *Balanced* preset (the default), shell commands and deletes wait for your approval.

## 6. Review and accept the edit

The changes bar above the composer lists every file the agent changed. Click a file to see a diff.

- **In a git repository** the agent works in an isolated copy of your project (a git worktree) by default. The bar reads *N files changed in isolated copy*. Click **Apply all** to bring the changes into your folder as uncommitted edits, or **Discard all**. Each file also has its own **Apply** and **Discard**.
- **Outside git**, or with `localpilot.worktrees.mode` set to `off`, the agent edits your files directly. Use **Accept all** / **Reject all**, or accept and reject per file.

Rejecting restores the exact content from before the agent's edit.

## Rate LocalPilot

After you have used LocalPilot for a few days (eight successful runs), a small card above the message box asks *How is LocalPilot working for you?* and shows its current rating on the VS Code Marketplace. Pick a number of stars:

<p><img src="{{ '/assets/screenshots/rating-card.png' | relative_url }}" alt="The rating card above the composer: How is LocalPilot working for you?, the Marketplace average of 4.6 from 23 ratings, four of five stars picked, Later and Don&#39;t ask again" width="420"></p>

- **4–5 stars:** **Rate on Marketplace** opens the Marketplace review form. You sign in there and post the rating; extensions cannot post ratings for you.
- **1–3 stars:** **Report an issue** opens a GitHub issue with your LocalPilot version and platform filled in, and **Rate on Marketplace** is offered too.

**Later** asks again in about six weeks (at most three times); **Don't ask again** stops it. Your stars are kept on this machine only. You can rate at any time with **LocalPilot: Rate LocalPilot** in the Command Palette, or **Rate LocalPilot** under Help in Settings. In editors that do not use the VS Code Marketplace (Cursor, VSCodium), the link goes to the GitHub repository instead.

## Next steps

- [Agent modes]({{ '/docs/agent-modes/' | relative_url }}): Agent, Multitask, Debug, Plan and Ask.
- [Parallel agents]({{ '/docs/parallel-agents/' | relative_url }}): several agents, worktrees and Best of N.
- [Skills & subagents]({{ '/docs/skills-and-agents/' | relative_url }}): teach it your conventions.
- [Configuration]({{ '/docs/configuration/' | relative_url }}): every setting.
- [Privacy]({{ '/privacy/' | relative_url }}): what leaves your machine.
