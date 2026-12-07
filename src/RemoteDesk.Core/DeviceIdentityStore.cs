using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace RemoteDesk.Core;

public sealed record LocalDeviceIdentity(string DeviceId, string DeviceSecret);

public static class DeviceIdentityStore
{
    private const string IdentityFileEnvironmentVariable = "REMOTEDESK_IDENTITY_FILE";

    public static string GetIdentityPath()
    {
        var configuredPath = Environment.GetEnvironmentVariable(IdentityFileEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            return Path.GetFullPath(configuredPath);
        }

        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localData))
        {
            localData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".local",
                "share");
        }

        return Path.Combine(localData, "SwiftDesk", "device-identity.json");
    }

    public static LocalDeviceIdentity? Load(string? path = null)
    {
        var identityPath = path ?? GetIdentityPath();
        try
        {
            if (!File.Exists(identityPath))
            {
                return null;
            }

            var json = File.ReadAllText(identityPath, Encoding.UTF8);
            var identity = JsonSerializer.Deserialize<LocalDeviceIdentity>(json);
            return IsValid(identity) ? identity : null;
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or JsonException)
        {
            return null;
        }
    }

    public static void Save(LocalDeviceIdentity identity, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (!IsValid(identity))
        {
            throw new ArgumentException("Device identity is incomplete or invalid.", nameof(identity));
        }

        var identityPath = path ?? GetIdentityPath();
        var directory = Path.GetDirectoryName(identityPath)
            ?? throw new ArgumentException("Identity path must include a directory.", nameof(path));
        Directory.CreateDirectory(directory);

        var temporaryPath = $"{identityPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            var json = JsonSerializer.Serialize(identity);
            if (OperatingSystem.IsWindows())
            {
                using (File.Create(temporaryPath)) { }
                RestrictToCurrentUser(temporaryPath);
                File.WriteAllText(temporaryPath, json, new UTF8Encoding(false));
            }
            else
            {
                var streamOptions = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                };
                using (var writer = new StreamWriter(temporaryPath, new UTF8Encoding(false), streamOptions))
                {
                    writer.Write(json);
                }
            }

            File.Move(temporaryPath, identityPath, true);
            RestrictToCurrentUser(identityPath);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private static bool IsValid(LocalDeviceIdentity? identity) =>
        identity is not null
        && !string.IsNullOrEmpty(identity.DeviceId)
        && identity.DeviceId.Length == 12
        && identity.DeviceId.All(char.IsAsciiDigit)
        && !string.IsNullOrWhiteSpace(identity.DeviceSecret);

    private static void RestrictToCurrentUser(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            using var currentIdentity = WindowsIdentity.GetCurrent();
            if (currentIdentity.User is { } userSid)
            {
                var fileInfo = new FileInfo(path);
                var security = new FileSecurity();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                security.AddAccessRule(new FileSystemAccessRule(
                    userSid,
                    FileSystemRights.FullControl,
                    AccessControlType.Allow));
                fileInfo.SetAccessControl(security);
            }

            return;
        }

        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
