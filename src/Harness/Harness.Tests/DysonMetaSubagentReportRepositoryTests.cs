using DysonHarness;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Harness.Tests;

/// <summary>
/// <c>meta_subagent_reports</c> through real migrations: cap/trim, session + subject scoping, unknown ids,
/// unbounded bodies, cascade on session delete, and the migration applying on an existing database.
/// </summary>
public class DysonMetaSubagentReportRepositoryTests
{
    [Fact]
    public async Task Add_TrimsToFifty_KeepsNewestFirst()
    {
        var (accessor, path) = DysonTempDb.OpenFileAccessor();
        try
        {
            var reports = DysonTempDb.SubagentReports(accessor);
            var session = await CreateSessionAsync(accessor, "root");

            var ids = new List<long>();
            for (var i = 1; i <= 55; i++)
            {
                var added = await reports.AddAsync(session, $"t{i}", $"body {i}");
                Assert.True(added.IsSuccess, added.IsError ? added.Error : null);
                ids.Add(added.Value);
            }

            var listed = await reports.ListAsync(session);
            Assert.True(listed.IsSuccess, listed.IsError ? listed.Error : null);
            Assert.Equal(IDysonMetaSubagentReportRepository.MaxReportsPerSession, listed.Value.Count);
            Assert.Equal(ids.Skip(5).Reverse().ToArray(), listed.Value.Select(r => r.Id).ToArray());
            Assert.Equal("t55", listed.Value[0].Title);
            Assert.All(listed.Value, r => Assert.Null(r.Report));
            Assert.Equal(DateTimeKind.Utc, listed.Value[0].CreatedUtc.Kind);
            foreach (var gone in ids.Take(5))
                Assert.True((await reports.GetAsync(gone, session)).IsError);
        }
        finally
        {
            DeleteTemp(path);
        }
    }

    [Fact]
    public async Task Trim_IsPerSession()
    {
        var (accessor, path) = DysonTempDb.OpenFileAccessor();
        try
        {
            var reports = DysonTempDb.SubagentReports(accessor);
            var a = await CreateSessionAsync(accessor, "A");
            var b = await CreateSessionAsync(accessor, "B");

            await reports.AddAsync(b, "keep", "b");
            for (var i = 0; i < 52; i++)
                await reports.AddAsync(a, $"a{i}", "a");

            Assert.Single((await reports.ListAsync(b)).Value);
            Assert.Equal(50, (await reports.ListAsync(a)).Value.Count);
        }
        finally
        {
            DeleteTemp(path);
        }
    }

    [Fact]
    public async Task List_Get_Delete_ScopedToSessionAndSubject()
    {
        var (accessor, path) = DysonTempDb.OpenFileAccessor();
        try
        {
            var subject = DysonTempDb.Subject();
            var reports = DysonTempDb.SubagentReports(accessor, subject);
            var a = await CreateSessionAsync(accessor, "A", subject);
            var b = await CreateSessionAsync(accessor, "B", subject);
            var id = (await reports.AddAsync(a, "mine", "secret")).Value;

            Assert.Empty((await reports.ListAsync(b)).Value);
            var foreignGet = await reports.GetAsync(id, b);
            Assert.True(foreignGet.IsError);
            Assert.Equal($"Subagent report '{id}' not found.", foreignGet.Error);
            var foreignDelete = await reports.DeleteAsync(id, b);
            Assert.True(foreignDelete.IsError);
            Assert.True((await reports.GetAsync(id, a)).IsSuccess);

            var otherSubject = DysonTempDb.SubagentReports(accessor, DysonTempDb.Subject("someone-else"));
            var listed = await otherSubject.ListAsync(a);
            Assert.True(listed.IsError);
            Assert.Equal($"Session '{a}' not found.", listed.Error);
            Assert.True((await otherSubject.GetAsync(id, a)).IsError);
            Assert.True((await otherSubject.DeleteAsync(id, a)).IsError);
            Assert.True((await otherSubject.AddAsync(a, "x", "y")).IsError);
            Assert.Equal("secret", (await reports.GetAsync(id, a)).Value.Report);
        }
        finally
        {
            DeleteTemp(path);
        }
    }

    [Fact]
    public async Task Get_And_Delete_UnknownOrInvalidId_ReturnErrors()
    {
        var (accessor, path) = DysonTempDb.OpenFileAccessor();
        try
        {
            var reports = DysonTempDb.SubagentReports(accessor);
            var session = await CreateSessionAsync(accessor, "root");

            var get = await reports.GetAsync(12345, session);
            Assert.True(get.IsError);
            Assert.Equal("Subagent report '12345' not found.", get.Error);
            var del = await reports.DeleteAsync(12345, session);
            Assert.True(del.IsError);
            Assert.Equal("Subagent report '12345' not found.", del.Error);

            Assert.Equal("Subagent report id must be a positive integer.", (await reports.GetAsync(0, session)).Error);
            Assert.Equal("Subagent report id must be a positive integer.", (await reports.DeleteAsync(-1, session)).Error);
            Assert.Equal("Session id is required.", (await reports.AddAsync(Guid.Empty, "t", "r")).Error);
            Assert.Equal("Report is required.", (await reports.AddAsync(session, "t", null!)).Error);
            Assert.True((await reports.AddAsync(Guid.NewGuid(), "t", "r")).IsError);
        }
        finally
        {
            DeleteTemp(path);
        }
    }

    [Fact]
    public async Task Add_BlankTitle_BecomesUntitled_And_LongTitleClipped()
    {
        var (accessor, path) = DysonTempDb.OpenFileAccessor();
        try
        {
            var reports = DysonTempDb.SubagentReports(accessor);
            var session = await CreateSessionAsync(accessor, "root");

            var blank = (await reports.AddAsync(session, "   ", "")).Value;
            var long1 = (await reports.AddAsync(session, new string('t', 500), "x")).Value;

            var first = (await reports.GetAsync(blank, session)).Value;
            Assert.Equal("(untitled)", first.Title);
            Assert.Equal("", first.Report);
            Assert.Equal(200, (await reports.GetAsync(long1, session)).Value.Title.Length);
        }
        finally
        {
            DeleteTemp(path);
        }
    }

    [Fact]
    public async Task Add_LargeReport_RoundTrips()
    {
        var (accessor, path) = DysonTempDb.OpenFileAccessor();
        try
        {
            var reports = DysonTempDb.SubagentReports(accessor);
            var session = await CreateSessionAsync(accessor, "root");
            var body = new string('x', 999_999) + "Z";

            var id = (await reports.AddAsync(session, "big", body)).Value;

            var got = await reports.GetAsync(id, session);
            Assert.True(got.IsSuccess, got.IsError ? got.Error : null);
            Assert.Equal(1_000_000, got.Value.Report!.Length);
            Assert.Equal(body, got.Value.Report);
        }
        finally
        {
            DeleteTemp(path);
        }
    }

    [Fact]
    public async Task Delete_RemovesRow_And_IdsAreNeverReused()
    {
        var (accessor, path) = DysonTempDb.OpenFileAccessor();
        try
        {
            var reports = DysonTempDb.SubagentReports(accessor);
            var session = await CreateSessionAsync(accessor, "root");
            var first = (await reports.AddAsync(session, "one", "1")).Value;

            Assert.True((await reports.DeleteAsync(first, session)).IsSuccess);
            var second = (await reports.AddAsync(session, "two", "2")).Value;

            Assert.True(second > first);
            Assert.True((await reports.GetAsync(first, session)).IsError);
        }
        finally
        {
            DeleteTemp(path);
        }
    }

    [Fact]
    public async Task DeleteSession_CascadesReports()
    {
        var (accessor, path) = DysonTempDb.OpenFileAccessor();
        try
        {
            var reports = DysonTempDb.SubagentReports(accessor);
            var session = await CreateSessionAsync(accessor, "root");
            await reports.AddAsync(session, "t", "r");
            Assert.Equal(1, await CountRowsAsync(accessor));

            await accessor.RunAsync((db, ct) => db.Sessions.Where(s => s.Id == session).ExecuteDeleteAsync(ct));

            Assert.Equal(0, await CountRowsAsync(accessor));
        }
        finally
        {
            DeleteTemp(path);
        }
    }

    [Fact]
    public async Task Migration_AppliesOnExistingDatabase_KeepingRows()
    {
        var path = Path.Combine(Path.GetTempPath(), $"dyson-test-{Guid.NewGuid():N}.db");
        try
        {
            var builder = new DbContextOptionsBuilder<DysonDbContext>();
            DysonSqliteConfigurator.Configure(builder, path);
            var options = builder.Options;
            var sessionId = Guid.NewGuid();

            await using (var old = new DysonDbContext(options))
            {
                old.Database.GetService<IMigrator>().Migrate("20261211112454_AddComposerDrafts");
                var tables = await old.Database
                    .SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type = 'table' AND name = 'meta_subagent_reports'")
                    .ToListAsync();
                Assert.Empty(tables);

                var now = DateTime.UtcNow;
                old.Sessions.Add(new DysonSessionEntity
                {
                    Id = sessionId,
                    SubjectId = DysonSubjects.Local,
                    RuntimeId = 1,
                    AgentMode = DysonAgentModes.MetaAgent,
                    SystemPromptSnapshot = "old",
                    CreatedUtc = now,
                    UpdatedUtc = now,
                    LastActivityUtc = now,
                });
                await old.SaveChangesAsync();
            }

            await using (var upgraded = new DysonDbContext(options))
            {
                await upgraded.Database.MigrateAsync();
                Assert.True(await upgraded.Sessions.AnyAsync(s => s.Id == sessionId));
            }

            var accessor = new DysonDbAccessor(new SingleOptionsFactory(options), path);
            var added = await DysonTempDb.SubagentReports(accessor).AddAsync(sessionId, "t", "r");
            Assert.True(added.IsSuccess, added.IsError ? added.Error : null);
        }
        finally
        {
            DeleteTemp(path);
        }
    }

    private static Task<int> CountRowsAsync(DysonDbAccessor accessor) =>
        accessor.RunAsync((db, ct) => db.MetaSubagentReports.CountAsync(ct));

    private static async Task<Guid> CreateSessionAsync(
        DysonDbAccessor accessor,
        string title,
        IDysonSubjectContext? subject = null)
    {
        var created = await DysonTempDb.Sessions(accessor, subject).CreateSessionAsync(new DysonSessionCreateRequest
        {
            RuntimeId = 1,
            AgentMode = DysonAgentModes.MetaAgent,
            SystemPromptSnapshot = "test",
            Title = title,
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

    private sealed class SingleOptionsFactory(DbContextOptions<DysonDbContext> options)
        : IDbContextFactory<DysonDbContext>
    {
        public DysonDbContext CreateDbContext() => new(options);
    }
}
