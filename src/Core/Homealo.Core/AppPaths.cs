namespace Homealo.Core;

public sealed class AppPaths
{
    public string AppRoot { get; }
    public string DataDirectory { get; }
    public string BuiltinCarsPath { get; }
    public string CustomCarsPath { get; }
    public string DriversPath { get; }
    public string SettingsPath { get; }
    public string ManagedRoutesPath { get; }
    public string DatabasePath { get; }
    public string RecordingsDirectory { get; }
    public string VideoThumbnailsDirectory { get; }

    public AppPaths(string? explicitRoot = null, string? explicitDataDir = null)
    {
        AppRoot = ResolveAppRoot(explicitRoot);
        DataDirectory = !string.IsNullOrWhiteSpace(explicitDataDir)
            ? Path.GetFullPath(explicitDataDir)
            : ResolveWritableDataDirectory(AppRoot);

        BuiltinCarsPath = ResolveBuiltinCarsPath(AppRoot, DataDirectory);
        CustomCarsPath = Path.Combine(DataDirectory, "custom-cars.json");
        DriversPath = Path.Combine(DataDirectory, "drivers.json");
        SettingsPath = Path.Combine(DataDirectory, "settings.json");
        ManagedRoutesPath = Path.Combine(DataDirectory, "managed-routes.json");
        DatabasePath = Path.Combine(DataDirectory, "homealo.db");
        RecordingsDirectory = Path.Combine(DataDirectory, "recordings");
        VideoThumbnailsDirectory = Path.Combine(DataDirectory, "video-thumbs");
    }

    public static string ResolveAppRoot(string? explicitRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoot) && Directory.Exists(explicitRoot))
            return Path.GetFullPath(explicitRoot);

        string cwd = Directory.GetCurrentDirectory();
        if (LooksLikeWorkspaceRoot(cwd))
            return cwd;

        string baseDir = AppContext.BaseDirectory;
        if (LooksLikeWorkspaceRoot(baseDir))
            return Path.GetFullPath(baseDir);

        foreach (string start in new[] { cwd, baseDir })
        {
            DirectoryInfo? dir = new(start);
            for (int depth = 0; depth < 7 && dir is not null; depth++, dir = dir.Parent)
            {
                if (LooksLikeWorkspaceRoot(dir.FullName))
                    return dir.FullName;
            }
        }

        return baseDir;
    }

    private static bool LooksLikeWorkspaceRoot(string dir) =>
        File.Exists(Path.Combine(dir, "data", "cars.json")) ||
        File.Exists(Path.Combine(dir, "Homealo.slnx"));

    private static string ResolveWritableDataDirectory(string appRoot)
    {
        string localData = Path.Combine(appRoot, "data");
        if (Directory.Exists(localData))
            return localData;

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
            return Path.Combine(appData, "Homealo");

        return localData;
    }

    private static string ResolveBuiltinCarsPath(string appRoot, string dataDir)
    {
        string inRoot = Path.Combine(appRoot, "data", "cars.json");
        if (File.Exists(inRoot))
            return inRoot;

        string inBase = Path.Combine(AppContext.BaseDirectory, "data", "cars.json");
        if (File.Exists(inBase))
            return inBase;

        return Path.Combine(dataDir, "cars.json");
    }
}
