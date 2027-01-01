using DysonHarness;

namespace Harness.Tests;

/// <summary>
/// Distinctive-substring checks for Meta Agent / Meta Agent Drone system prompts.
/// Whole-text equality is avoided so wording tweaks do not force a test edit.
/// </summary>
public class DysonMetaAgentDirectiveTests
{
    [Fact]
    public void Run()
    {
        AssertMetaAgentForMode();
        AssertMetaAgentDroneForMode();
        AssertBothDifferFromWork();
        AssertSubmitMetaPlanIsNotAReportInMandate();
        AssertMetaAgentDroneFirstTurnMandate();
        AssertWorkerMandate();
    }

    [Fact]
    public void Secure_data_lines_are_in_meta_and_drone_directives_only()
    {
        const string meta = "Secrets, passwords, API keys, and tokens go through RequestSecureData only.";
        const string drone = "You cannot ask the user for a password, API key, or token. If you need one, TriggerParentEvent and let the Meta Agent call RequestSecureData.";
        MustContain(DysonAgentSystemPrompts.MetaAgentDirective, meta, "MetaAgentDirective");
        MustContain(DysonAgentSystemPrompts.MetaAgentDroneDirective, drone, "MetaAgentDroneDirective");
        MustNotContain(DysonAgentSystemPrompts.DroneDirective, "RequestSecureData", "DroneDirective");
    }

    [Fact]
    public void Rename_rule_is_in_the_meta_agent_drone_directive_only()
    {
        MustContain(DysonAgentSystemPrompts.MetaAgentDroneDirective, "call RenameSession with a short human-readable title", "MetaAgentDroneDirective");
        MustContain(DysonAgentSystemPrompts.MetaAgentDroneDirective, "Do not rename every turn", "MetaAgentDroneDirective");
        MustNotContain(DysonAgentSystemPrompts.DroneDirective, "Session title:", "DroneDirective");
    }

    [Fact]
    public void Hud_bullet_is_in_the_meta_directive_only()
    {
        var meta = DysonAgentSystemPrompts.MetaAgentDirective;
        MustContain(meta, DysonMetaHud.SurfaceId, "MetaAgentDirective");
        MustContain(meta, $"at most {DysonMetaHud.MaxHeightPercent}% of the screen height", "MetaAgentDirective");
        MustContain(meta, "Never create a second dashboard", "MetaAgentDirective");
        MustNotContain(DysonAgentSystemPrompts.MetaAgentDroneDirective, DysonMetaHud.SurfaceId, "MetaAgentDroneDirective");
    }

    [Fact]
    public void Classic_drone_child_of_meta_agent_drone_gets_worker_mandate_only_there()
    {
        const string heading = "Coordinated worker mandate";
        var worker = DysonAgentSession.BuildChildFirstPrompt(DysonAgentModes.MetaAgentDrone, DysonAgentModes.Drone, "task", null);
        MustContain(worker, heading, "Meta Agent Drone -> Drone first prompt");
        MustContain(worker, "Drone mandate (first turn only)", "Meta Agent Drone -> Drone first prompt");

        var workDrone = DysonAgentSession.BuildChildFirstPrompt(DysonAgentModes.Work, DysonAgentModes.Drone, "task", null);
        MustNotContain(workDrone, heading, "Work -> Drone first prompt");

        var explore = DysonAgentSession.BuildChildFirstPrompt(DysonAgentModes.MetaAgentDrone, DysonAgentModes.Explore, "task", null);
        MustNotContain(explore, heading, "Meta Agent Drone -> Explore first prompt");
    }

    [Fact]
    public void WithBrowser_appends_sentence_only_for_root_meta_agent_when_tools_are_on()
    {
        var on = DysonAgentSystemPrompts.WithBrowser(
            DysonAgentSystemPrompts.MetaAgentDirective,
            DysonAgentModes.MetaAgent,
            true);
        Assert.Contains(DysonAgentSystemPrompts.MetaAgentBrowserSentence, on, StringComparison.Ordinal);

        var off = DysonAgentSystemPrompts.WithBrowser(
            DysonAgentSystemPrompts.MetaAgentDirective,
            DysonAgentModes.MetaAgent,
            false);
        Assert.Equal(DysonAgentSystemPrompts.MetaAgentDirective, off);
        Assert.DoesNotContain("BrowserWaitForNavigation", off, StringComparison.Ordinal);

        var drone = DysonAgentSystemPrompts.WithBrowser(
            DysonAgentSystemPrompts.MetaAgentDroneDirective,
            DysonAgentModes.MetaAgentDrone,
            true);
        Assert.Equal(DysonAgentSystemPrompts.MetaAgentDroneDirective, drone);
    }

    [Fact]
    public void WithVoice_AppendsBlockOnlyForMetaAgentWhenOn()
    {
        var on = DysonAgentSystemPrompts.WithVoice(
            DysonAgentSystemPrompts.MetaAgentDirective,
            DysonAgentModes.MetaAgent,
            true);
        Assert.Contains("MessageVoiceModeSidecar", on, StringComparison.Ordinal);
        Assert.Contains("Voice mode (on):", on, StringComparison.Ordinal);
        Assert.Contains("You have no SpeakToUser tool.", on, StringComparison.Ordinal);

        var off = DysonAgentSystemPrompts.WithVoice(
            DysonAgentSystemPrompts.MetaAgentDirective,
            DysonAgentModes.MetaAgent,
            false);
        Assert.Equal(DysonAgentSystemPrompts.MetaAgentDirective, off);

        var drone = DysonAgentSystemPrompts.WithVoice(
            DysonAgentSystemPrompts.MetaAgentDroneDirective,
            DysonAgentModes.MetaAgentDrone,
            true);
        Assert.Equal(DysonAgentSystemPrompts.MetaAgentDroneDirective, drone);
    }

    private static void AssertWorkerMandate()
    {
        var text = DysonAgentSystemPrompts.MetaAgentDroneWorkerFirstTurnMandate;
        MustContain(text, "Edit only the files your task names", nameof(DysonAgentSystemPrompts.MetaAgentDroneWorkerFirstTurnMandate));
        MustContain(text, "Do not commit", nameof(DysonAgentSystemPrompts.MetaAgentDroneWorkerFirstTurnMandate));
    }

    private static void AssertMetaAgentForMode()
    {
        var text = Prompt("Meta Agent");
        MustContain(text, DysonAgentSystemPrompts.SharedPreamble.Trim(), "Meta Agent ForMode shared preamble");
        MustContain(text, "never block", "Meta Agent ForMode");
        MustContain(
            text,
            "Passing timeoutSeconds ≥ 1 on MessageMetaAgentDrone blocks this turn for at most that many seconds (max 20) and then returns; the default (omit it) does not block.",
            "Meta Agent ForMode");
        MustNotContain(text, "BrowserWaitForNavigation", "Meta Agent ForMode");
        MustContain(text, "Reuse over re-spawn", "Meta Agent ForMode");
        MustContain(text, "You cannot touch the filesystem", "Meta Agent ForMode");
        MustContain(text, "ListNotes", "Meta Agent ForMode");
        MustContain(text, "CanCreateNote", "Meta Agent ForMode");
        MustContain(text, "standing user guidelines", "Meta Agent ForMode");
        MustNotContain(text, "The only disk access", "Meta Agent ForMode");
        MustNotContain(text, ".dyson/scratch", "Meta Agent ForMode");
        // The meta page renders posted messages only; prose-only turns show the user nothing.
        // Pinned so the one instruction standing between the agent and a blank screen is not softened away.
        MustContain(text, "PostConversationMessage is your voice for status, results, and anything that is not a question", "Meta Agent ForMode");
        MustContain(
            text,
            "A question to the user goes through PostUserQuestion, not PostConversationMessage. Give choices when the options are known, and set multiSelect when more than one can apply.",
            "Meta Agent ForMode");
        MustContain(
            text,
            "When you are not sure which questions are still open — after compaction, after a restart, or before you update or delete one — call ListUserQuestions. It returns pending questionIds. When a question you posted is outdated — superseded, already decided another way, or no longer relevant — call UpdateUserQuestion with its questionId, or DeleteUserQuestion to withdraw it. Do not leave it open and do not post a duplicate. UpdateUserQuestion replaces the card in place. DeleteUserQuestion removes it from the Questions list and marks the bubble Withdrawn.",
            "Meta Agent ForMode");
        MustContain(
            text,
            "Conversation actions are required whenever a posted message names something the user would open. When you PostConversationMessage or PostUserQuestion and the message names a plan, a workspace file, or an http(s) URL the user would reasonably want to open, attach one action per target. Do this on status updates, questions, and results — not only when a plan is first submitted. A message may carry several actions, up to 8 (the tool maximum; do not ask for more). name is a short human label; func is one of these built-in keys and needs no RegisterConversationAction call: open_plan:{planId} opens that plan, open_file:{path} opens a work-relative file, and open_url:{url} opens an http or https link. Do not attach actions for data that is not a plan id, a workspace file, or an http(s) URL. Do not invent func keys.",
            "Meta Agent ForMode");
        MustContain(
            text,
            "RenderA2ui renders A2UI v1.0 JSON inline in this chat with the Dyson kit; pass questionId to answer a PostUserQuestion card from a form. The built-in dyson-a2ui skill later in this prompt has the format; do not LoadSkill it.",
            "Meta Agent ForMode");
        MustContain(text, "Users prefer seeing to reading. When it makes sense", "Meta Agent ForMode");
        MustContain(
            text,
            "Rule: use RenderA2ui when the reply has 3 or more items, numbers, media, structure, or actions. Use a plain PostConversationMessage for one sentence, small talk, or a quick ack. A surface is itself a posted bubble, so never post the same content both ways.",
            "Meta Agent ForMode");
        MustNotContain(text, "Use it often when a component", "Meta Agent ForMode");
        MustContain(text, "visualizationId", "Meta Agent ForMode");
        MustContain(text, "WriteTempFile", "Meta Agent ForMode");
        MustContain(text, "ReadTempFile", "Meta Agent ForMode");
        // The todo list outlives the roster and the transcript; posted messages do not come back on later turns.
        MustContain(text, "ListTodos before you answer whether work was dispatched", "Meta Agent ForMode");
        MustContain(text, "A posted message is shown to the user and is not in later turns", "Meta Agent ForMode");
        MustContain(text, "blocked inside TriggerParentEvent", "Meta Agent ForMode");
        MustContain(
            text,
            "a parent-event continuation is mandatory. Before that turn ends, call RespondToSubagentEvent unless this is a question only the user can answer. Status (what landed, what is next): ack the same turn and PostConversationMessage that status. A question you already know: answer the same turn; do not ask the user. A question only the user can decide: PostUserQuestion the question, do not respond yet, keep subagentId and eventId; the answer arrives on the next user turn and carries the same event; then RespondToSubagentEvent with their answer. Do not start another drone for the same question. Do not end a status turn without the ack.",
            "Meta Agent ForMode");
        MustContain(text, "Do not mention the continuation", "Meta Agent ForMode");
        MustNotContain(text, "reports failed with the question", "Meta Agent ForMode");
        MustContain(text, "useWorktree false", "Meta Agent ForMode");
        MustContain(text, "existingWorktreePath", "Meta Agent ForMode");
        MustContain(text, "StartAsyncMetaAgentDrone", "Meta Agent ForMode");
        MustContain(text, "StartAsyncBugReviewAgent", "Meta Agent ForMode");
        MustContain(text, "StartAsyncSecurityReviewAgent", "Meta Agent ForMode");
        MustContain(text, "Do not edit files yourself", "Meta Agent ForMode");
        // Dispatch shapes for code changes (plan 68): one coordinator by default, parallel direct only when disjoint.
        MustContain(text, "Code changes: one coordinator, or parallel direct drones", "Meta Agent ForMode");
        MustContain(text, "A. Coordinator, the default", "Meta Agent ForMode");
        MustContain(text, "B. Parallel direct", "Meta Agent ForMode");
        MustContain(text, "whenever you are not sure", "Meta Agent ForMode");
        MustContain(text, "Before B, write in the dispatch todo why the slices do not overlap", "Meta Agent ForMode");
        MustContain(text, $"refuses a new useWorktree true drone while {DysonMetaAgentTools.MaxRunningWorktreeDrones} are running", "Meta Agent ForMode");
        MustNotContain(text, "Create a new drone only for genuinely independent work", "Meta Agent ForMode");
        MustContain(text, "todos is required", "Meta Agent ForMode");
    }

    private static void AssertMetaAgentDroneForMode()
    {
        var text = Prompt("Meta Agent Drone");
        MustContain(text, "Explore first", "Meta Agent Drone ForMode");
        MustContain(text, "SubmitMetaPlan", "Meta Agent Drone ForMode");
        MustContain(text, "must still SubmitSubagentReport", "Meta Agent Drone ForMode");
        MustContain(text, "Do not implement it, and do not commit anything on your branch.", "Meta Agent Drone ForMode");
        MustContain(text, "TriggerParentEvent is how you talk to the Meta Agent", "Meta Agent Drone ForMode");
        MustContain(text, "when you finish a section of the implementation", "Meta Agent Drone ForMode");
        MustContain(text, "Do not SubmitSubagentReport to ask a question or to give a status", "Meta Agent Drone ForMode");
        MustContain(
            text,
            "you are the parent of events from your own children. RespondToSubagentEvent before the turn ends. Status: short ack the same turn. A question you know: answer the same turn. A question you do not know: TriggerParentEvent to your parent with kind message, wait for that reply, then RespondToSubagentEvent to the child with the answer. You cannot PostConversationMessage. Do not spawn another agent for the same question. Do not use kind askQuestion or promptUserDialog.",
            "Meta Agent Drone ForMode");
        MustContain(text, "StartAsyncBugReviewAgent", "Meta Agent Drone ForMode");
        MustContain(text, "StartAsyncSecurityReviewAgent", "Meta Agent Drone ForMode");
        MustContain(text, "StartAsyncMetaAgentDrone", "Meta Agent Drone ForMode");
        MustNotContain(text, "There is no path from you to the user", "Meta Agent Drone ForMode");
        MustContain(text, "Coordinating workers:", "Meta Agent Drone ForMode");
        MustContain(text, "No file belongs to two slices", "Meta Agent Drone ForMode");
        MustContain(text, "Workers do not commit. You commit once.", "Meta Agent Drone ForMode");
        MustContain(text, "Never SubmitSubagentReport while a worker is still running", "Meta Agent Drone ForMode");
        // Plan 252: the Todos block lives in the system prompt so it survives compaction.
        MustContain(text, "ListTodos at the start of your first turn", "Meta Agent Drone ForMode");
        MustContain(text, "do not call ListTodos just to re-read it", "Meta Agent Drone ForMode");
        MustNotContain(text, "again after every compaction", "Meta Agent Drone ForMode");
    }

    private static void AssertBothDifferFromWork()
    {
        var meta = Prompt("Meta Agent");
        var drone = Prompt("Meta Agent Drone");
        var work = Prompt("Work");
        if (meta == work)
            throw new InvalidOperationException("ForMode(\"Meta Agent\") must differ from ForMode(\"Work\").");
        if (drone == work)
            throw new InvalidOperationException("ForMode(\"Meta Agent Drone\") must differ from ForMode(\"Work\").");
        if (meta == drone)
            throw new InvalidOperationException("ForMode(\"Meta Agent\") must differ from ForMode(\"Meta Agent Drone\").");
    }

    private static void AssertSubmitMetaPlanIsNotAReportInMandate()
    {
        MustContain(
            DysonAgentSystemPrompts.SubagentReportRequiredMandate,
            "SubmitMetaPlan is not a report",
            nameof(DysonAgentSystemPrompts.SubagentReportRequiredMandate));
        MustContain(
            DysonAgentSystemPrompts.SubagentReportRequiredMandate,
            "must still call SubmitSubagentReport naming the planId",
            nameof(DysonAgentSystemPrompts.SubagentReportRequiredMandate));
    }

    private static void AssertMetaAgentDroneFirstTurnMandate()
    {
        var text = DysonAgentSystemPrompts.MetaAgentDroneFirstTurnMandate;
        MustContain(text, "That is the final state only", nameof(DysonAgentSystemPrompts.MetaAgentDroneFirstTurnMandate));
        MustContain(text, "At each section boundary", nameof(DysonAgentSystemPrompts.MetaAgentDroneFirstTurnMandate));
        MustContain(text, "Never report failed just to ask a question or to give a status", nameof(DysonAgentSystemPrompts.MetaAgentDroneFirstTurnMandate));
        MustContain(text, "StartAsyncBugReviewAgent", nameof(DysonAgentSystemPrompts.MetaAgentDroneFirstTurnMandate));
        MustContain(text, "StartAsyncSecurityReviewAgent", nameof(DysonAgentSystemPrompts.MetaAgentDroneFirstTurnMandate));
        MustContain(text, "contextFiles", nameof(DysonAgentSystemPrompts.MetaAgentDroneFirstTurnMandate));
        MustNotContain(text, "Blocked or needing a decision", nameof(DysonAgentSystemPrompts.MetaAgentDroneFirstTurnMandate));
        MustContain(
            text,
            "you are the parent of events from your own children. RespondToSubagentEvent before the turn ends. Status: short ack the same turn. A question you know: answer the same turn. A question you do not know: TriggerParentEvent to your parent with kind message, wait for that reply, then RespondToSubagentEvent to the child with the answer. You cannot PostConversationMessage. Do not spawn another agent for the same question. Do not use kind askQuestion or promptUserDialog.",
            nameof(DysonAgentSystemPrompts.MetaAgentDroneFirstTurnMandate));
    }

    private static string Prompt(string mode)
    {
        var result = DysonAgentSystemPrompts.ForMode(mode);
        if (result.IsError)
            throw new InvalidOperationException($"ForMode(\"{mode}\") failed: {result.Error}");
        if (string.IsNullOrWhiteSpace(result.Value))
            throw new InvalidOperationException($"ForMode(\"{mode}\") returned empty.");
        return result.Value;
    }

    private static void MustContain(string text, string needle, string subject)
    {
        if (!text.Contains(needle, StringComparison.Ordinal))
            throw new InvalidOperationException($"{subject} must contain '{needle}'.");
    }

    private static void MustNotContain(string text, string needle, string subject)
    {
        if (text.Contains(needle, StringComparison.Ordinal))
            throw new InvalidOperationException($"{subject} must not contain '{needle}'.");
    }
}
