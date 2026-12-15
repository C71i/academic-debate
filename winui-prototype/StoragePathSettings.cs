using System.Text.Json;

namespace AcademicDebate.WinUI;

internal sealed record StorageFolderPaths(string Discussions, string Trash, string Backups);

internal static class StoragePathSettings
{
    private static IEnumerable<string> ConfigPaths => new[]
    {
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AcademicDebateRoom-folders.json"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AcademicDebateRoom-folders.json")
    };

    public static StorageFolderPaths Load(string dataDirectory)
    {
        var defaults = new StorageFolderPaths(
            Path.Combine(dataDirectory, "讨论"),
            Path.Combine(dataDirectory, "回收站"),
            Path.Combine(Path.GetDirectoryName(dataDirectory) ?? dataDirectory, "AcademicDebateRoom-Backups"));
        try
        {
            foreach (var configPath in ConfigPaths.Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc))
            {
                var saved = JsonSerializer.Deserialize<StorageFolderPaths>(File.ReadAllText(configPath));
                if (saved is null) continue;
                string Valid(string? value, string fallback) =>
                    !string.IsNullOrWhiteSpace(value) && Path.IsPathFullyQualified(value)
                        ? Path.GetFullPath(value)
                        : fallback;
                return new(
                    Valid(saved.Discussions, defaults.Discussions),
                    Valid(saved.Trash, defaults.Trash),
                    Valid(saved.Backups, defaults.Backups));
            }
            return defaults;
        }
        catch
        {
            return defaults;
        }
    }

    public static void Save(StorageFolderPaths paths)
    {
        var normalized = new StorageFolderPaths(
            Path.GetFullPath(paths.Discussions),
            Path.GetFullPath(paths.Trash),
            Path.GetFullPath(paths.Backups));
        foreach (var configPath in ConfigPaths)
        {
            try
            {
                var temporary = configPath + ".tmp";
                Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
                File.WriteAllText(temporary, JsonSerializer.Serialize(normalized, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(temporary, configPath, true);
            }
            catch
            {
            }
        }
    }
}
