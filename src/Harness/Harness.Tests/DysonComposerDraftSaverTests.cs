using DysonHarness;

namespace Harness.Tests;

public class DysonComposerDraftSaverTests
{
    // Long debounce: tests that call FlushAsync must not race the timer. DisposeAsync cancels it.
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);

    private static readonly Guid A = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid B = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

    [Fact]
    public async Task Update_for_another_session_writes_the_first_under_its_own_id()
    {
        var repo = new FakeRepo();
        await using var saver = new DysonComposerDraftSaver(repo, Long);

        saver.Update(A, "x");
        saver.Update(B, "y");
        AssertOk(await saver.FlushAsync());

        Assert.Equal([$"save {A} x", $"save {B} y"], repo.Calls);
        Assert.DoesNotContain($"save {B} x", repo.Calls);
    }

    [Fact]
    public async Task Many_updates_inside_the_window_cause_one_write()
    {
        var repo = new FakeRepo();
        await using var saver = new DysonComposerDraftSaver(repo, Long);

        for (var i = 0; i < 50; i++)
            saver.Update(A, "t" + i);
        AssertOk(await saver.FlushAsync());
        AssertOk(await saver.FlushAsync());

        Assert.Equal([$"save {A} t49"], repo.Calls);
    }

    [Fact]
    public async Task Debounce_timer_writes_the_latest_text_once_without_a_flush()
    {
        var repo = new FakeRepo();
        await using var saver = new DysonComposerDraftSaver(repo, TimeSpan.FromMilliseconds(50));

        for (var i = 0; i < 10; i++)
            saver.Update(A, "t" + i);

        await repo.FirstSave.Task.WaitAsync(TimeSpan.FromSeconds(10));
        AssertOk(await saver.FlushAsync());

        Assert.Equal([$"save {A} t9"], repo.Calls);
    }

    [Fact]
    public async Task Clear_after_update_drops_the_save_and_clears_the_row()
    {
        var repo = new FakeRepo();
        await using var saver = new DysonComposerDraftSaver(repo, Long);

        saver.Update(A, "x");
        AssertOk(await saver.ClearAsync(A));
        AssertOk(await saver.FlushAsync());

        Assert.Equal([$"clear {A}"], repo.Calls);
    }

    [Fact]
    public async Task Clear_leaves_a_pending_entry_of_another_session_alone()
    {
        var repo = new FakeRepo();
        await using var saver = new DysonComposerDraftSaver(repo, Long);

        saver.Update(B, "keep");
        AssertOk(await saver.ClearAsync(A));
        AssertOk(await saver.FlushAsync());

        Assert.Equal([$"clear {A}", $"save {B} keep"], repo.Calls);
    }

    [Fact]
    public async Task Load_flushes_the_pending_save_first_then_reads()
    {
        var repo = new FakeRepo();
        repo.Stored[B] = "stored-b";
        await using var saver = new DysonComposerDraftSaver(repo, Long);

        saver.Update(A, "x");
        var loaded = await saver.LoadAsync(B);

        Assert.True(loaded.IsSuccess, loaded.IsError ? loaded.Error : null);
        Assert.Equal("stored-b", loaded.Value);
        Assert.Equal([$"save {A} x", $"get {B}"], repo.Calls);
    }

    [Fact]
    public async Task Dispose_flushes_the_pending_save_and_later_updates_are_ignored()
    {
        var repo = new FakeRepo();
        var saver = new DysonComposerDraftSaver(repo, Long);

        saver.Update(A, "unsaved");
        await saver.DisposeAsync();
        saver.Update(A, "after");
        await saver.DisposeAsync();

        Assert.Equal([$"save {A} unsaved"], repo.Calls);
    }

    [Fact]
    public async Task Background_write_failure_is_reported_through_SaveFailed()
    {
        var repo = new FakeRepo { FailSaves = true };
        var failed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var saver = new DysonComposerDraftSaver(repo, TimeSpan.FromMilliseconds(20))
        {
            SaveFailed = e => failed.TrySetResult(e),
        };

        saver.Update(A, "x");

        Assert.Equal("boom", await failed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Throwing_repo_load_and_clear_come_back_as_errors_and_a_failed_load_flush_is_reported()
    {
        var repo = new FakeRepo { FailSaves = true, ThrowOnReadAndClear = true };
        string? reported = null;
        await using var saver = new DysonComposerDraftSaver(repo, Long) { SaveFailed = e => reported = e };

        saver.Update(A, "x");
        var loaded = await saver.LoadAsync(A);
        var cleared = await saver.ClearAsync(A);

        Assert.True(loaded.IsError);
        Assert.True(cleared.IsError);
        Assert.Equal("boom", reported);
    }

    private static void AssertOk(VoidResult<string> result) =>
        Assert.True(result.IsSuccess, result.IsError ? result.Error : null);

    private sealed class FakeRepo : IDysonComposerDraftRepository
    {
        private readonly object _lock = new();
        private readonly List<string> _calls = [];

        public Dictionary<Guid, string> Stored { get; } = [];
        public bool FailSaves { get; init; }
        public bool ThrowOnReadAndClear { get; init; }
        public TaskCompletionSource FirstSave { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<string> Calls
        {
            get
            {
                lock (_lock)
                    return [.. _calls];
            }
        }

        public Task<Result<string, string>> GetAsync(Guid sessionId, CancellationToken cancellationToken = default)
        {
            if (ThrowOnReadAndClear)
                throw new InvalidOperationException("database is locked");
            lock (_lock)
            {
                _calls.Add($"get {sessionId}");
                return Task.FromResult(Result<string, string>.AsValue(Stored.GetValueOrDefault(sessionId, "")));
            }
        }

        public Task<VoidResult<string>> SaveAsync(
            Guid sessionId,
            string? text,
            CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                if (FailSaves)
                    return Task.FromResult(VoidResult<string>.AsError("boom"));

                _calls.Add($"save {sessionId} {text}");
                Stored[sessionId] = text ?? "";
            }

            FirstSave.TrySetResult();
            return Task.FromResult(VoidResult<string>.Success);
        }

        public Task<VoidResult<string>> ClearAsync(Guid sessionId, CancellationToken cancellationToken = default)
        {
            if (ThrowOnReadAndClear)
                throw new InvalidOperationException("database is locked");
            lock (_lock)
            {
                _calls.Add($"clear {sessionId}");
                Stored.Remove(sessionId);
            }

            return Task.FromResult(VoidResult<string>.Success);
        }
    }
}
