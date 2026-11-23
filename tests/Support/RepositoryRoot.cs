namespace AriadnevFeed.Tests.Support;

internal static class RepositoryRoot
{
    public static string Find()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "AriadnevFeed.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("The solution root could not be located.");
    }
}
