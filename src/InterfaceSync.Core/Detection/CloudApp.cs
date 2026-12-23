using InterfaceSync.Core.Abstractions;

namespace InterfaceSync.Core.Detection;

/// <summary>
/// The cloud provider's own program. Its folder usually stays on the disk when the program is closed, so files copied
/// there look synced but go nowhere until it runs again.
/// </summary>
public static class CloudApp
{
    /// <summary>iCloud for Windows comes from the Microsoft Store: it's started by its app id, not by a path.</summary>
    internal const string ICloudStoreApp = @"shell:AppsFolder\AppleInc.iCloud_nzyj5cx40ttqa!iCloud";
    private const string ICloudPackageFolder = @"Packages\AppleInc.iCloud_nzyj5cx40ttqa";

    /// <summary>Whether the provider has a program of its own here. On a Mac, iCloud Drive is part of the system.</summary>
    public static bool Exists(CloudProvider provider, HostOs os) => provider != CloudProvider.ICloudDrive || os == HostOs.Windows;

    /// <summary>
    /// What to start when the installed program is not running; null when it runs, or when that can't be told (not
    /// found in its usual place, or no program of its own).
    /// </summary>
    public static string? InstalledButClosed(IFileSystem fs, IProcessList processes, IUserEnvironment env, CloudProvider provider)
    {
        bool mac = env.Os == HostOs.MacOS;
        if (!Exists(provider, env.Os)) return null;
        string[] names = provider switch
        {
            CloudProvider.OneDrive => ["OneDrive"],
            CloudProvider.Dropbox => ["Dropbox"],
            CloudProvider.ICloudDrive => ["iCloudDrive", "iCloudHome"],
            _ => [mac ? "Google Drive" : "GoogleDriveFS"],
        };
        if (processes.GetProcesses(names).Any(p => names.Contains(p.Name, StringComparer.OrdinalIgnoreCase))) return null;
        try
        {
            if (provider == CloudProvider.ICloudDrive)
                return fs.DirectoryExists(PathUtil.Join(env.LocalAppData, ICloudPackageFolder)) ? ICloudStoreApp : null;
            return mac ? MacApp(fs, names[0]) : WindowsApp(fs, env, provider, names[0] + ".exe");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// What to start the program with so that it starts quietly, as at sign-in: the options in its own start-at-sign-in
    /// entry when there is one, else the ones known for it. Empty on a Mac, where "open" does this.
    /// </summary>
    public static string QuietArguments(IRegistry registry, IUserEnvironment env, string program)
    {
        if (env.Os == HostOs.MacOS) return "";
        const string run = @"Software\Microsoft\Windows\CurrentVersion\Run", run32 = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
        var exe = PathUtil.Name(program);
        foreach (var (hive, key) in new[] { (RegistryHive.CurrentUser, run), (RegistryHive.LocalMachine, run), (RegistryHive.LocalMachine, run32) })
            foreach (var name in registry.GetValueNames(hive, key))
            {
                var command = registry.GetString(hive, key, name) ?? "";
                int at = command.IndexOf("\\" + exe, StringComparison.OrdinalIgnoreCase);
                if (at >= 0) return command[(at + 1 + exe.Length)..].TrimStart('"').Trim();
            }
        return exe.Equals("OneDrive.exe", StringComparison.OrdinalIgnoreCase) ? "/background"
            : exe.Equals("Dropbox.exe", StringComparison.OrdinalIgnoreCase) ? "/systemstartup"
            : "";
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
