using System.Reflection;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;

namespace Harness.UI.Remote;

/// <summary>
/// <see cref="ControllerFeatureProvider"/> that accepts a controller only when its namespace equals
/// <c>controllerNamespace</c> exactly (not a prefix). Two web apps in this process share the Harness.UI
/// assembly; this keeps loopback-UI controllers (<c>Harness.UI.Remote.Controllers.UiHost</c>) off the LAN
/// app and remote controllers (<c>Harness.UI.Remote.Controllers</c>) off the UI app.
/// </summary>
public sealed class DysonControllerNamespaceFilter : ControllerFeatureProvider
{
    private readonly string _controllerNamespace;

    public DysonControllerNamespaceFilter(string controllerNamespace)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(controllerNamespace);
        _controllerNamespace = controllerNamespace;
    }

    public string ControllerNamespace => _controllerNamespace;

    protected override bool IsController(TypeInfo typeInfo) =>
        base.IsController(typeInfo)
        && string.Equals(typeInfo.Namespace, _controllerNamespace, StringComparison.Ordinal);

    /// <summary>
    /// Replaces the default <see cref="ControllerFeatureProvider"/> (which maps every controller in the
    /// assembly) with a filter for <paramref name="controllerNamespace"/>, and makes sure the Harness.UI
    /// assembly is an application part (the entry assembly differs per desktop shell).
    /// </summary>
    public static void Apply(ApplicationPartManager manager, string controllerNamespace)
    {
        ArgumentNullException.ThrowIfNull(manager);

        foreach (var existing in manager.FeatureProviders.OfType<ControllerFeatureProvider>().ToList())
            manager.FeatureProviders.Remove(existing);

        var assembly = typeof(DysonControllerNamespaceFilter).Assembly;
        if (!manager.ApplicationParts.OfType<AssemblyPart>().Any(p => p.Assembly == assembly))
            manager.ApplicationParts.Add(new AssemblyPart(assembly));

        manager.FeatureProviders.Add(new DysonControllerNamespaceFilter(controllerNamespace));
    }
}
