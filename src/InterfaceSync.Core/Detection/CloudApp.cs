using InterfaceSync.Core.Abstractions;

namespace InterfaceSync.Core.Detection;

/// <summary>
/// The cloud provider's own program. Its folder usually stays on the disk when the program is closed, so files copied
/// there look synced but go nowhere until it runs again.
/// </summary>
public static class CloudApp
{
    /// <summary>
    /// The installed program's path when it is not running; null when it runs, or when that can't be told: not found
    /// in its usual place, or iCloud, which is part of macOS and has no single program on Windows.
    /// </summary>
    public static string? InstalledButClosed(IFileSystem fs, IProcessList processes, IUserEnvironment env, CloudProvider provider)
    {
        bool mac = env.Os == HostOs.MacOS;
        var name = provider switch
        {
            CloudProvider.GoogleDrive => mac ? "Google Drive" : "GoogleDriveFS",
            CloudProvider.OneDrive => "OneDrive",
            CloudProvider.Dropbox => "Dropbox",
            _ => null,
        };
        if (name == null || processes.GetProcesses(name).Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) return null;
        try { return mac ? MacApp(fs, name) : WindowsApp(fs, env, provider, name + ".exe"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? MacApp(IFileSystem fs, string name)
    {
        var app = $"/Applications/{name}.app";
        return fs.DirectoryExists(app) ? app : null;
    }

    private static string? WindowsApp(IFileSystem fs, IUserEnvironment env, CloudProvider provider, string exe)
    {
        var programs = new[] { env.Variable("ProgramW6432"), env.Variable("ProgramFiles"), env.Variable("ProgramFiles(x86)") }
            .OfType<string>().Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        IEnumerable<string> candidates = provider switch
        {
            // One folder per version ("...\Drive File Stream\120.0.1.0\GoogleDriveFS.exe"): the newest first.
            CloudProvider.GoogleDrive => programs.Select(p => PathUtil.Join(p, @"Google\Drive File Stream")).Where(fs.DirectoryExists)
                .SelectMany(fs.EnumerateDirectories)
                .OrderByDescending(d => Version.TryParse(PathUtil.Name(d), out var v) ? v : new Version(0, 0))
                .Select(d => PathUtil.Join(d, exe)),
            CloudProvider.OneDrive => programs.Select(p => PathUtil.Join(p, @"Microsoft OneDrive\" + exe))
                .Prepend(PathUtil.Join(env.LocalAppData, @"Microsoft\OneDrive\" + exe)),
            _ => programs.Select(p => PathUtil.Join(p, @"Dropbox\Client\" + exe)),
        };
        return candidates.FirstOrDefault(fs.FileExists);
    }
}
