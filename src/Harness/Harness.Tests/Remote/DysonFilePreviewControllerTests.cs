using System.Reflection;
using Harness.UI.UiHost;
using Harness.UI.Remote;
using Harness.UI.Remote.Controllers.UiHost;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;

namespace Harness.Tests;

public class DysonFilePreviewControllerTests
{
    [Fact]
    public void Known_in_memory_id_returns_file_result_with_range_processing()
    {
        var store = new DysonFilePreviewStore();
        var id = store.Put([1, 2, 3], "application/pdf");

        var result = new FilePreviewController(store).Get(id);

        var file = Assert.IsType<FileContentResult>(result);
        Assert.Equal("application/pdf", file.ContentType);
        Assert.True(file.EnableRangeProcessing);
        Assert.Equal([1, 2, 3], file.FileContents);
    }

    [Fact]
    public void Unknown_id_returns_not_found()
    {
        var result = new FilePreviewController(new DysonFilePreviewStore()).Get("missing");

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public void On_disk_entry_streams_with_range_processing_and_missing_file_is_not_found()
    {
        var store = new DysonFilePreviewStore();
        var path = Path.Combine(Path.GetTempPath(), "dyson-preview-" + Guid.NewGuid().ToString("N") + ".bin");
        File.WriteAllBytes(path, [9, 8, 7]);
        try
        {
            var id = store.PutFile(path, "video/mp4");
            var stream = Assert.IsType<FileStreamResult>(new FilePreviewController(store).Get(id));
            try
            {
                Assert.Equal("video/mp4", stream.ContentType);
                Assert.True(stream.EnableRangeProcessing);
            }
            finally
            {
                stream.FileStream.Dispose();
            }
        }
        finally
        {
            File.Delete(path);
        }

        var missingId = store.PutFile(path, "video/mp4");
        Assert.IsType<NotFoundResult>(new FilePreviewController(store).Get(missingId));
    }

    [Fact]
    public void Namespace_filter_maps_only_the_exact_namespace()
    {
        const string uiHost = "Harness.UI.Remote.Controllers.UiHost";
        var manager = new ApplicationPartManager();
        DysonControllerNamespaceFilter.Apply(manager, uiHost);

        var feature = new ControllerFeature();
        manager.PopulateFeature(feature);

        Assert.Contains(typeof(FilePreviewController).GetTypeInfo(), feature.Controllers);
        Assert.All(feature.Controllers, t => Assert.Equal(uiHost, t.Namespace));

        // The parent namespace (remote LAN controllers) must not pull in the UiHost sub-namespace.
        var remote = new ApplicationPartManager();
        DysonControllerNamespaceFilter.Apply(remote, "Harness.UI.Remote.Controllers");
        var remoteFeature = new ControllerFeature();
        remote.PopulateFeature(remoteFeature);
        Assert.DoesNotContain(typeof(FilePreviewController).GetTypeInfo(), remoteFeature.Controllers);
    }
}
