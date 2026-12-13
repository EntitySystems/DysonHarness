# DysonHarness

DysonHarness is an app for working on a software project with AI. You talk to one **agent** — a conversation with a model that can read the project and act on it. That agent can send other agents to look through the code, write a plan, make the change, and review it. You stay in the conversation. From [EntitySystems](https://github.com/EntitySystems).

Website: [dysonharness.com](https://dysonharness.com/)

> **Early development.** This project is still in early production and is **not even in beta**. Expect change, rough edges, and unfinished parts.

![The scripted Meta Agent demo on the built-in Demo Mock provider: a planning drone writes a plan, a coordinator builds it with drones behind a live A2UI build card, an A2UI backfill chart, a shard-key question and a schema visualization](docs/images/demo-mock-provider.gif)

*Recorded against the built-in **Demo Mock** provider. No model account is needed. ([MP4](docs/images/demo-mock-provider.mp4))*

## Features

**Agents and sessions**

- Sessions in Ask, Plan, Work, Bug Review and Security Review modes, with Explore and Drone subagents: [engine](docs/engine/README.md#agent-modes)
- Staged, parallel MCP-style tool harness: files, grep, shells and long-running shells, web search and fetch, image tools: [engine](docs/engine/README.md#mcp-access)
- Per-session git worktrees, a Change Stream of every file write, todos, interrupts, and context compaction: [work directories](docs/storage/work-directories.md#session-git-worktrees) · [file changes](docs/storage/file-changes.md)
- Optional automatic bug review when a tracked task finishes: [engine](docs/engine/README.md#automatic-code-review)
- Custom MCP servers per work directory (`.dyson/mcp`), and plugin import (Agent Plugins, Codex, Cursor) with review before install: [work directories](docs/storage/work-directories.md#custom-mcp-dysonmcp) · [plugins](docs/engine/README.md#plugin-subsystem)

**Meta Agent orchestration**

- One Meta Agent conversation per work directory that dispatches work and never edits files itself: [meta-agent](docs/engine/meta-agent.md)
- Drones in their own git worktrees that merge back on completion (at most three at once), plus Explore agents and bug/security reviews: [meta-agent](docs/engine/meta-agent.md#meta-agent-drone-catalog)
- Plans you can read, comment on and **Build**, plus scratch files and tracked tasks: [plans](docs/storage/plans.md) · [scratch](docs/storage/scratch.md)
- Question cards, A2UI surfaces (forms, charts, tables, media) and HTML visualizations inline in the chat: [meta-agent](docs/engine/meta-agent.md#toolset-allowlist-strip) · [HTML visualizations](docs/engine/README.md#html-visualizations)
- Voice mode with a wake name and a voice sidecar (Windows): [meta-agent](docs/engine/meta-agent.md#voice-mode)
- GitHub Actions pipeline status on the Meta page: [pipelines](docs/engine/README.md#pipelines-version-control-providers)

**Rules, skills and models**

- `openrules.json` rules and skills, auto-included or loaded on demand: [openrules](docs/openrules/README.md)
- OpenAI-compatible providers, direct OpenRouter and OrcaRouter, native xAI Grok and ChatGPT Codex sign-in, managed CLIProxy providers, and Ollama: [inference providers](docs/inference-providers/README.md)
- A Demo Mock provider and a scripted Meta Agent demo for trying the app with no account: [UI](docs/ui/README.md#demo-mode)
- Usage analytics per model and work directory: [UI](docs/ui/README.md#routes)

**Desktop and remote**

- Agent browser window for agents (Windows WebView2 and macOS WKWebView hosts): [webview](docs/packaging/webview.md)
- Opt-in LAN remote access: HTTPS hub, mDNS discovery, 6-digit pairing approved on the desktop: [remote](docs/remote/README.md)
- Remote PCs: another DysonHarness desktop can pair and drive this PC's Meta Agent: [remote](docs/remote/README.md#desktop-client) · [UI](docs/ui/README.md#remote-pcs-master-machines)
- Continuous releases: Windows MSI (x64 and arm64), a signed macOS pkg, zips for Windows, Linux and macOS, and an in-app updater: [releases](docs/packaging/releases.md)

## Mobile apps

Native remote clients for the desktop, on the same LAN: Android (Kotlin, Jetpack Compose) and iOS (SwiftUI). They are views of your PC. The agents still run on the desktop. Details: [docs/mobile](docs/mobile/README.md) · feature matrix: [mobile/PARITY.md](mobile/PARITY.md).

- Find a desktop by mDNS or `host:port`, pin its certificate, and pair with a 6-digit code you allow on the desktop
- Work directories and sessions, with the Meta Agent first; live conversations, a composer with image attachments and Stop, and a model and effort picker
- Meta panel: the live agent tree and agent logs, plans with comments and **Build**, and a Questions tab
- Question cards and A2UI surfaces drawn natively (every desktop catalog component), plus message action buttons and a file viewer
- Share to Dyson from the system share sheet, and attention notifications (question asked, run finished, agent blocked or failed)
- Android can keep the connection alive in the background and reconnect on a schedule. iOS cannot: it reconnects when the app comes to the front, so its notifications fire only while the app is running. A few iOS rows are still partial (catch-up resync after reconnect, the Local Network prompt copy, parts of accessibility); see PARITY.md

## Meta Agent mode

This is the main way to use DysonHarness. It has its own page. It is not a mode you pick inside an ordinary chat.

You have one Meta Agent conversation per **work directory** — the folder the app treats as the project. You type to it. On the Windows app you can also speak. You do not manage a crowd of chats. Other agents run in the background, and what they finish comes back to this same conversation.

What you see there is written for a person: a short update, a question when a choice is yours, and buttons to open a plan, a file, or a web link. The steps, the tool calls, and the reasoning stay out of this view. **Open full session** shows the same conversation with that detail on. **Tasks** lists what the agent is tracking. Live cards beside the chat show the agents it has sent, including agents those agents sent. You can browse the project's files from the same page. You can stop the whole run.

The Meta Agent sends the work out. It does not edit the project itself.

- **Plans.** It can send an agent to study the project and write a plan. A **plan** is a written design of a change, kept with that project, not a loose note in the chat. Plans sit in a column next to the conversation. Open one to read it or leave a comment. **Build** asks the Meta Agent to carry the plan out. The app does not start that work by itself.
- **Builds.** The agent that changes files works in its own copy of the project, so it does not edit the copy you have open. When it finishes, that copy is merged back. If the two copies disagree, the merge stops and that agent is marked failed. The Meta Agent can then send another agent to sort the conflict out. A change is usually one agent that owns the whole job. Separate agents run side by side only when they do not touch the same files. At most three of those copies run at once.
- **Reviews.** It can send an agent to look for bugs, or one to look for security problems. Those reviews report what they find. They do not change the project.

You can switch work directories without leaving the app. Each one keeps its own Meta Agent conversation, its own plans, and its own agents. The Meta Agent can switch the active project only when that project is the one on screen. If you are looking at another project, it asks you to change directories instead of switching out from under you.

Long Meta Agent conversations are trimmed so they stay within a fixed size.

## The results stay technical

It is easy, with AI, to receive code you cannot read and a summary that hides the real change. DysonHarness is for the opposite. The point is that you can still understand the project and own it.

This README is plain language. The product's results are not dumbed down.

A plan names the real parts of the project, the real change, and why. A build is a concrete edit to those parts, not a paraphrase of what might be done. A review talks about the actual problem it found. When the Meta Agent speaks, or posts a short update, that line is the plain version. The precise version is in the plan, in the files, and in the full session: names, steps, and reasons, specific enough that you can follow them and disagree.

The agents read the codebase you pointed them at. They are not asked to invent a simpler project, or to replace your code with something you are not meant to look at.

## Sessions and work directories

The home screen is an ordinary session: one conversation, one project. You choose how that conversation behaves. **Ask** is for questions. **Plan** is for designing a change before anyone edits. **Work** is for doing the change. From there, the agent can send an **Explore** agent to research and a **Drone** to implement. Their reports come back into the same conversation. You can keep several sessions for one project and resume them later.

Switching the work directory switches the project. The session list is for the project you have open.

An ordinary Plan-mode plan is built from that session. Meta Agent plans are separate: they belong to the project and are built from the Meta Agent page.

You can preview an agent plugin package (Agent Plugin, Codex, or Cursor) and install it only after you accept what it is allowed to do. Nothing in that package runs during the preview.

## Models

Models are set under **Settings → Models**. DysonHarness talks to OpenAI-compatible providers. A demo provider is there for trying the screens with no account.

It is built for capable models. A smaller model can lose track once several agents are working at once. Limiting which tools a mode may use helps a little. It is not a fix.

Models this project has been used with:

- GLM 5.2 and GLM 4.7
- Kimi K2.7 Code and Kimi K3
- GPT 5.6 Luna/Terra and GPT 5.6 Sol
- Claude Sonnet 5, Claude Opus 5, and Claude Fable 5.1
- Grok 4.6, with native xAI sign-in under Settings → Models → Grok Build (xAI)

On the Meta Agent page you pick the model, and how hard it should think, for that conversation. You do not set how much of the conversation it keeps. That limit is fixed.

## Voice

Voice belongs to Meta Agent, and only in the Windows app. Set it up under **Settings → Voice**: a speech-to-text model, a text-to-speech model, and the ways your agent's name might be heard.

Turn voice on, say the agent's name, then talk. A short pause sends what you said. While it is speaking, say the name again to interrupt. The words after the name become your next message. Voice stays on as you move between projects, sessions, and Settings, until you turn it off or quit. It does not stay on after a restart.

What you hear is one short sentence in plain English. The written message next to it keeps the names and the detail. If that message is about a project that is not on screen, the spoken line says which project it is from.

The message box also has push-to-talk (hold the button, or Ctrl+M). That types a transcript into the box. It stays off while voice mode is on, so both microphones are not listening.

## The agent browser

On the Windows and macOS apps, an agent can open its own browser window: open a page, click, type, and read what is there. That window is not your everyday browser. The Linux build and the browser-only app do not include it.

An agent can also search the public web and read a page without opening that window. That works wherever the app runs.

## Reviews

The bug review and the security review described above report findings. They do not edit the project.

An ordinary session can also run a bug review when it finishes a task it has been tracking. You turn that on in settings, and you choose whether it only reports or also fixes what it confirms. The reviewer still does not edit. If a fix was requested, the session that owns the task does the fix and checks it.

## For people who work on DysonHarness

The app is .NET 10. From a clone of this repo:

**Windows desktop app:**

```bash
dotnet run --project src/Harness/DysonHarness.UI.Windows
```

**Browser app (any platform):**

```bash
dotnet run --project src/Harness/Harness.UI --launch-profile http
```

That is the debug UI on **http://localhost:5181** (`Properties/launchSettings.json`, Development). The installed Windows app (`DysonHarness.exe`) does not use that port: its in-process host binds an ephemeral loopback port. Published Linux/macOS zips keep the Kestrel default (http://localhost:5000) unless you pass a URL.

Open the app, then **Settings → Models**.

**Downloads:** self-contained builds for Windows, Linux, and macOS are on [GitHub Releases](https://github.com/EntitySystems/DysonHarness/releases). On Windows, use the MSI installer or the zip (`DysonHarness.exe`). On macOS, use the signed `.pkg` (installs `Dyson Harness.app` to `/Applications`; a preview build installs `Dyson Harness (Preview).app`) or the zip. Details: [releases](docs/packaging/releases.md).

A terminal client for the same engine, without the graphical app, is planned and not built.

Contributor and agent notes: [AGENTS.md](AGENTS.md).

Docs, if you need the precise behavior:

- [Engine](docs/engine/README.md)
- [Meta Agent mode](docs/engine/meta-agent.md)
- [Plans](docs/storage/plans.md)
- [Sessions](docs/storage/sessions.md)
- [Work directories](docs/storage/work-directories.md)
- [Model profiles](docs/storage/models.md)
- [UI](docs/ui/README.md)
- [Inference providers](docs/inference-providers/README.md)
- [OpenRules](docs/openrules/README.md)
- [Remote access](docs/remote/README.md) and [mobile clients](docs/mobile/README.md)
- [Releases](docs/packaging/releases.md) and [Windows packaging](docs/packaging/webview.md)

## License

Copyright (C) 2026 EntitySystems. Licensed under [AGPL-3.0](LICENSE). Third-party notices, including the MIT-licensed CLIProxyAPI port behind the native xAI provider: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
