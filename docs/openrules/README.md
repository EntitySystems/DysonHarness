# openrules.json

Work-directory root manifest that controls which project docs are always injected into the agent **system prompt** versus available on demand via `LoadSkill` / composer `/skill-`.

## Schema

```json
{
  "Root": "AGENTS.md",
  "Rules": [
    {
      "Path": "./path/to/rule.md",
      "Mode": "AutoInclude",
      "Description": "…",
      "Providers": ["claude", "cursor"]
    },
    {
      "Path": "skills/meta-only/SKILL.md",
      "Mode": "AutoInclude",
      "Modes": ["MetaAgent"],
      "Description": "…"
    },
    {
      "Path": "./path/to/other.md",
      "Mode": "AgentOptional",
      "Description": "…"
    }
  ],
  "Skills": [
    {
      "Path": "https://github.com/EntitySystems/openrules/blob/main/SKILL.md",
      "Mode": "AgentOptional",
      "Description": "OpenRules skill — how agents should load and interpret openrules.json"
    }
  ]
}
```

| Field | Meaning |
| ----- | ------- |
| `Root` | Work-relative master file (always AutoInclude). Default `AGENTS.md` when missing/empty. |
| `Rules` / `Skills` | Same entry shape; Skills are labeled as skills in the prompt / catalog. |
| `Path` | Work-relative text file **or** absolute `http://` / `https://` URL. Local paths load via workspace FS; URLs are GET-fetched (SSRF-guarded via `SearchHttp`) for AutoInclude / `LoadSkill`. |
| `Mode` | Exactly `AutoInclude` or `AgentOptional`. |
| `Description` | Optional; used as catalog display name for AgentOptional. |
| `Providers` | Optional string array. Omitted or `[]` → all agents (including Dyson). Non-empty → load only when the runtime provider id is listed (case-insensitive). Dyson’s id is `dyson` (`DysonOpenRulesProviders.Dyson`). |
| `Modes` | Optional string array of agent-mode ids; filters **AutoInclude** injection only. Omitted or `[]` → all modes. Non-empty → inject only when the session agent mode is listed. Comparison ignores case and spaces, so `MetaAgent` matches `Meta Agent` (`DysonAgentModes.MetaAgent`) but not `Meta Agent Drone`. A build with no known mode excludes mode-scoped entries. Unknown values are kept (never match). The mode is fixed when the prompt is built: session create, load, child spawn, and mode switch (`DysonOpenRules.AppliesToMode`). |

Property names are PascalCase (as shown). Nested `AGENTS.md` files are **not** auto-discovered — only `Root` plus listed entries. Do not seed `Providers` on the EntitySystems openrules skill by default — agents/users add filtering when they want it.

## Defaults when `openrules.json` is missing

- If `AGENTS.md` exists at the work root → implicit `{ "Root": "AGENTS.md", "Rules": [], "Skills": [] }`.
- Otherwise → no open-rules system-prompt block.
- Prefer MCP **`InitializeOpenRules`** to create a default manifest (see below) rather than relying on the implicit Root-only behavior.

## System prompt (AutoInclude)

On session **create / load / child spawn / mode switch**, the harness appends an open-rules block after the available-models catalog:

1. `[OpenRules Manifest: openrules.json]` + raw JSON body, or `(missing: openrules.json)` when the file is absent but implicit Root (`AGENTS.md`) still applies
2. Root (`[OpenRules Root: …]` + body)
3. AutoInclude rules/skills (provider- and mode-filtered): each `AutoInclude` Rule/Skill that **applies to the runtime provider** (`dyson` by default) **and to the session agent mode** (`Modes`), with path, optional description, and body (local FS or URL fetch)

AgentOptional **bodies** are still not injected; their **rows** are visible in the injected manifest JSON. That is the point.

Missing files / failed URL fetches become a short warning line (session create does not fail). Soft caps: **50 000** characters per file, **100 000** total for the block (`DysonOpenRules.MaxCharsPerFile` / `MaxTotalChars`). Content is a snapshot at create/load/mode change — not re-read every turn. `/skill-search` installs and workspace Mode flips do **not** rebuild a live session prompt.

Composer `/skill-search` download (via `DysonSkillExplorer.DownloadAsync`) calls `DysonOpenRules.EnsureAgentOptionalSkillAsync` so the installed `{workRoot}/.dyson/skills/{slug}/SKILL.md` is appended as an **AgentOptional** Skills row. Creates the default manifest if missing (same EntitySystems URL skill as `InitializeOpenRules`). Idempotent; does not change Mode of an existing row.

Workspace settings (work-directory cog → `WorkDirectorySettingsModal`) lists Rules/Skills and writes Mode via `DysonOpenRules.SetEntryModeAsync`. Root is always AutoInclude (read-only in the UI). Mode flips take effect on the next session create, load, or agent-mode switch.

## AgentOptional + catalog

`AgentOptional` **bodies** are **not** injected into the system prompt (their rows still appear in the injected `openrules.json` file). They extend (provider-filtered):

- MCP `LoadSkill` resolve order (after included → `.dyson/skills` → literal); URL Paths are fetched
- Composer `/skill-` via `DysonSkillLoader.ListCatalogAsync` (`DysonSkillSource.OpenRules`)

Catalog / `/skill-` ids are **short names** (e.g. `csharp` for `skills/csharp/SKILL.md`, `openrules` for the EntitySystems GitHub `SKILL.md` URL, file stem for ordinary `.md` rules) — not full paths or URLs. Match by relative path, file stem, URL, short catalog id, or GitHub repo name when applicable. Single-file AgentOptional entries ignore `loadIndexOnly` (same as literal files).

Do not `LoadSkill` AutoInclude entries to re-inject them into the turn — they are already in the system prompt.

## MCP: `GetOpenRulesConfig`

No required args. Returns a JSON summary (no bodies) of **all** manifest rows (no provider filter): `Root` + `RootExists`, each Rule/Skill as `{ Path, Mode, Description, exists, isUrl, Providers, Modes }`, plus `manifestPresent` / `note` when the manifest is missing. Loading / catalog still filters by provider.

## MCP: `InitializeOpenRules`

No required args.

- If `openrules.json` **exists** → return `{ created: false, openrules: <file JSON> }` (no overwrite).
- If **missing** → write the default document, then return `{ created: true, openrules: <file JSON> }`.

Default document:

```json
{
  "Root": "AGENTS.md",
  "Rules": [],
  "Skills": [
    {
      "Path": "https://github.com/EntitySystems/openrules/blob/main/SKILL.md",
      "Mode": "AgentOptional",
      "Description": "OpenRules skill — how agents should load and interpret openrules.json"
    }
  ]
}
```

No `Providers` on the seeded skill.

## This repository

Repo-root [`openrules.json`](../../openrules.json) sets `Root: "AGENTS.md"`, lists `rules/*.md` + `skills/*/SKILL.md` as AgentOptional, and includes the EntitySystems openrules skill URL (no `Providers`) so `/skill-` and `LoadSkill` can reach them. `skills/dyson-a2ui/SKILL.md` is AutoInclude with `Modes: ["MetaAgent"]` and `Providers: ["dyson"]`, so only Meta Agent sessions get it in their system prompt. The same canonical file (and `reference.md`) is also embedded in `Harness.Engine` (`Resources.Skills.dyson-a2ui` / `dyson-a2ui-reference`), and `DysonAgentSystemPrompts.BuildA2uiSkillBlock` composes it as `[Built-in Skill: dyson-a2ui]` into every root Meta Agent prompt whose catalog has `RenderA2ui`, in any work directory (no openrules, LoadSkill, repo file or network). When the suffix already contains the whole embedded body (EOL-insensitive, i.e. this repo's current AutoInclude copy) the built-in block is skipped, so the skill appears once. An older, edited or truncated copy in another repo does not suppress it.

## Related

- Engine: [docs/engine/README.md](../engine/README.md) · [api-surface](../engine/api-surface.md)
- Work directories: [docs/storage/work-directories.md](../storage/work-directories.md)
- UI slash catalog: [docs/ui/README.md](../ui/README.md)
