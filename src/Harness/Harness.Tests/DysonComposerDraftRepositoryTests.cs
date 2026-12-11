using Microsoft.EntityFrameworkCore;

using DysonHarness;

namespace Harness.Tests;

public class DysonComposerDraftRepositoryTests
{
    [Fact]
    public async Task Save_then_get_round_trips_text_exactly_including_whitespace()
    {
        var (accessor, path) = DysonTempDb.OpenFileAccessor();
        try
        {
            var sessionId = await CreateSessionAsync(accessor);
            var drafts = Drafts(accessor);
            const string text = "  line one\n\tline two  \n";

            AssertOk(await drafts.SaveAsync(sessionId, text));

            var got = await drafts.GetAsync(sessionId);
            Assert.True(got.IsSuccess, got.IsError ? got.Error : null);
            Assert.Equal(text, got.Value);
        }
        finally
        {
            DeleteTemp(path);
        }
    }

    [Fact]
    public async Task Second_save_overwrites_and_leaves_one_row()
    {
        var (accessor, path) = DysonTempDb.OpenFileAccessor();
        try
        {
            var sessionId = await CreateSessionAsync(accessor);
            var drafts = Drafts(accessor);

            AssertOk(await drafts.SaveAsync(sessionId, "first"));
            AssertOk(await drafts.SaveAsync(sessionId, "second"));

            Assert.Equal("second", (await drafts.GetAsync(sessionId)).Value);
            Assert.Equal(1, await CountAsync(accessor));
        }
        finally
        {
            DeleteTemp(path);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n")]
    [InlineData(null)]
    public async Task Saving_empty_or_whitespace_deletes_the_row(string? blank)
    {
        var (accessor, path) = DysonTempDb.OpenFileAccessor();
        try
        {
            var sessionId = await CreateSessionAsync(accessor);
            var drafts = Drafts(accessor);
            AssertOk(await drafts.SaveAsync(sessionId, "keep me"));
            Assert.Equal(1, await CountAsync(accessor));

            AssertOk(await drafts.SaveAsync(sessionId, blank));

            Assert.Equal(0, await CountAsync(accessor));
            var got = await drafts.GetAsync(sessionId);
            Assert.True(got.IsSuccess, got.IsError ? got.Error : null);
            Assert.Equal("", got.Value);
        }
        finally
        {
            DeleteTemp(path);
        }
    }

    [Fact]
    public async Task Clear_deletes_and_a_missing_row_is_success()
    {
        var (accessor, path) = DysonTempDb.OpenFileAccessor();
        try
        {
            var sessionId = await CreateSessionAsync(accessor);
            var drafts = Drafts(accessor);

            AssertOk(await drafts.ClearAsync(sessionId));

            AssertOk(await drafts.SaveAsync(sessionId, "x"));
            AssertOk(await drafts.ClearAsync(sessionId));
            Assert.Equal("", (await drafts.GetAsync(sessionId)).Value);
            Assert.Equal(0, await CountAsync(accessor));
        }
        finally
        {
            DeleteTemp(path);
        }
    }

    [Fact]
    public async Task Over_cap_text_is_an_error_and_the_old_row_is_unchanged()
    {
        var (accessor, path) = DysonTempDb.OpenFileAccessor();
        try
        {
            var sessionId = await CreateSessionAsync(accessor);
            var drafts = Drafts(accessor);
            AssertOk(await drafts.SaveAsync(sessionId, "old"));

            var atCap = new string('a', DysonComposerDraftLimits.MaxChars);
            AssertOk(await drafts.SaveAsync(sessionId, atCap));
            Assert.Equal(atCap, (await drafts.GetAsync(sessionId)).Value);

            AssertOk(await drafts.SaveAsync(sessionId, "old"));
            var tooLong = await drafts.SaveAsync(sessionId, new string('a', DysonComposerDraftLimits.MaxChars + 1));

            Assert.True(tooLong.IsError);
            Assert.Equal("old", (await drafts.GetAsync(sessionId)).Value);
        }
        finally
        {
            DeleteTemp(path);
        }
    }

    [Fact]
    public async Task Empty_session_id_and_foreign_or_unknown_sessions_are_errors()
    {
        var (accessor, path) = DysonTempDb.OpenFileAccessor();
        try
        {
            var sessionId = await CreateSessionAsync(accessor);
            var owner = Drafts(accessor);
            AssertOk(await owner.SaveAsync(sessionId, "mine"));

            Assert.True((await owner.GetAsync(Guid.Empty)).IsError);
            Assert.True((await owner.SaveAsync(Guid.Empty, "x")).IsError);
            Assert.True((await owner.ClearAsync(Guid.Empty)).IsError);
            Assert.True((await owner.GetAsync(Guid.NewGuid())).IsError);

            var stranger = Drafts(accessor, DysonTempDb.Subject("someone-else"));
            Assert.True((await stranger.GetAsync(sessionId)).IsError);
            Assert.True((await stranger.SaveAsync(sessionId, "stolen")).IsError);
            Assert.True((await stranger.ClearAsync(sessionId)).IsError);

            Assert.Equal("mine", (await owner.GetAsync(sessionId)).Value);
        }
        finally
        {
            DeleteTemp(path);
        }
    }

    [Fact]
    public async Task Deleting_the_session_removes_the_draft()
    {
        var (accessor, path) = DysonTempDb.OpenFileAccessor();
        try
        {
            // Meta Agent roots refuse DeleteSessionAsync; the cascade is mode-agnostic, so use a Work session.
            var sessionId = await CreateSessionAsync(accessor, DysonAgentModes.Work);
            AssertOk(await Drafts(accessor).SaveAsync(sessionId, "draft"));
            Assert.Equal(1, await CountAsync(accessor));

            AssertOk(await DysonTempDb.Sessions(accessor).DeleteSessionAsync(sessionId));

            Assert.Equal(0, await CountAsync(accessor));
        }
        finally
        {
            DeleteTemp(path);
        }
    }

    [Fact]
    public async Task Two_sessions_keep_independent_drafts()
    {
        var (accessor, path) = DysonTempDb.OpenFileAccessor();
        try
        {
            var a = await CreateSessionAsync(accessor);
            var b = await CreateSessionAsync(accessor);
            var drafts = Drafts(accessor);

            AssertOk(await drafts.SaveAsync(a, "alpha"));
            Assert.Equal("", (await drafts.GetAsync(b)).Value);

            AssertOk(await drafts.SaveAsync(b, "beta"));
            AssertOk(await drafts.ClearAsync(a));

            Assert.Equal("", (await drafts.GetAsync(a)).Value);
            Assert.Equal("beta", (await drafts.GetAsync(b)).Value);
        }
        finally
        {
            DeleteTemp(path);
        }
    }

    private static DysonComposerDraftRepository Drafts(
        DysonDbAccessor accessor,
        IDysonSubjectContext? subject = null) =>
        new(accessor, subject ?? DysonFixedLocalSubjectContext.Instance);

    private static async Task<Guid> CreateSessionAsync(
        DysonDbAccessor accessor,
        string agentMode = DysonAgentModes.MetaAgent)
    {
        var created = await DysonTempDb.Sessions(accessor).CreateSessionAsync(new DysonSessionCreateRequest
        {
            RuntimeId = 1,
            AgentMode = agentMode,
            SystemPromptSnapshot = "root",
            Title = "drafts",
        });
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        return created.Value;
    }

    private static Task<int> CountAsync(DysonDbAccessor accessor) =>
        accessor.RunAsync((db, ct) => db.ComposerDrafts.CountAsync(ct));

    private static void DeleteTemp(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
        }
    }

    private static void AssertOk(VoidResult<string> result) =>
        Assert.True(result.IsSuccess, result.IsError ? result.Error : null);
}
