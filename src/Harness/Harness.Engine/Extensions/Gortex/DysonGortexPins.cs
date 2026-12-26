using System.Runtime.InteropServices;

namespace DysonHarness;

/// <summary>
/// Pinned Gortex release (plan 558 §1). Bumping = a reviewed edit of <see cref="Version"/> and every row,
/// copied from the release <c>checksums.txt</c> and cross-checked against the GitHub API <c>digest</c>.
/// </summary>
public static class DysonGortexPins
{
    public const string Version = "v0.64.14";
    public const string BaseUrl = "https://github.com/zzet/gortex/releases/download/" + Version + "/";

    public static IReadOnlyList<DysonExtensionAssetPin> Assets { get; } =
    [
        new("win-x64", "gortex_windows_amd64.zip",
            "672a1603d33d60ce7d11eba975b94721e4d81af1c3f73510a08c00d0c682c037", 63_527_575, "gortex.exe",
            DysonExtensionPlatformSupport.Supported),
        new("osx-arm64", "gortex_darwin_arm64.tar.gz",
            "748ecf1ed46fc943c0d5216b77ae112d8b9064e5d5fdbb66555ad7da6006a523", 61_686_452, "gortex",
            DysonExtensionPlatformSupport.Supported),
        new("osx-x64", "gortex_darwin_amd64.tar.gz",
            "efdcb4859964580069402bec54de7ae98159762758f5874248ffbf4dfa222e61", 66_015_270, "gortex",
            DysonExtensionPlatformSupport.Supported),
        // D4: Linux is not a shipped desktop target yet; rows exist so enabling it is a flag flip.
        new("linux-x64", "gortex_linux_amd64.tar.gz",
            "b7afa946a6411108de6edcc61a614b93078d8aa1a891c6582d90a69b4e391ff9", 64_980_937, "gortex",
            DysonExtensionPlatformSupport.Unsupported),
        new("linux-arm64", "gortex_linux_arm64.tar.gz",
            "a107140a50ef0e82834bca8764dc1edb61c00e8febfe884110846c12d60afdd4", 60_907_109, "gortex",
            DysonExtensionPlatformSupport.Unsupported),
    ];

    /// <summary>Win ARM64 runs the amd64 build under emulation (D5).</summary>
    public static DysonExtensionAssetResolution Resolve(OSPlatform os, Architecture arch) =>
        DysonExtensionInstaller.ResolveAsset(Assets, os, arch);

    public static DysonExtensionAssetResolution ResolveCurrent() =>
        Resolve(DysonExtensionInstaller.CurrentOs(), RuntimeInformation.OSArchitecture);
}
