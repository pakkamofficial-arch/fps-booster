using APZZ.Core.Interfaces;

namespace APZZ.Infrastructure.Services;

public sealed class AppPathProvider : IAppPathProvider
{
    public AppPathProvider(string? rootOverride = null)
    {
        AppDataDirectory = string.IsNullOrWhiteSpace(rootOverride)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "APZZUltimate")
            : rootOverride;

        DatabasePath = Path.Combine(AppDataDirectory, "apzz-state.json");
        LogsDirectory = Path.Combine(AppDataDirectory, "Logs");
        BackupsDirectory = Path.Combine(AppDataDirectory, "Backups");
        ExportsDirectory = Path.Combine(AppDataDirectory, "Exports");

        Directory.CreateDirectory(AppDataDirectory);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(BackupsDirectory);
        Directory.CreateDirectory(ExportsDirectory);
        SecurityAclHelper.RestrictDirectoryToCurrentUser(AppDataDirectory);
    }

    public string AppDataDirectory { get; }
    public string DatabasePath { get; }
    public string LogsDirectory { get; }
    public string BackupsDirectory { get; }
    public string ExportsDirectory { get; }
}
