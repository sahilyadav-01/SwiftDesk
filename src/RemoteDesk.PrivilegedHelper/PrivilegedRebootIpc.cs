using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using RemoteDesk.Core;
using RemoteDesk.Security;

namespace RemoteDesk.PrivilegedHelper;

public sealed class PrivilegedRebootIpcServer(
    string pipeName,
    PrivilegedRebootEngine engine) : IDisposable
{
    private const int MaxConcurrentConnections = 8;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _pipeName = pipeName;
    private readonly PrivilegedRebootEngine _engine = engine ?? throw new ArgumentNullException(nameof(engine));
    private readonly SemaphoreSlim _connectionSlots = new(MaxConcurrentConnections, MaxConcurrentConnections);

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await _connectionSlots.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            NamedPipeServerStream server;
            try
            {
                server = CreateServerStream();
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                _connectionSlots.Release();
                break;
            }
            catch
            {
                _connectionSlots.Release();
                continue;
            }

            try
            {
                await server.WaitForConnectionAsync(cancellationToken);
                _ = HandleConnectionAsync(server, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                server.Dispose();
                _connectionSlots.Release();
                break;
            }
            catch
            {
                server.Dispose();
                _connectionSlots.Release();
            }
        }
    }

    private NamedPipeServerStream CreateServerStream()
    {
        if (OperatingSystem.IsWindows())
        {
            var pipeSecurity = new PipeSecurity();
            pipeSecurity.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                PipeAccessRights.FullControl,
                AccessControlType.Allow));
            pipeSecurity.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                PipeAccessRights.FullControl,
                AccessControlType.Allow));
            using var currentIdentity = WindowsIdentity.GetCurrent();
            if (currentIdentity.User is { } userSid)
            {
                pipeSecurity.AddAccessRule(new PipeAccessRule(
                    userSid,
                    PipeAccessRights.FullControl,
                    AccessControlType.Allow));
            }

            return NamedPipeServerStreamAcl.Create(
                _pipeName,
                PipeDirection.InOut,
                MaxConcurrentConnections,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                inBufferSize: 0,
                outBufferSize: 0,
                pipeSecurity);
        }

        return new NamedPipeServerStream(
            _pipeName,
            PipeDirection.InOut,
            MaxConcurrentConnections,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);
    }

    private async Task HandleConnectionAsync(NamedPipeServerStream stream, CancellationToken cancellationToken)
    {
        using (stream)
        using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var requestBytes = await IpcFraming.ReadMessageAsync(stream, timeoutCts.Token);
                var request = JsonSerializer.Deserialize<PrivilegedRebootRequest>(requestBytes, JsonOptions);
                var response = request is null
                    ? PrivilegedRebootResponse.Failed("invalid_json", "Failed to deserialize reboot request.")
                    : _engine.ProcessRequest(request);

                var responseBytes = JsonSerializer.SerializeToUtf8Bytes(response, JsonOptions);
                await IpcFraming.WriteMessageAsync(stream, responseBytes, timeoutCts.Token);
            }
            catch
            {
                // Silently handle client disconnects or timeouts to preserve daemon stability
            }
            finally
            {
                _connectionSlots.Release();
            }
        }
    }

    public void Dispose()
    {
        _connectionSlots.Dispose();
    }
}

public sealed class PrivilegedRebootClient : IPrivilegedRebootClient
{
    public const string DefaultPipeName = "swiftdesk-privileged-reboot";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _pipeName;
    private readonly byte[] _secretKey;
    private readonly TimeProvider _timeProvider;

    public PrivilegedRebootClient(
        ReadOnlySpan<byte> secretKey,
        string pipeName = DefaultPipeName,
        TimeProvider? timeProvider = null)
    {
        _secretKey = secretKey.ToArray();
        _pipeName = pipeName;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public bool IsAvailable => _secretKey.Length >= 32;

    public async ValueTask<PrivilegedRebootResponse> RequestRebootAsync(
        string sessionId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        if (!IsAvailable)
        {
            return PrivilegedRebootResponse.Failed("not_configured", "Privileged reboot helper secret key is not configured.");
        }

        var nonce = Base64Url.Encode(RandomNumberGenerator.GetBytes(16));
        var timestamp = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var signature = PrivilegedRebootEngine.ComputeSignature(_secretKey, sessionId, timestamp, nonce, reason);

        var request = new PrivilegedRebootRequest(
            sessionId,
            reason,
            timestamp,
            nonce,
            signature);

        using var clientStream = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        try
        {
            await clientStream.ConnectAsync(3000, cancellationToken);

            var requestBytes = JsonSerializer.SerializeToUtf8Bytes(request, JsonOptions);
            await IpcFraming.WriteMessageAsync(clientStream, requestBytes, cancellationToken);

            var responseBytes = await IpcFraming.ReadMessageAsync(clientStream, cancellationToken);
            var response = JsonSerializer.Deserialize<PrivilegedRebootResponse>(responseBytes, JsonOptions);
            return response ?? PrivilegedRebootResponse.Failed("empty_response", "Privileged reboot helper returned null response.");
        }
        catch (TimeoutException)
        {
            return PrivilegedRebootResponse.Failed("ipc_timeout", "Privileged reboot helper service is not running or timed out.");
        }
        catch (IOException exception)
        {
            return PrivilegedRebootResponse.Failed("ipc_error", $"Failed to communicate with privileged reboot helper: {exception.Message}");
        }
    }
}

internal static class IpcFraming
{
    public static async Task WriteMessageAsync(Stream stream, byte[] bytes, CancellationToken cancellationToken)
    {
        var lenBytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenBytes, bytes.Length);
        await stream.WriteAsync(lenBytes, cancellationToken);
        await stream.WriteAsync(bytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    public static async Task<byte[]> ReadMessageAsync(Stream stream, CancellationToken cancellationToken)
    {
        var lenBytes = new byte[4];
        await stream.ReadExactlyAsync(lenBytes, cancellationToken);
        var len = BinaryPrimitives.ReadInt32LittleEndian(lenBytes);
        if (len is < 0 or > 1_000_000)
        {
            throw new InvalidDataException($"IPC message length {len} is out of allowed range.");
        }

        var buffer = new byte[len];
        await stream.ReadExactlyAsync(buffer, cancellationToken);
        return buffer;
    }
}
