using System.Text.Json.Nodes;
using Velopack.Locators;

namespace FitOSC.Services.OpenVR;

/// <summary>The folder SteamVR reads FitOSC's app manifest, action manifest and default bindings from.</summary>
internal static class SteamVRManifestFolder
{
    public const string AppManifest = "fitosc.vrmanifest";

    /// <summary>
    /// Returns a folder that SteamVR can still find after FitOSC closes. An AppImage runs from a different temporary
    /// folder each time, so its files are copied to the user's data folder, with SteamVR launching the AppImage itself.
    /// </summary>
    public static string Prepare()
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "SteamVR");

        // On Linux, Velopack's root is the AppImage, or null when FitOSC isn't running from one.
        if (!OperatingSystem.IsLinux() || VelopackLocator.Current.RootAppDir is not { } appImage)
            return bundled;

        var installed = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create),
            "FitOSC", "SteamVR");
        Directory.CreateDirectory(installed);
        foreach (var file in Directory.EnumerateFiles(bundled))
            File.Copy(file, Path.Combine(installed, Path.GetFileName(file)), overwrite: true);

        var manifestPath = Path.Combine(installed, AppManifest);
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!;
        var application = manifest["applications"]![0]!;
        application["binary_path_linux"] = appImage;
        application["binary_path_linux_arm"] = appImage;
        File.WriteAllText(manifestPath, manifest.ToJsonString());
        return installed;
    }
}
