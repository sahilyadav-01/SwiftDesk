namespace RemoteDesk.PrivilegedHelper;

using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

public static class Program
{
    public static async Task Main(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            builder.Services.AddWindowsService(options =>
            {
                options.ServiceName = "SwiftDeskPrivilegedHelper";
            });
        }

        var pipeName = args.Length > 0 ? args[0] : PrivilegedRebootClient.DefaultPipeName;
        builder.Services.AddSingleton(new PrivilegedRebootServiceOptions(pipeName));
        builder.Services.AddHostedService<PrivilegedRebootWorker>();

        var host = builder.Build();
        await host.RunAsync().ConfigureAwait(false);
    }
}

public sealed record PrivilegedRebootServiceOptions(string PipeName);

public sealed class PrivilegedRebootWorker(PrivilegedRebootServiceOptions options) : BackgroundService
{
    private readonly PrivilegedRebootServiceOptions _options = options;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var pipeName = _options.PipeName;

        // Load machine secret from restricted system location, or generate ephemeral local key
        var keyPath = GetRebootKeyPath();

        byte[] secretKey;
        if (File.Exists(keyPath))
        {
            secretKey = await File.ReadAllBytesAsync(keyPath, stoppingToken).ConfigureAwait(false);
        }
        else
        {
            secretKey = RandomNumberGenerator.GetBytes(32);
            try
            {
                var dir = Path.GetDirectoryName(keyPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                    if (OperatingSystem.IsWindows())
                    {
                        using (File.Create(keyPath)) { }
                        RestrictKeyFile(keyPath);
                        await File.WriteAllBytesAsync(keyPath, secretKey, stoppingToken).ConfigureAwait(false);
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
                        await using var stream = new FileStream(keyPath, streamOptions);
                        await stream.WriteAsync(secretKey, stoppingToken).ConfigureAwait(false);
                    }
                }
            }
            catch
            {
                // Fallback to memory-only key if directory cannot be written
            }
        }

        Console.WriteLine($"[SwiftDesk.PrivilegedHelper] Starting reboot daemon on pipe '{pipeName}'...");
        var engine = new PrivilegedRebootEngine(secretKey);
        using var server = new PrivilegedRebootIpcServer(pipeName, engine);

        try
        {
            await server.RunAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Graceful shutdown
        }
        finally
        {
            Console.WriteLine("[SwiftDesk.PrivilegedHelper] Stopped.");
        }
    }

    private static string GetRebootKeyPath() =>
        OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SwiftDesk", "reboot.key")
            : OperatingSystem.IsMacOS()
                ? "/Library/Application Support/SwiftDesk/reboot.key"
                : "/etc/swiftdesk/reboot.key";

    private static void RestrictKeyFile(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.FullControl,
            AccessControlType.Allow));
        using var currentIdentity = WindowsIdentity.GetCurrent();
        if (currentIdentity.User is { } userSid)
        {
            security.AddAccessRule(new FileSystemAccessRule(
                userSid,
                FileSystemRights.FullControl,
                AccessControlType.Allow));
        }

        new FileInfo(path).SetAccessControl(security);
    }
}
