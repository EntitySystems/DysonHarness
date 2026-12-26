using DysonHarness;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Harness.Tests;

/// <summary>Desktop Meta HUD open mode stored per session (<see cref="DysonSessionEntity.HudManual"/>).</summary>
public class DysonMetaHudSessionModeTests
{
    [Fact]
    public async Task New_session_defaults_to_auto()
    {
        var (accessor, path) = DysonTempDb.OpenFileAccessor();
        try
        {
            var sessions = DysonTempDb.Sessions(accessor);
            var id = await CreateSessionAsync(sessions);

            var mode = await DysonMetaHud.LoadManualAsync(sessions, id);
            Assert.True(mode.IsSuccess, mode.IsError ? mode.Error : null);
            Assert.False(mode.Value);
        }
        finally
        {
            DeleteTemp(path);
        }
    }

    [Fact]
    public async Task Set_then_get_round_trips_and_sessions_stay_independent()
    {
        var (accessor, path) = DysonTempDb.OpenFileAccessor();
        try
        {
            var sessions = DysonTempDb.Sessions(accessor);
            var a = await CreateSessionAsync(sessions);
            var b = await CreateSessionAsync(sessions);

            AssertOk(await DysonMetaHud.SaveManualAsync(sessions, a, manual: true));
            Assert.True((await sessions.GetHudManualAsync(a)).Value);
            Assert.False((await sessions.GetHudManualAsync(b)).Value);

            AssertOk(await DysonMetaHud.SaveManualAsync(sessions, b, manual: true));
            AssertOk(await DysonMetaHud.SaveManualAsync(sessions, a, manual: false));
            Assert.False((await sessions.GetHudManualAsync(a)).Value);
            Assert.True((await sessions.GetHudManualAsync(b)).Value);
        }
        finally
        {
            DeleteTemp(path);
        }
    }

    [Fact]
    public async Task Unknown_and_foreign_sessions_are_errors()
    {
        var (accessor, path) = DysonTempDb.OpenFileAccessor();
        try
        {
            var sessions = DysonTempDb.Sessions(accessor);
            var id = await CreateSessionAsync(sessions);

            Assert.True((await sessions.GetHudManualAsync(Guid.NewGuid())).IsError);
            Assert.True((await sessions.SetHudManualAsync(Guid.NewGuid(), true)).IsError);

            var stranger = DysonTempDb.Sessions(accessor, DysonTempDb.Subject("someone-else"));
            Assert.True((await stranger.GetHudManualAsync(id)).IsError);
            Assert.True((await stranger.SetHudManualAsync(id, true)).IsError);
            Assert.False((await sessions.GetHudManualAsync(id)).Value);
        }
        finally
        {
            DeleteTemp(path);
        }
    }

    [Fact]
    public async Task Deleting_the_session_removes_the_mode()
    {
        var (accessor, path) = DysonTempDb.OpenFileAccessor();
        try
        {
            // Meta Agent roots refuse DeleteSessionAsync; the column goes with the row in any mode.
            var sessions = DysonTempDb.Sessions(accessor);
            var id = await CreateSessionAsync(sessions, DysonAgentModes.Work);
            AssertOk(await sessions.SetHudManualAsync(id, true));

            AssertOk(await sessions.DeleteSessionAsync(id));

            Assert.True((await sessions.GetHudManualAsync(id)).IsError);
        }
        finally
        {
            DeleteTemp(path);
        }
    }

    [Fact]
    public async Task Setting_the_mode_does_not_bump_session_activity()
    {
        var (accessor, path) = DysonTempDb.OpenFileAccessor();
        try
        {
            var sessions = DysonTempDb.Sessions(accessor);
            var id = await CreateSessionAsync(sessions);
            var before = (await sessions.GetFullSessionAsync(id)).Value.Session.LastActivityUtc;

            AssertOk(await sessions.SetHudManualAsync(id, true));

            Assert.Equal(before, (await sessions.GetFullSessionAsync(id)).Value.Session.LastActivityUtc);
        }
        finally
        {
            DeleteTemp(path);
        }
    }

    [Fact]
    public async Task Migration_on_an_existing_database_leaves_old_sessions_in_auto()
    {
        var (accessor, path) = DysonTempDb.OpenFileAccessor();
        try
        {
            var builder = new DbContextOptionsBuilder<DysonDbContext>();
            DysonSqliteConfigurator.Configure(builder, path);
            var sessionId = Guid.NewGuid();
            await using (var db = new DysonDbContext(builder.Options))
            {
                // Back to the schema before AddSessionHudManual, add a row there, then upgrade again.
                await db.Database.GetService<IMigrator>().MigrateAsync("20261213031422_AddMetaSubagentReports");
                await DysonTempDb.InsertOldSessionRowAsync(db, sessionId);
                await db.Database.MigrateAsync();
            }

            var sessions = DysonTempDb.Sessions(accessor);
            Assert.False((await sessions.GetHudManualAsync(sessionId)).Value);
            AssertOk(await sessions.SetHudManualAsync(sessionId, true));
            Assert.True((await sessions.GetHudManualAsync(sessionId)).Value);
        }
        finally
        {
            DeleteTemp(path);
        }
    }

    private static async Task<Guid> CreateSessionAsync(
        IDysonSessionRepository sessions,
        string agentMode = DysonAgentModes.MetaAgent)
    {
        var created = await sessions.CreateSessionAsync(new DysonSessionCreateRequest
        {
            RuntimeId = 1,
            AgentMode = agentMode,
            SystemPromptSnapshot = "root",
            Title = "hud",
        });
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        return created.Value;
    }

    private static void DeleteTemp(string path)
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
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
