namespace NetworkOptimizer.Web.Services;

/// <summary>
/// Where ASP.NET Data Protection keeps its key ring, which signs sign-in cookies. Program.cs persists the ring
/// here and backups read and restore it here: on Windows it is not in the data folder.
/// </summary>
public static class DataProtectionKeyRing
{
    /// <summary>The ring's folder: <c>/app/data/keys</c> in Docker, else LocalApplicationData.</summary>
    public static string Path
    {
        get
        {
            var isDocker = string.Equals(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), "true", StringComparison.OrdinalIgnoreCase);
            return isDocker
                ? "/app/data/keys"
                : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetworkOptimizer", "keys");
        }
    }
}
