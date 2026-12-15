using System.Runtime.Versioning;
using Velopack.Locators;

namespace FitOSC.Services;

/// <summary>
/// Gives each AppImage file its own downloads folder. Velopack shares one between them all, so a newly downloaded
/// Stable AppImage would start by installing an update that a Dev one had left behind.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class AppImageLocator() : LinuxVelopackLocator(null, null)
{
    public override string? PackagesDir => CreateSubDirIfDoesNotExist(base.PackagesDir, Path.GetFileName(RootAppDir));
}
