using DysonHarness;

namespace Harness.Tests.Machines;

public class DysonLazyDirectoryTreeTests
{
    private sealed class FakeBrowser : IDysonWorkDirectoryBrowser
    {
        public Dictionary<string, WorkDirectoryListingDto> Listings { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> Errors { get; } = new(StringComparer.Ordinal);
        public List<string> Calls { get; } = [];

        public Task<Result<WorkDirectoryListingDto, string>> ListAsync(Guid workDirectoryId, string relativePath, CancellationToken ct)
        {
            Calls.Add(relativePath);
            if (Errors.TryGetValue(relativePath, out var error))
                return Task.FromResult(Result<WorkDirectoryListingDto, string>.AsError(error));
            return Task.FromResult(Listings.TryGetValue(relativePath, out var listing)
                ? Result<WorkDirectoryListingDto, string>.AsValue(listing)
                : Result<WorkDirectoryListingDto, string>.AsError("file_not_found"));
        }

        public Task<Result<WorkFileDto, string>> ReadAsync(Guid workDirectoryId, string relativePath, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Result<DysonMachineMediaResponse, string>> OpenMediaAsync(
            string mediaToken, string? range, string? ifNoneMatch, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private static WorkDirectoryEntryDto Dir(string path) => new(path.Split('/')[^1], path, true);

    private static WorkDirectoryEntryDto File(string path, long size = 1) => new(path.Split('/')[^1], path, false, size);

    private static WorkDirectoryListingDto Listing(string path, bool truncated = false, params WorkDirectoryEntryDto[] entries) =>
        new(path, path.Length == 0 ? null : "", entries, truncated);

    private static (DysonLazyDirectoryTree Tree, FakeBrowser Browser) Build()
    {
        var browser = new FakeBrowser();
        browser.Listings[""] = Listing("", false, Dir("src"), Dir("docs"), File("readme.md"));
        browser.Listings["src"] = Listing("src", false, Dir("src/app"), File("src/a.cs"));
        browser.Listings["src/app"] = Listing("src/app", false, File("src/app/x.cs"));
        return (new DysonLazyDirectoryTree(browser, Guid.NewGuid()), browser);
    }

    [Fact]
    public async Task Expand_lists_one_folder_keeps_listing_order_and_caches()
    {
        var (tree, browser) = Build();

        Assert.True((await tree.ExpandAsync("")).IsSuccess);
        Assert.True((await tree.ExpandAsync("src")).IsSuccess);

        Assert.Equal(["src", "docs", "readme.md"], tree.Root.Children!.Select(c => c.Name).ToArray());
        Assert.Equal(["app", "a.cs"], tree.Find("src")!.Children!.Select(c => c.Name).ToArray());
        Assert.Null(tree.Find("docs")!.Children);
        Assert.Equal(["", "src"], browser.Calls);

        // A second expand of a loaded folder is served from the cache.
        Assert.True((await tree.ExpandAsync("src")).IsSuccess);
        Assert.Equal(["", "src"], browser.Calls);
    }

    [Fact]
    public async Task Collapse_hides_children_but_keeps_the_cache()
    {
        var (tree, browser) = Build();
        await tree.ExpandAsync("");
        await tree.ExpandAsync("src");

        Assert.True(tree.Collapse("src").IsSuccess);

        var src = tree.Find("src")!;
        Assert.False(src.Expanded);
        Assert.NotNull(src.Children);
        await tree.ExpandAsync("src");
        Assert.True(src.Expanded);
        Assert.Equal(2, browser.Calls.Count);
    }

    [Fact]
    public async Task Truncated_flag_follows_the_listing()
    {
        var (tree, browser) = Build();
        browser.Listings[""] = Listing("", true, Dir("src"));

        await tree.ExpandAsync("");

        Assert.True(tree.Root.Truncated);
        browser.Listings[""] = Listing("", false, Dir("src"));
        await tree.RefreshAsync("");
        Assert.False(tree.Root.Truncated);
    }

    [Fact]
    public async Task Refresh_reloads_keeps_surviving_subtrees_and_forgets_removed_ones()
    {
        var (tree, browser) = Build();
        await tree.ExpandAsync("");
        await tree.ExpandAsync("src");
        await tree.ExpandAsync("src/app");
        var app = tree.Find("src/app");

        browser.Listings["src"] = Listing("src", false, Dir("src/app"), File("src/b.cs"));
        Assert.True((await tree.RefreshAsync("src")).IsSuccess);

        Assert.Equal(["app", "b.cs"], tree.Find("src")!.Children!.Select(c => c.Name).ToArray());
        Assert.Same(app, tree.Find("src/app"));
        Assert.NotNull(tree.Find("src/app")!.Children);
        Assert.Null(tree.Find("src/a.cs"));

        browser.Listings["src"] = Listing("src", false, File("src/b.cs"));
        await tree.RefreshAsync("src");
        Assert.Null(tree.Find("src/app"));
    }

    [Fact]
    public async Task A_failed_load_sets_the_error_on_that_node_only_and_a_retry_clears_it()
    {
        var (tree, browser) = Build();
        await tree.ExpandAsync("");
        browser.Errors["docs"] = "invalid_path";

        var failed = await tree.ExpandAsync("docs");

        Assert.True(failed.IsError);
        var docs = tree.Find("docs")!;
        Assert.Equal("invalid_path", docs.Error);
        Assert.False(docs.Expanded);
        Assert.Null(docs.Children);
        Assert.Null(tree.Root.Error);

        browser.Errors.Clear();
        browser.Listings["docs"] = Listing("docs", false, File("docs/a.md"));
        Assert.True((await tree.ExpandAsync("docs")).IsSuccess);
        Assert.Null(docs.Error);
        Assert.True(docs.Expanded);
    }

    [Fact]
    public async Task A_failed_refresh_keeps_the_previous_children()
    {
        var (tree, browser) = Build();
        await tree.ExpandAsync("");
        browser.Errors[""] = "file_not_found";

        var failed = await tree.RefreshAsync("");

        Assert.True(failed.IsError);
        Assert.Equal("file_not_found", tree.Root.Error);
        Assert.Equal(3, tree.Root.Children!.Count);
    }

    [Fact]
    public async Task Unknown_or_file_paths_are_errors_without_calling_the_browser()
    {
        var (tree, browser) = Build();
        await tree.ExpandAsync("");
        browser.Calls.Clear();

        Assert.True((await tree.ExpandAsync("nope")).IsError);
        Assert.True((await tree.ExpandAsync("readme.md")).IsError);
        Assert.True(tree.Collapse("nope").IsError);
        Assert.True((await tree.RefreshAsync("readme.md")).IsError);
        Assert.Empty(browser.Calls);
    }
}
