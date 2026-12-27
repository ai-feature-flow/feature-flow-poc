namespace FeatureFlow.Testing.Support;

/// <summary>What a test's temporary folders need to work on Windows as they do elsewhere.</summary>
public static class TestFolders
{
    /// <summary>
    /// Deletes a folder, if it is there. Git writes its objects read-only, which Windows will not delete as they are; nor will
    /// it delete a file still open, such as a store a stopped host's last request is reading, so that is tried again for 5 s.
    /// </summary>
    public static void Delete(string path)
    {
        for (var tries = 1; Directory.Exists(path); tries++)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(path, recursive: true);
            }
            catch (IOException) when (tries < 50)
            {
                Thread.Sleep(100);
            }
        }
    }

    /// <summary>A path to write in a configuration file: with forward slashes, since a backslash in quoted YAML starts an escape.</summary>
    public static string InYaml(string path) => OperatingSystem.IsWindows() ? path.Replace('\\', '/') : path;
}
