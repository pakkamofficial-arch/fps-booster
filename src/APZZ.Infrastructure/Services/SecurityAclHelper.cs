using System.Security.AccessControl;
using System.Security.Principal;

namespace APZZ.Infrastructure.Services;

public static class SecurityAclHelper
{
    public static void RestrictFileToCurrentUser(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return;
        }

        try
        {
            var identity = WindowsIdentity.GetCurrent();
            var userSid = identity.User;
            if (userSid is null) return;

            var fileInfo = new FileInfo(filePath);
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(
                userSid,
                FileSystemRights.FullControl,
                AccessControlType.Allow));
            fileInfo.SetAccessControl(security);
        }
        catch
        {
            // Some virtualized/temp filesystems restrict ACL mutations; fail safely without crashing.
        }
    }

    public static void RestrictDirectoryToCurrentUser(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return;
        }

        try
        {
            var identity = WindowsIdentity.GetCurrent();
            var userSid = identity.User;
            if (userSid is null) return;

            var dirInfo = new DirectoryInfo(directoryPath);
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(
                userSid,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            dirInfo.SetAccessControl(security);
        }
        catch
        {
            // Ignore on restricted/non-NTFS drives.
        }
    }
}
