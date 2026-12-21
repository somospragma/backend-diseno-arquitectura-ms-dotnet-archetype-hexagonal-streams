namespace Pragma.Accounts.Tests.Support;

/// <summary>Locates files of the repository (docs, contracts, appsettings) from the test output directory.</summary>
internal static class RepoPaths
{
    private static readonly Lazy<string> RootPath = new(FindRoot);

    public static string Root => RootPath.Value;

    /// <summary>True when the run must regenerate the committed contracts (UPDATE_CONTRACTS=1).</summary>
    public static bool UpdateContracts => Environment.GetEnvironmentVariable("UPDATE_CONTRACTS") == "1";

    public static string Combine(params string[] parts) => Path.Combine([Root, .. parts]);

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Pragma.Accounts.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root (Pragma.Accounts.slnx) not found");
    }
}
