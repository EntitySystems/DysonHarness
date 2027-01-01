namespace DysonHarness;

/// <summary>
/// Meta Agent / Meta Agent Drone catalog: allowlist strip + meta-only tool definitions.
/// Browser tools are kept when already on the pipeline; project file, shell, search, wait, and completion tools stay absent.
/// <c>WriteTempFile</c> and <c>ReadTempFile</c> are the only file tools, and they only touch generated files under <c>.dyson/temp/</c>.
/// </summary>
public static class DysonMetaAgentTools
{
    public const string LoadSkillLiteralRejectedMessage =
        "LoadSkill in Meta Agent mode resolves named skills and openrules entries only, not file paths.";

    public const string PlanIdMustBePositiveMessage = "planId must be a positive integer";

    public const string ScratchFileIdMustBePositiveMessage = "id must be a positive integer";

    /// <summary>Most running <c>useWorktree: true</c> Meta Agent Drones one root session may have; the next spawn is refused.</summary>
    public const int MaxRunningWorktreeDrones = 3;

    public const string SetPlanStatusAcceptedMessage =
        "SetPlanStatus: status must be 'building', 'completed', or 'stale'.";

    /// <summary>Shared tools kept from the default catalog (canonical schemas).</summary>
    private static readonly string[] SharedToolNames =
    [
        "CreateTodo",
        "ListTodos",
        "UpdateTodo",
        "GetOpenRulesConfig",
        "LoadSkill",
    ];

    /// <summary>Last sentence of PostConversationMessage's description: the A2UI guidance under that tool's own text, whatever the catalog order.</summary>
    public const string PostConversationMessageA2uiPointer =
        "When a UI component would clarify or structure the reply, use RenderA2ui instead and put the actions in the surface; keep this tool for short plain messages and their inline actions.";

    /// <summary>Exact Meta Agent catalog when browser tools are not on the pipeline (no project file/shell/wait/completion tools). <c>WriteTempFile</c> and <c>ReadTempFile</c> are temp-scoped. Browser names are not listed here.</summary>
    public static readonly IReadOnlyList<string> AllowedToolNames =
    [
        "ActualizeA2UISurface",
        "BeginBuildPlan",
        "CanCreateNote",
        "CreateMetaScratchFile",
        "CreateNote",
        "CreateTodo",
        "DeleteMetaAgent",
        "DeleteMetaScratchFile",
        "DeleteNote",
        "DeletePlan",
        "DeleteSecureData",
        "DeleteSubagentReport",
        "DeleteUserQuestion",
        "EditMetaPlan",
        "EditMetaScratchFile",
        "GetOpenRulesConfig",
        "ListMetaAgentDrones",
        "ListNotes",
        "ListPipelineRuns",
        "ListPlans",
        "ListSecureDataKeys",
        "ListSubagentReports",
        "ListTodos",
        "ListUserQuestions",
        "ListWorkdirs",
        "LoadSkill",
        "MessageMetaAgentDrone",
        "OpenWorkdirsPanel",
        "PostConversationMessage",
        "PostUserQuestion",
        "ReadMetaAgentDroneLog",
        "ReadMetaPlan",
        "ReadMetaScratchFile",
        "ReadSubagentReport",
        "ReadTempFile",
        "RemoveTodos",
        "RenderA2ui",
        "RenderHtmlVisualization",
        "RequestSecureData",
        "RespondToSubagentEvent",
        "SetPlanStatus",
        "StartAsyncBugReviewAgent",
        "StartAsyncExploreAgent",
        "StartAsyncMetaAgentDrone",
        "StartAsyncSecurityReviewAgent",
        "StopMetaAgentDrone",
        "ChangeSubagentAIModel",
        "SwitchWorkdir",
        "UpdateNote",
        "UpdateTodo",
        "UpdateUserQuestion",
        "WriteSecureDataToFile",
        "WriteTempFile",
    ];

    /// <summary>
    /// Names that must never appear in the Meta Agent catalog.
    /// The no-filesystem / never-block invariant of this mode.
    /// </summary>
    public static readonly IReadOnlyList<string> ExcludedToolNames =
    [
        "ReadFile",
        "WriteFile",
        "Grep",
        "ListDirectory",
        "LoadBinary",
        "CreateFile",
        "CreateDirectory",
        "ShellExecute",
        "StartLongRunningShell",
        "InitializeOpenRules",
        "SubmitPlan",
        "EditPlan",
        "AskQuestion",
        "PromptUserDialog",
        "WaitForSubagent",
        "CompleteTask",
        "ConfirmTaskComplete",
        "ContinueWork",
        "SubmitSubagentReport",
        "DropTurnContext",
        "RestoreTurnContext",
        "StartNewTurn",
        "ExpandThoughtProcess",
        "ResumeCurrentTask",
        "GetDateTime",
        "RenameSession",
        "StartSubagent",
        "ListSubagents",
        "InspectSubagentLog",
        "StopSubagent",
        "TriggerSubagentEvent",
        "TriggerParentEvent",
        "AskQuestionFromParent",
        "PromptUserDialogFromParent",
        "DeleteTodo",
        "WaitForSeconds",
    ];

    private const string ReadOnlyChildInputSchemaJson = """
        {
          "type": "object",
          "properties": {
            "task": { "type": "string", "description": "Assigned investigation brief." },
            "context": { "type": "string", "description": "Optional extra context or constraints." },
            "contextFiles": {
              "type": "array",
              "description": "Optional work-relative file paths preloaded onto the explore's first turn as File context. Images attach as images; PDFs are rejected (have a drone ConvertImage them and pass the PNG paths).",
              "items": { "type": "string", "description": "Work-relative or workspace file path." }
            }
          },
          "required": ["task"]
        }
        """;

    private static readonly HashSet<string> AllowedToolNameSet = new(AllowedToolNames, StringComparer.Ordinal);

    /// <summary>
    /// Names from <see cref="DysonMcpPipeline.CreateBrowserTools"/>.
    /// Kept only when already on the pipeline (<c>BrowserControl</c> set and not denylisted).
    /// </summary>
    private static readonly HashSet<string> BrowserToolNameSet = new(
        DysonMcpPipeline.CreateBrowserTools().Select(static tool => tool.Name),
        StringComparer.Ordinal);

    /// <summary>
    /// Strips everything not in <see cref="AllowedToolNames"/>, except browser tools already on the pipeline.
    /// Restores shared schemas from a no-browser <c>CreateDefault</c>, then adds meta-only tools.
    /// Authoritative for Meta Agent mode.
    /// </summary>
    public static void ApplyAllowlist(DysonMcpPipeline pipeline)
    {
        ArgumentNullException.ThrowIfNull(pipeline);

        foreach (var name in pipeline.Tools.Keys.ToArray())
        {
            if (!AllowedToolNameSet.Contains(name) && !BrowserToolNameSet.Contains(name))
                pipeline.Tools.Remove(name);
        }

        var source = DysonMcpPipeline.CreateDefault(DysonMcpAccessMode.FullAccess);
        foreach (var name in SharedToolNames)
        {
            if (source.Tools.TryGetValue(name, out var shared))
                pipeline.Tools[name] = shared;
        }

        foreach (var tool in CreateMetaAgentTools())
            pipeline.Tools[tool.Name] = tool;

        foreach (var tool in CreatePlanBodyTools())
            pipeline.Tools[tool.Name] = tool;

        foreach (var tool in CreateScratchTools())
            pipeline.Tools[tool.Name] = tool;

        foreach (var tool in CreateSubagentReportTools())
            pipeline.Tools[tool.Name] = tool;

        foreach (var tool in CreateSecureDataUseTools())
            pipeline.Tools[tool.Name] = tool;
    }

    /// <summary>
    /// Meta Agent Drone: keep the Work catalog (including <c>TriggerParentEvent</c>),
    /// drop Ask/dialog FromParent tools, add the two review tools, <c>ReadMetaPlan</c>, <c>EditMetaPlan</c>, and a <c>SubmitMetaPlan</c> seam.
    /// Does not copy <see cref="AllowedToolNames"/>. ListWorkdirs, OpenWorkdirsPanel, and SwitchWorkdir stay on the root catalog and the voice sidecar only.
    /// </summary>
    public static void ApplyDroneAllowlist(DysonMcpPipeline pipeline)
    {
        ArgumentNullException.ThrowIfNull(pipeline);

        pipeline.Tools.Remove("AskQuestionFromParent");
        pipeline.Tools.Remove("PromptUserDialogFromParent");

        foreach (var tool in CreateMetaAgentDroneTools())
            pipeline.Tools[tool.Name] = tool;

        foreach (var tool in CreatePlanBodyTools())
            pipeline.Tools[tool.Name] = tool;

        foreach (var tool in CreateScratchTools())
            pipeline.Tools[tool.Name] = tool;

        foreach (var tool in CreateSecureDataUseTools())
            pipeline.Tools[tool.Name] = tool;
    }

    private const string SecureDataNeverVerbatim =
        "Passwords, API keys, tokens, and other credentials are requested with RequestSecureData, never verbatim in chat.";

    /// <summary>List / Write / Delete for stored secrets. Meta Agent and Meta Agent Drone only; reads the root Meta store.</summary>
    internal static IEnumerable<DysonMcpTool> CreateSecureDataUseTools()
    {
        yield return new DysonMcpTool
        {
            Name = "ListSecureDataKeys",
            Description =
                "List the keys of secrets stored for this Meta session. Returns keys only, never values. " +
                "To use a secret, call WriteSecureDataToFile and pipe the file. Never echo, cat, or print a secret. " +
                SecureDataNeverVerbatim,
            InputSchemaJson = """{ "type": "object", "properties": {} }""",
        };

        yield return new DysonMcpTool
        {
            Name = "WriteSecureDataToFile",
            Description =
                "Write one stored secret to a temp file and return its path. The file bytes are the secret alone, " +
                "with no added whitespace and no trailing newline. Pipe the file into a command " +
                "(for example `Get-Content -Raw <path> |`). Never echo, type, cat, or print the secret, " +
                "and never read the file back into the chat. " +
                SecureDataNeverVerbatim,
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "key": { "type": "string", "description": "Key of a stored secret (see ListSecureDataKeys)." }
                  },
                  "required": ["key"]
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "DeleteSecureData",
            Description =
                "Delete one stored secret and any temp files previously written for that key. " +
                SecureDataNeverVerbatim,
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "key": { "type": "string", "description": "Key of the secret to delete." }
                  },
                  "required": ["key"]
                }
                """,
        };
    }

    private static IEnumerable<DysonMcpTool> CreateMetaAgentTools()
    {
        yield return new DysonMcpTool
        {
            Name = "StartAsyncMetaAgentDrone",
            Description =
                "Spawn a Meta Agent Drone (non-blocking). " +
                "File-mutating tasks (writing code, editing the repo) should set useWorktree true; non-coding tasks (ops, testing, CI, pushes, read-and-run) should set useWorktree false. " +
                "true: own git worktree and branch, merged on completion. false: parent's work directory, no branch, no merge. " +
                "A code change is one coordinator drone that runs its own Drone workers in its worktree (default, one merge), " +
                "or several direct drones only when each owns different files. " +
                $"At most {MaxRunningWorktreeDrones} useWorktree true drones run at once; a {MaxRunningWorktreeDrones + 1}th is refused. " +
                "Optional existingWorktreePath (only with useWorktree false) rebinds to an already-listed worktree without allocating one. " +
                "Returns immediately with droneId / persistenceId / worktreeBranch (null when useWorktree is false); never waits. " +
                "When other useWorktree true drones are running, the result also lists them in runningWorktreeDrones. " +
                "purpose=build (default) implements; purpose=plan explores then SubmitMetaPlan. " +
                "todos is required (at least one item): the drone's starting checklist. " +
                "Call ListMetaAgentDrones before dispatching. Reuse an existing drone with MessageMetaAgentDrone " +
                "instead of spawning a second one for the same work.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "task": { "type": "string", "description": "Assigned task brief for the drone. Goal, constraints, and acceptance criteria." },
                    "useWorktree": {
                      "type": "boolean",
                      "description": "Required, no default. File-mutating tasks (writing code, editing the repo) should set useWorktree true; non-coding tasks (ops, testing, CI, pushes, read-and-run) should set useWorktree false. true forks a git worktree and merges on completion; false stays on the parent checkout with no branch and no merge. Each true drone is its own merge: for related changes use one coordinator, not several true drones."
                    },
                    "existingWorktreePath": {
                      "type": "string",
                      "description": "Optional. Only with useWorktree false. Absolute path of an already-listed worktree. Rebinds tools there, does not call Ensure, and does not set worktree columns so completion does not merge. Omit to stay on the registered checkout. Error if set with useWorktree true."
                    },
                    "purpose": {
                      "type": "string",
                      "enum": ["build", "plan"],
                      "description": "build (default) implements; plan explores then SubmitMetaPlan. Do not implement a plan-authoring brief."
                    },
                    "context": { "type": "string", "description": "Optional extra context or constraints." },
                    "todos": {
                      "type": "array",
                      "description": "Required, at least 1 item (max 50). The drone's starting checklist, written into its own session todo list before its first turn: one item per step or acceptance criterion. The drone keeps it current and adds items as scope grows.",
                      "minItems": 1,
                      "maxItems": 50,
                      "items": {
                        "type": "object",
                        "properties": {
                          "displayName": { "type": "string", "description": "Human-readable todo title." },
                          "taskCode": { "type": "string", "description": "Stable code unique within the child session." },
                          "status": {
                            "type": "string",
                            "enum": ["pending", "ongoing", "complete"],
                            "description": "Initial status (default: pending)."
                          },
                          "comments": {
                            "type": "array",
                            "items": { "type": "string" },
                            "description": "Optional initial comments."
                          }
                        },
                        "required": ["displayName", "taskCode"]
                      }
                    },
                    "modelSlug": {
                      "type": "string",
                      "description": "Optional model slug or display alias. Omit to inherit the parent session model."
                    },
                    "reasoningEffort": {
                      "type": "string",
                      "description": "Optional freeform reasoning_effort. Omit keeps the parent or slug default."
                    },
                    "contextFiles": {
                      "type": "array",
                      "description": "Optional work-relative file paths preloaded onto the explore's first turn as File context. Images attach as images; PDFs are rejected (have a drone ConvertImage them and pass the PNG paths).",
                      "items": { "type": "string", "description": "Work-relative or workspace file path." }
                    }
                  },
                  "required": ["task", "useWorktree", "todos"]
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "StartAsyncExploreAgent",
            Description =
                "Spawn a read-only Explore agent (non-blocking). Returns immediately with agentId / persistenceId; never waits. " +
                "Use before briefing a drone when you need a fact about the code. " +
                "Before calling this tool, call ListMetaAgentDrones. If an existing agent already owns the work, reuse it with MessageMetaAgentDrone instead of spawning a duplicate.",
            InputSchemaJson = ReadOnlyChildInputSchemaJson,
        };

        foreach (var tool in CreateReviewTools(
            "Before calling this tool, call ListMetaAgentDrones. If an existing agent already owns the work, reuse it with MessageMetaAgentDrone instead of spawning a duplicate."))
            yield return tool;

        yield return new DysonMcpTool
        {
            Name = "ListMetaAgentDrones",
            Description =
                "Roster of this session's drones, explores, or reviews, including last report. " +
                "Each entry nests its whole descendant tree (workers, their workers, and so on) under children, same fields, with each node's current status; " +
                "a descendant's lastReport is a one-line preview (~200 chars). " +
                "Call before dispatching: old turns are deleted permanently, so an id you cannot see may still be a running drone. " +
                "Plain stable projection — no notices or counts.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {}
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "ReadMetaAgentDroneLog",
            Description =
                "Read recent log lines for a drone, explore, or review by agentId. " +
                "Do not idle-poll; read only when the user asks about progress or a report looks wrong.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "agentId": {
                      "type": "integer",
                      "minimum": 1,
                      "description": "Runtime id of the drone, explore, or review."
                    },
                    "maxLines": {
                      "type": "integer",
                      "description": "Optional max number of recent log lines to return."
                    }
                  },
                  "required": ["agentId"]
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "StopMetaAgentDrone",
            Description =
                "Stop a drone, explore, or review. A stopped drone's worktree is left for inspection, not merged; " +
                "pass discardWorktree to throw that work away. Non-blocking.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "agentId": {
                      "type": "integer",
                      "minimum": 1,
                      "description": "Runtime id of the drone, explore, or review."
                    },
                    "reason": { "type": "string", "description": "Optional reason recorded on the stopped session." },
                    "discardWorktree": {
                      "type": "boolean",
                      "description": "When true, remove the worktree checkout (including one git no longer lists) and clear worktree columns. Does not delete the branch (default false)."
                    }
                  },
                  "required": ["agentId"]
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "MessageMetaAgentDrone",
            Description =
                "Send a follow-up instruction to an existing drone, explore, or review (reopens a terminal drone). " +
                "Prefer this over creating a second drone for the same work. " +
                "Default (timeoutSeconds omitted) interrupts the drone's in-flight turn and runs the message now, which also cancels a pending parent-event wait. " +
                "Returns immediately unless timeoutSeconds ≥ 1 (max 20): then it waits for the drone to start the message at its next turn boundary, and interrupts after the timeout. " +
                "A positive timeout fails immediately while the drone awaits a parent-event reply. " +
                "Status held: the drone is summarizing; the message interrupts the turn that starts after the summary.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "agentId": {
                      "type": "integer",
                      "minimum": 1,
                      "description": "Runtime id of the drone, explore, or review."
                    },
                    "message": { "type": "string", "description": "Instruction injected into the child." },
                    "timeoutSeconds": {
                      "type": "integer",
                      "minimum": 0,
                      "description": "Seconds to wait for the drone to consume this message at its next turn boundary. Omit or 0 = interrupt immediately. 1–20 waits, then interrupts. Values above 20 are clamped to 20. Below 0 is an error."
                    }
                  },
                  "required": ["agentId", "message"]
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "DeleteMetaAgent",
            Description =
                "Permanently delete a finished drone, explore, or review and its children. " +
                "Refuses while the agent or any descendant is still running, and refuses while its branch still has commits the registered checkout does not. " +
                "A worktree git no longer lists is cleared when that branch is fully merged. Never deletes the branch. " +
                "Before deleting, keep anything worth keeping in a todo or a posted message.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "agentId": {
                      "type": "integer",
                      "minimum": 1,
                      "description": "Runtime id of a direct child of this Meta Agent session."
                    },
                    "reason": { "type": "string", "description": "Why this agent is being deleted (required)." }
                  },
                  "required": ["agentId", "reason"]
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "PostConversationMessage",
            Description =
                "Post markdown the user should see in the meta conversation. " +
                "Do not use this to ask the user a question. A question goes through PostUserQuestion, with a custom message. " +
                "Assistant text is not shown; use this for everything the user should see. " +
                "Optional actions add buttons { name, func } where func is one string. " +
                "open_plan:{planId}, open_scratch:{id}, open_file:{path}, open_folder:{path} (opens the folder in the OS file manager), and open_url:{url} need no registration; any other key must already be registered. " +
                "Buttons are not run until the user clicks. " +
                "When the message names a plan, a scratch file, a workspace file, or an http(s) URL the user would open, attach one action per target, up to 8. " +
                "Omit actions or pass [] for a plain markdown bubble. " +
                "visualizationId is separate from actions. " +
                "Does not end the turn. " +
                PostConversationMessageA2uiPointer,
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "message": { "type": "string", "description": "Markdown posted as a DisplayInfo turn." },
                    "actions": {
                      "type": "array",
                      "maxItems": 8,
                      "description": "Optional buttons. func is one string. open_plan:{planId}, open_scratch:{id}, open_file:{path}, open_folder:{path} (opens the folder in the OS file manager), and open_url:{url} need no registration; any other key must already be registered. Not run until the user clicks. When the message names a plan, a scratch file, a workspace file, or an http(s) URL the user would open, attach one action per target, up to 8. Omit or [] for a plain markdown bubble.",
                      "items": {
                        "type": "object",
                        "required": ["name", "func"],
                        "properties": {
                          "name": { "type": "string", "description": "Button label." },
                          "func": { "type": "string", "description": "Lookup key. Not source code." }
                        }
                      }
                    },
                    "visualizationId": {
                      "type": "string",
                      "description": "Optional GUID returned by RenderHtmlVisualization. Adds one button that opens that visualization. Not a func key. Omit or null for no visualization button."
                    }
                  },
                  "required": ["message"]
                }
                """,
        };

        // Declared next to PostConversationMessage for maintainers; the provider catalog is name-sorted,
        // so PostConversationMessageA2uiPointer carries the guidance under that tool's own text.
        yield return new DysonMcpTool
        {
            Name = "RenderA2ui",
            Description =
                "Render a UI surface inline in meta chat from A2UI v1.0 JSON. " +
                "Use it often: whenever a component would clarify or structure what you show the user. " +
                "Users prefer to see: embed an existing file or URL (Image, AudioPlayer, LocalVideo, Model3D, Chart) over describing it. " +
                "Skip it for a single-sentence reply or simple chatting. " +
                "With a surface, put the actions in the surface as ActionButtons; " +
                "PostConversationMessage actions are only for a message with no surface. " +
                "JSON only (no markdown/HTML/fences). " +
                "Kit: layout (Row, Grid, Card...), text (Text, Heading...), inputs (TextField...), data (Table, Stat, Chart...); " +
                "Dyson catalog: ActionButton, QuestionSlot, LocalVideo, Model3D, PipelineRun, SubagentTasks, TreeDiagram. No Svg/HtmlView. Image/AudioPlayer path = work file. 2+ images: one ImageGallery, not several Image. " +
                "Reuse a surfaceId to update it. " +
                "surfaceId meta_hud_surface is the session HUD (drawer above the chat, not a bubble). " +
                "Omit catalogId (default Dyson). Format: built-in dyson-a2ui skill.",
            InputSchemaJson = """
                {"type":"object","additionalProperties":false,"required":["messages"],
                 "properties":{
                  "messages":{"type":"array","minItems":1,"maxItems":20,"items":{"type":"object"},
                    "description":"A2UI v1.0 agent-to-renderer messages, each {\"version\":\"1.0\", <one of createSurface|updateComponents|updateDataModel|deleteSurface>}. All messages target one surfaceId."},
                  "questionId":{"type":"string","description":"Open PostUserQuestion id. Binds the surface to that card; a Button action.event answers it."},
                  "message":{"type":"string","maxLength":2000,"description":"Bubble text when a new unbound surface is created. Default 'Interactive view'."}}}
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "ActualizeA2UISurface",
            Description =
                "Move (re-surface) an existing A2UI surface to the bottom of the meta chat as the newest message, " +
                "so the user can see it again without scrolling. " +
                "Use it when a surface the user needs to look at has scrolled far up, instead of re-creating it. " +
                "The surface's current state (components and data model) moves; the old bubble keeps its text with a 'Moved' note and no surface. " +
                "It also renders again if it had aged out of the newest-50 window. " +
                "A form bound to an open question moves with its question; an answered one cannot move. " +
                "Not for meta_hud_surface (the HUD is a drawer, not a bubble). Unknown surfaceIds are an error.",
            InputSchemaJson = """
                {"type":"object","additionalProperties":false,"required":["surfaceId"],
                 "properties":{
                  "surfaceId":{"type":"string","description":"Id of an existing surface created with RenderA2ui."},
                  "message":{"type":"string","maxLength":2000,"description":"Optional short bubble text for the moved surface. Default: the old bubble's text."}}}
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "PostUserQuestion",
            Description =
                "Post a question card inside a meta-chat bubble and return its questionId. " +
                "When asking the user a question, do not use PostConversationMessage; use PostUserQuestion instead, with a custom message. " +
                "Does not block and does not end the turn. " +
                "The answer comes back later as a user turn. " +
                "questionId is the id ListUserQuestions returns and UpdateUserQuestion and DeleteUserQuestion take. " +
                "When you are not sure which questions are still open, call ListUserQuestions before posting another. " +
                "When a question you posted becomes outdated — superseded, already decided another way, or no longer relevant — " +
                "you must UpdateUserQuestion it in place or DeleteUserQuestion it. Do not leave it open and do not post a duplicate.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "message": { "type": "string", "description": "Markdown bubble body. Required so the bubble is not dropped." },
                    "question": { "type": "string", "description": "Card title. Not the bubble body." },
                    "choices": {
                      "type": "array",
                      "minItems": 2,
                      "maxItems": 12,
                      "description": "Choices the user can pick. At least 2, at most 12. Each entry is a non-empty unique string.",
                      "items": { "type": "string" }
                    },
                    "multiSelect": {
                      "type": "boolean",
                      "description": "When true, more than one choice may apply. Default false."
                    },
                    "allowCustomAnswer": {
                      "type": "boolean",
                      "description": "When true, the user may type a custom answer. Default true."
                    },
                    "actions": {
                      "type": "array",
                      "maxItems": 8,
                      "description": "Optional buttons. func is one string. open_plan:{planId}, open_scratch:{id}, open_file:{path}, open_folder:{path} (opens the folder in the OS file manager), and open_url:{url} need no registration; any other key must already be registered. Not run until the user clicks. When the message names a plan, a scratch file, a workspace file, or an http(s) URL the user would open, attach one action per target, up to 8. Omit or [] for no buttons.",
                      "items": {
                        "type": "object",
                        "required": ["name", "func"],
                        "properties": {
                          "name": { "type": "string", "description": "Button label." },
                          "func": { "type": "string", "description": "Lookup key. Not source code." }
                        }
                      }
                    }
                  },
                  "required": ["message", "question", "choices"]
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "ListUserQuestions",
            Description =
                "List this session's question cards. " +
                "Call ListUserQuestions whenever you are not sure which questions are still open: after compaction, after a restart, or before UpdateUserQuestion or DeleteUserQuestion. " +
                "Then update or delete every card that is outdated — superseded, already decided another way, or no longer relevant. " +
                "Do not leave an outdated card open and do not post a duplicate. " +
                "Read-only. Does not block and does not end the turn. " +
                "Returns pending cards only, unless includeAnswered is true, in which case answered and withdrawn cards are included too. " +
                "RequestSecureData credential requests are not listed. " +
                "questionId is the id UpdateUserQuestion and DeleteUserQuestion take.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "includeAnswered": {
                      "type": "boolean",
                      "description": "When true, include answered and withdrawn cards as well as pending ones. Default false, which returns pending cards only."
                    }
                  }
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "UpdateUserQuestion",
            Description =
                "Replace an open question card in place. " +
                "Pass the questionId PostUserQuestion returned, or that ListUserQuestions shows as pending, and the full new card: message, question, choices, and any multiSelect, allowCustomAnswer, and actions. " +
                "Same rules as PostUserQuestion. The questionId does not change. " +
                "Does not block, does not end the turn, and does not post a second card. " +
                "Omit actions to clear the buttons. " +
                "When you are not sure of the questionId or whether the card is still open, call ListUserQuestions first. " +
                "When a question you posted is outdated — superseded, already decided another way, or no longer relevant — you must call UpdateUserQuestion or DeleteUserQuestion. " +
                "Do not leave it open and do not post a duplicate. " +
                "Refuses a question that is already answered, unknown, or a RequestSecureData card.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "questionId": { "type": "string", "description": "The questionId returned by PostUserQuestion." },
                    "message": { "type": "string", "description": "Markdown bubble body. Replaces the posted bubble text." },
                    "question": { "type": "string", "description": "Card title. Not the bubble body. Replaces the posted title." },
                    "choices": {
                      "type": "array",
                      "minItems": 2,
                      "maxItems": 12,
                      "description": "Choices the user can pick. At least 2, at most 12. Each entry is a non-empty unique string. Replaces the posted choices.",
                      "items": { "type": "string" }
                    },
                    "multiSelect": {
                      "type": "boolean",
                      "description": "When true, more than one choice may apply. Default false. Replaces the posted value."
                    },
                    "allowCustomAnswer": {
                      "type": "boolean",
                      "description": "When true, the user may type a custom answer. Default true. Replaces the posted value."
                    },
                    "actions": {
                      "type": "array",
                      "maxItems": 8,
                      "description": "Optional buttons. func is one string. open_plan:{planId}, open_scratch:{id}, open_file:{path}, open_folder:{path} (opens the folder in the OS file manager), and open_url:{url} need no registration; any other key must already be registered. Not run until the user clicks. When the message names a plan, a scratch file, a workspace file, or an http(s) URL the user would open, attach one action per target, up to 8. Omit or [] to clear the buttons.",
                      "items": {
                        "type": "object",
                        "required": ["name", "func"],
                        "properties": {
                          "name": { "type": "string", "description": "Button label." },
                          "func": { "type": "string", "description": "Lookup key. Not source code." }
                        }
                      }
                    }
                  },
                  "required": ["questionId", "message", "question", "choices"]
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "DeleteUserQuestion",
            Description =
                "Withdraw an open question card. " +
                "Pass the questionId PostUserQuestion returned, or that ListUserQuestions shows as pending. " +
                "The card leaves the Questions list and the bubble stays in the chat marked Withdrawn. " +
                "Does not block and does not end the turn. " +
                "When you are not sure of the questionId or whether the card is still open, call ListUserQuestions first. " +
                "When a question you posted is outdated — superseded, already decided another way, or no longer relevant — you must call DeleteUserQuestion or UpdateUserQuestion. " +
                "Do not leave it open and do not post a duplicate. " +
                "Refuses a question that is already answered, unknown, or a RequestSecureData card.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "questionId": { "type": "string", "description": "The questionId returned by PostUserQuestion." }
                  },
                  "required": ["questionId"]
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "RequestSecureData",
            Description =
                "Ask the user for secrets through masked fields. You MUST use this tool for passwords, API keys, tokens, " +
                "and any other credential. Never ask for a secret verbatim in the session: not in chat, not in " +
                "PostConversationMessage, not in PostUserQuestion, not in AskQuestion, and not in any other tool. " +
                "Pass one entry per secret: key (a short stable id you will use later) and description (the label the user reads). " +
                "Does not block and does not return the values. The user submits or cancels; the next turn says which keys " +
                "were stored and nothing else. To use a stored secret, call WriteSecureDataToFile and pipe that file into the " +
                "command. Never echo, type, cat, or print the secret.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "data": {
                      "type": "array",
                      "minItems": 1,
                      "maxItems": 8,
                      "description": "One masked field per entry.",
                      "items": {
                        "type": "object",
                        "required": ["key", "description"],
                        "properties": {
                          "key": { "type": "string", "description": "Stable id, 1..64 chars, letters, digits, dot, underscore, hyphen." },
                          "description": { "type": "string", "description": "Label the user sees. Not the secret." }
                        }
                      }
                    }
                  },
                  "required": ["data"]
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "RemoveTodos",
            Description =
                "Remove todos by taskCode that are no longer relevant: completed work already recorded elsewhere, " +
                "or pending/ongoing work superseded or abandoned. Keep todos the user may still ask about. " +
                "Meta Agent only. reason is required.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "taskCodes": {
                      "type": "array",
                      "items": { "type": "string" },
                      "description": "Task codes to remove."
                    },
                    "reason": { "type": "string", "description": "Why these todos are being removed." }
                  },
                  "required": ["taskCodes", "reason"]
                }
                """,
        };

        // Plan tools: addressed by planId only — no path argument.
        yield return new DysonMcpTool
        {
            Name = "ListPlans",
            Description =
                "List plans for this work directory (planId, title, status, buildAgentId, updatedUtc). " +
                "No path, no body, no note. Use after compaction to recover planIds. Archived plans are omitted.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {}
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "SetPlanStatus",
            Description =
                "Update a plan's status by planId. Accepts building, completed, or stale. Draft cannot be set back.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "planId": { "type": "integer", "description": "Positive plan id." },
                    "status": {
                      "type": "string",
                      "enum": ["building", "completed", "stale"],
                      "description": "New status."
                    },
                    "note": { "type": "string", "description": "Optional status note." }
                  },
                  "required": ["planId", "status"]
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "BeginBuildPlan",
            Description =
                "Dispatch one Meta Agent Drone in its own worktree as the coordinator for the whole plan (or message an existing drone via agentId) and set status to building. " +
                "The brief names the planId, not the plan body — the drone calls ReadMetaPlan. " +
                "Do not split one plan across several drones; the builder runs its own workers. " +
                $"Counts toward the {MaxRunningWorktreeDrones} running useWorktree true drones. " +
                "Before calling this tool, call ListMetaAgentDrones. If an existing drone already owns this plan, pass its agentId instead of spawning a duplicate.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "planId": { "type": "integer", "description": "Positive plan id." },
                    "extraInstructions": { "type": "string", "description": "Optional extra instructions appended to the build brief." },
                    "agentId": {
                      "type": "integer",
                      "minimum": 1,
                      "description": "Reuse this existing drone instead of spawning a new one."
                    },
                    "modelSlug": {
                      "type": "string",
                      "description": "Optional model slug or display alias. Omit uses the Settings Meta Agent Drone default (same spawn as StartAsyncMetaAgentDrone with the slug omitted). Does not inherit the parent chat model when that default is set. Ignored when agentId reuses an existing drone."
                    },
                    "reasoningEffort": {
                      "type": "string",
                      "description": "Optional freeform reasoning_effort. Omit keeps the settings default effort when modelSlug is also omitted; when modelSlug is set, omit uses that slug's defaultEffort. Ignored when agentId reuses an existing drone."
                    }
                  },
                  "required": ["planId"]
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "DeletePlan",
            Description =
                "Archive a plan by planId. The row stays in the database with its status unchanged and shows under Archived on the plans list, where the user can restore it. " +
                "Not a hard delete. No filesystem involvement. Refuses while status is building.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "planId": { "type": "integer", "description": "Positive plan id." },
                    "reason": { "type": "string", "description": "Why this plan is being deleted." }
                  },
                  "required": ["planId", "reason"]
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "ListPipelineRuns",
            Description =
                "Lists the latest 20 GitHub Actions runs for this work directory (id, workflow, title, branch, state, elapsed, htmlUrl). " +
                "includeJobs adds each run's jobs (id, name, state). Use the ids with RenderA2ui PipelineRun. " +
                "Errors name the cause: no repository, gh missing, not signed in, rate limited.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "additionalProperties": false,
                  "properties": {
                    "includeJobs": { "type": "boolean", "description": "Also list each run's jobs (id, name, state, elapsed). Default false." }
                  }
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "ListNotes",
            Description =
                "List your scratch notes. Returns each note's name and token count, never the note text. Call this to see what you already have before you update or delete. This does not say whether a write fits; call CanCreateNote before CreateNote or UpdateNote.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {}
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "CanCreateNote",
            Description =
                "Check whether a scratch-note write is allowed. Call this before every CreateNote or UpdateNote. Caps: 20 notes, 1000 tokens each, 20000 tokens total. Optional name and content check that write (a new name is a create, an existing name is an update). With no arguments, reports whether another note can be created, plus the current totals. Returns allowed, reason, noteCount, totalTokens, and the caps. Does not list note names; call ListNotes for that. Does not write.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "name": { "type": "string", "description": "Optional note name. A new name is a create; an existing name is an update." },
                    "content": { "type": "string", "description": "Optional proposed full text. May be empty." }
                  }
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "CreateNote",
            Description =
                "Create a new scratch note. Call CanCreateNote first. name is the note's name and must end in .md, for example guidelines.md. content is the full text and may be empty. The text must be at most 1000 tokens. Fails if that name already exists (use UpdateNote), if this would be the 21st note, or if all notes together would pass 20000 tokens. Returns the name and the token count.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "name": { "type": "string", "description": "Note name ending in .md, for example guidelines.md." },
                    "content": { "type": "string", "description": "Full text. May be empty." }
                  },
                  "required": ["name", "content"]
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "UpdateNote",
            Description =
                "Edit an existing scratch note. Call CanCreateNote first. path is the note name from ListNotes, the same kind of name CreateNote takes, for example guidelines.md. Pass content to replace the whole note, or old_text and new_text, or edits. The note after the edit must be at most 1000 tokens, and all notes together must stay at most 20000. A missing name is an error; use CreateNote.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "path": { "type": "string", "description": "Path of the file to update." },
                    "old_text": {
                      "type": "string",
                      "description": "Text span to replace (single edit). Must be unique unless replace_all. Do not include ReadFile 'N|' prefixes."
                    },
                    "new_text": { "type": "string", "description": "Replacement text for old_text." },
                    "replace_all": {
                      "type": "boolean",
                      "description": "If true, replace every occurrence of old_text (default false). Also applies as default for edits[] items unless overridden."
                    },
                    "edits": {
                      "type": "array",
                      "description": "Ordered list of targeted replacements when multiple hunks are needed.",
                      "items": {
                        "type": "object",
                        "properties": {
                          "old_text": { "type": "string", "description": "Text span to replace. No ReadFile 'N|' prefixes." },
                          "new_text": { "type": "string" },
                          "replace_all": { "type": "boolean", "description": "Replace every occurrence for this edit (default: top-level replace_all)." }
                        },
                        "required": ["old_text", "new_text"]
                      }
                    },
                    "content": {
                      "type": "string",
                      "description": "Full-file rewrite only when targeted edits are impractical."
                    }
                  },
                  "required": ["path"]
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "DeleteNote",
            Description =
                "Delete one scratch note by the name ListNotes showed. Allowed even when you are at 20 notes or a note is over 1000 tokens, so a bad note can be removed. A missing name is an error. No token check.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "name": { "type": "string", "description": "Note name ending in .md." }
                  },
                  "required": ["name"]
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "WriteTempFile",
            Description =
                "Write a temporary visualization asset under .dyson/temp/. path is a leaf file name with an extension, such as chart.html, chart.css, or chart.js. The harness sanitizes it, inserts a random suffix before the extension, and returns the exact workspace-relative path. Pass that path verbatim as a RenderHtmlVisualization tempFile in a later stage. This does not create or overwrite project files.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "additionalProperties": false,
                  "properties": {
                    "path": {
                      "type": "string",
                      "description": "Leaf file name with an extension, such as chart.html. Not a directory and not a .dyson/temp/ path."
                    },
                    "content": {
                      "type": "string",
                      "description": "UTF-8 text to write. Capped at 512 KiB."
                    }
                  },
                  "required": ["path", "content"]
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "ReadTempFile",
            Description =
                "Read a temporary file previously returned by WriteTempFile. path must be that exact workspace-relative path under .dyson/temp/. Refuses every other path. Returns JSON with path, content, and byteLength.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "additionalProperties": false,
                  "properties": {
                    "path": {
                      "type": "string",
                      "description": "Exact workspace-relative path returned by WriteTempFile. A leaf under .dyson/temp/ with the random suffix."
                    }
                  },
                  "required": ["path"]
                }
                """,
        };

        // Root Meta Agent only. Not voice-gated. Not yielded from the drone tools.
        // Root Meta Agent variant: agentId instead of the default catalog's subagentId.
        yield return new DysonMcpTool
        {
            Name = "ChangeSubagentAIModel",
            Description =
                "Switch a direct child's model slug and/or reasoning effort. Idle or terminal child: applied now. " +
                "Busy child: lands at its next provider request (next tool round, or a compaction summary request); " +
                "the in-flight request is never cancelled. Stopped children are refused. Direct children only.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "agentId": {
                      "type": "integer",
                      "minimum": 1,
                      "description": "Id of the direct child whose model to switch (≥ 1)."
                    },
                    "modelSlug": {
                      "type": "string",
                      "description": "Optional model slug or display alias (same provider kind required). Omit to keep the child's current slug."
                    },
                    "reasoningEffort": {
                      "type": "string",
                      "description": "Optional freeform reasoning effort. Omit with a modelSlug to use that slug's default effort."
                    }
                  },
                  "required": ["agentId"]
                }
                """,
        };

        foreach (var tool in CreateWorkdirTools())
            yield return tool;
    }

    /// <summary>
    /// ListWorkdirs, OpenWorkdirsPanel, SwitchWorkdir. Shared by the root Meta Agent catalog and the voice sidecar
    /// (<see cref="DysonVoiceSidecarTools.ApplyAllowlist"/>); <see cref="DysonWorkDirectoryFocus"/> owns the owner gate.
    /// </summary>
    public static IEnumerable<DysonMcpTool> CreateWorkdirTools()
    {
        yield return new DysonMcpTool
        {
            Name = "ListWorkdirs",
            Description =
                "List this subject's work directories. " +
                "Returns a JSON array of { id, name, path, active }. path is the absolute path. " +
                "Only the Meta Agent or the voice sidecar of the work directory on screen may call this.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {}
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "OpenWorkdirsPanel",
            Description =
                "Open the existing work-directories panel. No parameters. " +
                "Only the Meta Agent or the voice sidecar of the work directory on screen may call this. " +
                "Does nothing when that panel is not on screen.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {}
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "SwitchWorkdir",
            Description =
                "Switch the work directory on screen. id is that work directory's Guid. " +
                "Only the Meta Agent or the voice sidecar of the work directory currently on screen may call this. " +
                "Does not turn voice mode off. Voice input follows the screen.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "id": { "type": "string", "description": "Work directory id (Guid)." }
                  },
                  "required": ["id"]
                }
                """,
        };
    }

    private static IEnumerable<DysonMcpTool> CreateReviewTools(string beforeSpawn)
    {
        yield return new DysonMcpTool
        {
            Name = "StartAsyncBugReviewAgent",
            Description =
                "Spawn a read-only Bug Review that reports findings, does not implement fixes, returns {agentId, persistenceId}, never waits, and does not get its own worktree. " +
                beforeSpawn,
            InputSchemaJson = ReadOnlyChildInputSchemaJson,
        };

        yield return new DysonMcpTool
        {
            Name = "StartAsyncSecurityReviewAgent",
            Description =
                "Spawn a read-only Security Review that reports findings, does not implement fixes, returns {agentId, persistenceId}, never waits, and does not get its own worktree. " +
                beforeSpawn,
            InputSchemaJson = ReadOnlyChildInputSchemaJson,
        };
    }

    /// <summary>
    /// The one <c>ReadMetaPlan</c> definition: on the default catalog (<see cref="DysonMcpPipeline.CreateDefault"/>) for every
    /// mode, and re-added by <see cref="CreatePlanBodyTools"/> on the two meta allowlists.
    /// </summary>
    public static DysonMcpTool CreateReadMetaPlanTool() => new()
    {
        Name = "ReadMetaPlan",
        Description =
            "Load a plan by planId (title + markdown + status). Returns the full markdown with no character cap. " +
            "The markdown is exactly the text EditMetaPlan matches old_text against; old_text may come from anywhere in it. " +
            "When you are presented with a plan number or planId and asked to build or follow that plan, and a plan path is not specified, call this tool before editing and treat the returned markdown as the brief. " +
            "A path, when one is also given, is not a substitute: if the id is the authority, still call this tool. " +
            "If your brief names a planId, read it before you start — it is the authoritative brief and it is kept current.",
        InputSchemaJson = """
            {
              "type": "object",
              "properties": {
                "planId": { "type": "integer", "description": "Positive plan id." }
              },
              "required": ["planId"]
            }
            """,
    };

    /// <summary>
    /// <c>ReadMetaPlan</c> and <c>EditMetaPlan</c>: on both the root Meta Agent (it cannot match old_text without
    /// the body) and every Meta Agent Drone. <c>EditMetaPlan</c> is meta-only; <c>SubmitMetaPlan</c> stays drone-only.
    /// </summary>
    private static IEnumerable<DysonMcpTool> CreatePlanBodyTools()
    {
        yield return CreateReadMetaPlanTool();

        yield return new DysonMcpTool
        {
            Name = "EditMetaPlan",
            Description =
                "Edit an existing meta plan in place, like WriteFile on a plan (same planId, same row; the plan list refreshes live, a plan viewer already open keeps the text it loaded until reopened). " +
                "Use it for targeted revisions, new sections, wording fixes, and applying user review comments. " +
                "Pass old_text and new_text, or edits (ordered; each applies to the result of the previous one), or content to replace the whole body — exactly one mode per call. " +
                "old_text must match exactly once unless replace_all; copy it from ReadMetaPlan's markdown field. " +
                "The call is atomic: if any edit fails the plan is unchanged and the error names the edit index and match count. " +
                "Make at most one EditMetaPlan call per plan per stage (same-stage calls run concurrently); put multiple hunks into edits[]. " +
                "Keep each call small. To add a section, replace a unique anchor line with the anchor plus the new text. " +
                "Optional title renames; optional summary is a revision note. Status is unchanged. Not a report.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "planId": { "type": "integer", "description": "Positive id of the plan to edit." },
                    "old_text": {
                      "type": "string",
                      "description": "Text span to replace (single edit). Must be unique unless replace_all. Copy from ReadMetaPlan's markdown."
                    },
                    "new_text": { "type": "string", "description": "Replacement text for old_text." },
                    "replace_all": {
                      "type": "boolean",
                      "description": "If true, replace every occurrence of old_text (default false). Also applies as default for edits[] items unless overridden."
                    },
                    "edits": {
                      "type": "array",
                      "description": "Ordered list of targeted replacements when multiple hunks are needed.",
                      "items": {
                        "type": "object",
                        "properties": {
                          "old_text": { "type": "string", "description": "Text span to replace." },
                          "new_text": { "type": "string" },
                          "replace_all": { "type": "boolean", "description": "Replace every occurrence for this edit (default: top-level replace_all)." }
                        },
                        "required": ["old_text", "new_text"]
                      }
                    },
                    "content": {
                      "type": "string",
                      "description": "Replace the whole plan body. Only when targeted edits are impractical; prefer old_text/edits."
                    },
                    "title": { "type": "string", "description": "Optional new plan title." },
                    "summary": { "type": "string", "description": "Optional one-line revision note (logged)." }
                  },
                  "required": ["planId"]
                }
                """,
        };
    }

    /// <summary>
    /// The four scratch-file tools, on both the root Meta Agent and every Meta Agent Drone.
    /// Not on the default catalog (Work, Explore, Plan, classic Drone do not get them).
    /// </summary>
    internal static IEnumerable<DysonMcpTool> CreateScratchTools()
    {
        const string use =
            "Scratch files are database-backed markdown documents scoped to this work directory and shown to the user in the Meta Agent page's Scratch tab. " +
            "Use them to store information such as user-requested reports, the general state of tasks, and research data. " +
            "Each file holds at most 131,072 characters (128K).";

        yield return new DysonMcpTool
        {
            Name = "CreateMetaScratchFile",
            Description =
                "Create a new scratch file and return its id. " + use +
                " The content may be empty but must not exceed 131,072 characters; a larger body is rejected and nothing is saved, so split big material across several files. " +
                "New files appear in the Scratch tab below any files the user has ordered. " +
                "Link a file in PostConversationMessage or PostUserQuestion with the built-in action key open_scratch:{id}.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "title": { "type": "string", "description": "Short human-readable file name shown in the Scratch tab." },
                    "content": { "type": "string", "description": "Full markdown body (max 131,072 characters)." }
                  },
                  "required": ["title", "content"]
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "ReadMetaScratchFile",
            Description =
                "Without id: list this work directory's scratch files in the user's Scratch-tab order as JSON [{id, title, chars, sortIndex, updatedUtc}] (no bodies). " +
                "With id: return that file's title and full markdown content. " + use +
                " Read before editing so old_text matches exactly; markdown is exactly the text EditMetaScratchFile matches old_text against.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "id": { "type": "integer", "description": "Scratch file id. Omit to list all files." }
                  }
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "EditMetaScratchFile",
            Description =
                "Edit an existing scratch file in place (same id). " + use +
                " Pass old_text and new_text, or edits (ordered; each applies to the result of the previous one), or content to replace the whole body — exactly one mode per call; title alone renames. " +
                "old_text must match exactly once unless replace_all; copy it from ReadMetaScratchFile's markdown. " +
                "The call is atomic: if any edit fails the file is unchanged and the error names the edit index and match count. " +
                "An edit that would push the file past 131,072 characters is rejected and nothing is saved. " +
                "Make at most one EditMetaScratchFile call per file per stage (same-stage calls run concurrently); put multiple hunks into edits[]. " +
                "Optional summary is a revision note.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "id": { "type": "integer", "description": "Positive id of the scratch file to edit." },
                    "old_text": {
                      "type": "string",
                      "description": "Text span to replace (single edit). Must be unique unless replace_all. Copy from ReadMetaScratchFile's markdown."
                    },
                    "new_text": { "type": "string", "description": "Replacement text for old_text." },
                    "replace_all": {
                      "type": "boolean",
                      "description": "If true, replace every occurrence of old_text (default false). Also applies as default for edits[] items unless overridden."
                    },
                    "edits": {
                      "type": "array",
                      "description": "Ordered list of targeted replacements when multiple hunks are needed.",
                      "items": {
                        "type": "object",
                        "properties": {
                          "old_text": { "type": "string", "description": "Text span to replace." },
                          "new_text": { "type": "string" },
                          "replace_all": { "type": "boolean", "description": "Replace every occurrence for this edit (default: top-level replace_all)." }
                        },
                        "required": ["old_text", "new_text"]
                      }
                    },
                    "content": {
                      "type": "string",
                      "description": "Replace the whole scratch file body. Only when targeted edits are impractical; prefer old_text/edits."
                    },
                    "title": { "type": "string", "description": "Optional new scratch file title." },
                    "summary": { "type": "string", "description": "Optional one-line revision note (logged)." }
                  },
                  "required": ["id"]
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "DeleteMetaScratchFile",
            Description =
                "Permanently delete a scratch file (no archive, no undo). " + use +
                " Delete only files that are obsolete or that the user asked to remove; reason is logged and must say why.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "id": { "type": "integer", "description": "Positive id of the scratch file to delete." },
                    "reason": { "type": "string", "description": "Why this scratch file is being deleted (required; logged)." }
                  },
                  "required": ["id", "reason"]
                }
                """,
        };
    }

    /// <summary>
    /// List / Read / Delete for the subagent reports a root Meta Agent session has received.
    /// Root Meta Agent only (not Meta Agent Drones, not the default catalog).
    /// </summary>
    internal static IEnumerable<DysonMcpTool> CreateSubagentReportTools()
    {
        const string use =
            "Every subagent report this Meta Agent session receives is saved automatically; the newest 50 are kept and older ones are deleted. " +
            "Use these tools to recover a report after context was compacted or summarized, or after DeleteMetaAgent removed the agent.";

        yield return new DysonMcpTool
        {
            Name = "ListSubagentReports",
            Description =
                "List saved subagent reports for this Meta Agent session, newest first, as JSON {reports:[{id,title}]} (no bodies). " + use,
            InputSchemaJson = """
                { "type": "object", "properties": {} }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "ReadSubagentReport",
            Description =
                "Return the full text of one saved subagent report as JSON {report}. Call ListSubagentReports first for the id. " + use,
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "id": { "type": "integer", "description": "Report id from ListSubagentReports." }
                  },
                  "required": ["id"]
                }
                """,
        };

        yield return new DysonMcpTool
        {
            Name = "DeleteSubagentReport",
            Description =
                "Permanently delete one saved subagent report (no undo). Use when a report is obsolete. " + use,
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "id": { "type": "integer", "description": "Report id to delete." }
                  },
                  "required": ["id"]
                }
                """,
        };
    }

    private static IEnumerable<DysonMcpTool> CreateMetaAgentDroneTools()
    {
        foreach (var tool in CreateReviewTools(
            "Before calling this tool, call ListSubagents. If an existing subagent already owns the work, reuse it with TriggerSubagentEvent instead of spawning a duplicate."))
            yield return tool;

        yield return new DysonMcpTool
        {
            Name = "SubmitMetaPlan",
            Description =
                "Create a meta plan, or replace an existing one wholesale when planId is given (stored in the database, not as a file). " +
                "Returns planId. To revise an existing plan prefer EditMetaPlan: targeted edits are small and cannot lose the rest of the plan. " +
                "A huge markdown body in one call can fail with invalid JSON, so create with a short skeleton and add sections via EditMetaPlan. " +
                "This is not a report — still call SubmitSubagentReport after it succeeds.",
            InputSchemaJson = """
                {
                  "type": "object",
                  "properties": {
                    "title": { "type": "string", "description": "Plan title." },
                    "markdown": { "type": "string", "description": "Plan body. Must be non-empty." },
                    "planId": { "type": "integer", "description": "Existing plan id to revise. Omit to create a new plan." },
                    "summary": { "type": "string", "description": "Optional one-line summary for the parent turn." }
                  },
                  "required": ["title", "markdown"]
                }
                """,
        };
    }
}
