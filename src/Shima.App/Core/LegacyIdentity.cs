using System.IO;

namespace Shima.Core;

/// <summary>Only for discovering pre-rename data and coordinating with a running older build.</summary>
internal static class LegacyIdentity
{
    internal const string Name = "IslandX";
    private const string Marker = ".profile-migrated-v1";

    public static void ImportProfile()
    {
        if (AppConfig.BlockDefaultPathWritesForTests) return;
        TryImport(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), local: false);
        TryImport(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), local: true);
    }

    private static void TryImport(string parent, bool local)
    {
        try
        {
            Import(parent, local);
        }
        catch (Exception ex)
        {
            Diag.Log($"[legacy-import] {(local ? "local" : "roaming")} skipped: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // Called after the process lock is held and before loading any stores.
    // Leave the previous profile available for rollback. The completion marker
    // prevents a subsequent clear-history operation from reimporting old data.
    internal static void Import(string parent, bool local)
    {
        if (string.IsNullOrWhiteSpace(parent) || !Path.IsPathFullyQualified(parent)) return;
        string source = Path.Combine(parent, Name);
        string destination = Path.Combine(parent, "Shima");
        if (!Directory.Exists(source) || IsLink(source)) return;
        if (IsReparsePoint(destination))
            throw new IOException("Cannot import a profile through a directory link.");
        string marker = Path.Combine(destination, Marker);
        if (Path.Exists(marker) || IsReparsePoint(marker)) return;
        Directory.CreateDirectory(destination);
        if (IsLink(destination))
            throw new IOException("Cannot import a profile through a directory link.");
        if (local)
        {
            string history = RecentMediaStore.DataFileName;
            string sourceHistory = Path.Combine(source, history);
            string targetHistory = Path.Combine(destination, history);
            if (!Path.Exists(targetHistory) && !IsReparsePoint(targetHistory)
                && File.Exists(sourceHistory) && !IsLink(sourceHistory))
            {
                string oldArt = Path.Combine(source, RecentMediaStore.ArtworkFolderName);
                if (Directory.Exists(oldArt) && !IsLink(oldArt))
                {
                    string art = Path.Combine(destination, RecentMediaStore.ArtworkFolderName);
                    if (IsReparsePoint(art)) throw new IOException("Cannot import linked artwork.");
                    Directory.CreateDirectory(art);
                    if (IsLink(art)) throw new IOException("Cannot import linked artwork.");
                    foreach (var path in Directory.EnumerateFiles(oldArt))
                    {
                        if (Path.GetExtension(path).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg")) continue;
                        CopyMissing(path, Path.Combine(art, Path.GetFileName(path)));
                    }
                }
                CopyMissing(sourceHistory, targetHistory);
            }
        }
        else
        {
            // An existing Shima config.json marks an already-initialized profile:
            // never overwrite it or mix stale legacy shelf/alert state into it.
            string existingConfig = Path.Combine(destination, "config.json");
            if (!Path.Exists(existingConfig) && !IsReparsePoint(existingConfig))
            {
                foreach (string item in new[] { "config.json", "shelf.json", "weather_alerts.json", "airpods_icons.json", "update-failure.json" })
                    CopyMissing(Path.Combine(source, item), Path.Combine(destination, item));
            }
        }
        if (!Path.Exists(marker) && !IsReparsePoint(marker))
        {
            using var done = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static void CopyMissing(string source, string target)
    {
        if (Path.Exists(target) || IsReparsePoint(target) || !File.Exists(source) || IsLink(source)) return;
        string temp = target + ".import-" + Guid.NewGuid().ToString("N");
        try
        {
            File.Copy(source, temp, overwrite: false);
            File.Move(temp, target, overwrite: false);
        }
        finally
        {
            try
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            catch { }
        }
    }
}
