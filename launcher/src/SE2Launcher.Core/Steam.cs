namespace SE2Launcher.Core;

public sealed record AppManifest(string Library, string InstallDir, string? BuildId)
{
    public string Path => System.IO.Path.Combine(Library, "steamapps", "common", InstallDir);
}

/// <summary>Where Steam and its games are, read from Steam's own files.</summary>
public sealed class Steam
{
    public const int Se2AppId = 1133870;

    public Steam(string root) => Root = root;

    public string Root { get; }

    public string Exe => System.IO.Path.Combine(Root, "steam.exe");

    public static Steam? Find(IMachine m)
    {
        string? root = m.RegistryString(@"HKCU\Software\Valve\Steam", "SteamPath")
                       ?? m.RegistryString(@"HKLM\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath");
        if (string.IsNullOrWhiteSpace(root))
            return null;
        root = System.IO.Path.GetFullPath(root.Replace('/', '\\'));
        return Directory.Exists(root) ? new Steam(root) : null;
    }

    public IReadOnlyList<string> Libraries()
    {
        var libs = new List<string> { Root };
        var doc = Vdf.TryLoad(System.IO.Path.Combine(Root, "steamapps", "libraryfolders.vdf"));
        foreach (var (_, v) in doc?.Node("libraryfolders")?.Items ?? [])
        {
            if (v is VdfNode lib && lib.Str("path") is { Length: > 0 } p)
            {
                string full = System.IO.Path.GetFullPath(p);
                if (!libs.Contains(full, StringComparer.OrdinalIgnoreCase))
                    libs.Add(full);
            }
        }
        return libs;
    }

    public AppManifest? FindApp(int appId)
    {
        foreach (string lib in Libraries())
        {
            var acf = ReadManifest(lib, appId);
            if (acf is not null)
                return acf;
        }
        return null;
    }

    public static AppManifest? ReadManifest(string library, int appId)
    {
        var doc = Vdf.TryLoad(System.IO.Path.Combine(library, "steamapps", $"appmanifest_{appId}.acf"));
        var state = doc?.Node("AppState");
        string? dir = state?.Str("installdir");
        return dir is null ? null : new AppManifest(library, dir, state!.Str("buildid"));
    }

    /// <summary>The launch options set in Steam (game Properties), from the most recently used account.</summary>
    public string? LaunchOptions(int appId)
    {
        string userdata = System.IO.Path.Combine(Root, "userdata");
        if (!Directory.Exists(userdata))
            return null;
        var configs = Directory.EnumerateDirectories(userdata)
            .Select(d => new FileInfo(System.IO.Path.Combine(d, "config", "localconfig.vdf")))
            .Where(f => f.Exists)
            .OrderByDescending(f => f.LastWriteTimeUtc);
        foreach (var f in configs)
        {
            var doc = Vdf.TryLoad(f.FullName);
            var app = doc?.Path("UserLocalConfigStore", "Software", "Valve", "Steam", "apps", appId.ToString());
            if (doc is not null)
                return app?.Str("LaunchOptions");
        }
        return null;
    }
}
