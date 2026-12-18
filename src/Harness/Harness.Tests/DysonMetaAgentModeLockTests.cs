using DysonHarness;

namespace Harness.Tests;

/// <summary>
/// A Meta Agent session never changes agent mode, and no session switches into Meta Agent
/// (<see cref="DysonSessionPolicy.ValidateAgentModeChange"/>, enforced in <see cref="DysonAgentSession.ApplyAgentMode"/>).
/// </summary>
public class DysonMetaAgentModeLockTests
{
    [Fact]
    public void Meta_session_mode_switch_is_refused_and_leaves_mode_and_prompt_unchanged()
    {
        var session = new StubSession(DysonAgentModes.MetaAgent);
        var prompt = session.SystemPrompt;
        var generation = session.SystemPromptGeneration;

        foreach (var target in new[] { DysonAgentModes.Work, DysonAgentModes.Plan, DysonAgentModes.Ask, DysonAgentModes.MetaAgentDrone })
        {
            var switched = session.ApplyAgentMode(target);
            Assert.True(switched.IsError);
            Assert.Equal(DysonSessionPolicy.MetaModeLockedMessage, switched.Error);
        }

        Assert.Equal(DysonAgentModes.MetaAgent, session.Mode);
        Assert.Equal(prompt, session.SystemPrompt);
        Assert.Equal(generation, session.SystemPromptGeneration);
        Assert.True(session.ApplyAgentMode(" meta agent ").IsSuccess);
    }

    [Fact]
    public void Normal_session_switches_between_allowed_modes_but_not_into_meta()
    {
        var session = new StubSession(DysonAgentModes.Work);
        foreach (var target in new[] { DysonAgentModes.Plan, DysonAgentModes.Ask, DysonAgentModes.BugReview, DysonAgentModes.Work })
        {
            Assert.True(session.ApplyAgentMode(target).IsSuccess);
            Assert.Equal(target, session.Mode);
        }

        var intoMeta = session.ApplyAgentMode(DysonAgentModes.MetaAgent);
        Assert.True(intoMeta.IsError);
        Assert.Equal(DysonSessionPolicy.MetaModePageOnlyMessage, intoMeta.Error);
        Assert.Equal(DysonAgentModes.Work, session.Mode);
    }

    private sealed class StubProvider : DysonAgentProvider;

    private sealed class StubSession(string mode)
        : DysonAgentSession(mode, new DysonAgentSessionConfig(), new StubProvider())
    {
        public override Task<Result<DysonStartSubagentResult, string>> CreateChildAsync(
            string agentMode,
            string task,
            string? context = null,
            IReadOnlyList<DysonSessionTodoReplaceItem>? initialTodos = null,
            string? modelSlug = null,
            string? reasoningEffort = null,
            IReadOnlyList<string>? contextFiles = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> LoadFunctionalContextAsync(
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptAsync(
            string prompt,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> PromptAsync(
            string prompt,
            IReadOnlyList<string> filePaths,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> PromptHarnessTurnAsync(
            DysonAgentTurn turn,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> PromptBeginBuildPlanAsync(
            string planRelativePath,
            IReadOnlyList<string>? reportBlocks = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> PromptSubagentReportProcessingAsync(
            DysonAgentInterrupt interrupt,
            string? title = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> PromptSubagentReportProcessingAsync(
            string instruction,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> PromptShellExitedAsync(
            DysonAgentInterrupt interrupt,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<Result<DysonAgentSessionEvent, string>> WaitForNotifyAsync(
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
