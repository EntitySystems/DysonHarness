using Harness.UI.Components.Meta;

namespace Harness.Tests;

public class MetaChatItemsCommentKeyTests
{
    [Fact]
    public void TryParseCommentKey_maps_user_comment_and_agent_keys_and_rejects_others()
    {
        var id = Guid.NewGuid();

        Assert.True(MetaChatItems.TryParseCommentKey($"u:{id:D}", out var t, out var agent));
        Assert.Equal(id, t);
        Assert.False(agent);

        Assert.True(MetaChatItems.TryParseCommentKey($"c:{id:D}:3", out t, out agent));
        Assert.Equal(id, t);
        Assert.False(agent);

        Assert.True(MetaChatItems.TryParseCommentKey($"a:{id:D}", out t, out agent));
        Assert.Equal(id, t);
        Assert.True(agent);

        foreach (var bad in new[] { $"q:{id:D}", $"c:{id:D}", $"c:{id:D}:x", $"u:{id:N}", "u:nope", "x", "", "a:" })
            Assert.False(MetaChatItems.TryParseCommentKey(bad, out _, out _));
        Assert.False(MetaChatItems.TryParseCommentKey(null, out _, out _));
    }
}
