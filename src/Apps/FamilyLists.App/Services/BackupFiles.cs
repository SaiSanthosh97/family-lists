namespace FamilyLists.App.Services;

/// <summary>Working copies of backup files in the app's private cache (encrypted; deleted at the next start).</summary>
public static class BackupFiles
{
    private static string Folder => Path.Combine(FileSystem.CacheDirectory, "backup");

    public static string TemporaryPath(string fileName)
    {
        Directory.CreateDirectory(Folder);
        return Path.Combine(Folder, fileName);
    }

    public static void CleanUp()
    {
        try
        {
            if (Directory.Exists(Folder))
            {
                Directory.Delete(Folder, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }
}
