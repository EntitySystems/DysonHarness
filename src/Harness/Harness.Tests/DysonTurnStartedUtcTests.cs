using DysonHarness;

namespace Harness.Tests;

/// <summary>
/// The transcript sorts by <see cref="DysonAgentTurn.StartedUtc"/>. A turn created (queued / held) early but
/// started late must be stamped when it starts (<c>AddTurn</c>), not when it was created.
/// </summary>
public class DysonTurnStartedUtcTests
{
    [Fact]
    public void Held_turn_created_early_is_restamped_when_added_and_sorts_after_turns_that_ran_first()
    {
        var session = new StubSession();
        var held = DysonAgentSession.CreateNormalTurn("held parent message");
        var created = held.StartedUtc;
        held.StartedUtc = created.AddHours(-1); // created long before it runs

        var ranFirst = DysonAgentSession.CreateNormalTurn("ran while held");
        session.AddTurnForTest(ranFirst);
        var beforeStart = DateTime.UtcNow;
        session.AddTurnForTest(held);

        Assert.True(held.StartedUtc >= beforeStart, "StartedUtc must be the actual start time.");
        Assert.True(held.StartedUtc >= ranFirst.StartedUtc);
        var byStarted = session.Turns.OrderBy(t => t.StartedUtc).Select(t => t.Id).ToArray();
        Assert.Equal([ranFirst.Id, held.Id], byStarted);
    }

    [Fact]
    public void Completed_turn_keeps_its_StartedUtc_when_added()
    {
        var session = new StubSession();
        var stamp = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var done = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.Normal,
            StartedUtc = stamp,
            CompletedUtc = stamp.AddSeconds(4),
        };

        session.AddTurnForTest(done);

        Assert.Equal(stamp, done.StartedUtc);
    }

    [Fact]
    public void RestoreFromPersisted_never_restamps_StartedUtc_even_for_incomplete_turns()
    {
        var created = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var done = DysonTurnPersistence.ToEntity(
            new DysonAgentTurn
            {
                Kind = DysonAgentTurnKind.Normal,
                Instruction = "done",
                StartedUtc = created,
                CompletedUtc = created.AddSeconds(2),
            },
            Guid.NewGuid(),
            sequence: 1);
        var open = DysonTurnPersistence.ToEntity(
            new DysonAgentTurn
            {
                Kind = DysonAgentTurnKind.Normal,
                Instruction = "interrupted",
                StartedUtc = created.AddMinutes(1),
            },
            Guid.NewGuid(),
            sequence: 2);
        open.CompletedUtc = null;

        var session = new StubSession();
        session.RestoreForTest(new DysonPersistedSession
        {
            Session = new DysonSessionEntity
            {
                Id = Guid.NewGuid(),
                RuntimeId = 0,
                AgentMode = DysonAgentModes.Work,
                Status = DysonSessionStatus.Active,
                Title = "restore",
                SystemPromptSnapshot = "snap",
                CreatedUtc = DateTime.UtcNow,
                UpdatedUtc = DateTime.UtcNow,
                LastActivityUtc = DateTime.UtcNow,
            },
            Turns = [done, open],
            Logs = [],
            Todos = [],
        });

        Assert.Equal(created, session.Turns[0].StartedUtc);
        Assert.Equal(created.AddMinutes(1), session.Turns[1].StartedUtc);
    }

    private sealed class StubProvider : DysonAgentProvider;

    private sealed class StubSession() : DysonAgentSession(
        DysonAgentModes.Work,
        new DysonAgentSessionConfig(),
        new StubProvider())
    {
        public void AddTurnForTest(DysonAgentTurn turn) => AddTurn(turn);

        public void RestoreForTest(DysonPersistedSession state) => RestoreFromPersisted(state);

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
            => Task.FromResult(VoidResult<string>.Success);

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
