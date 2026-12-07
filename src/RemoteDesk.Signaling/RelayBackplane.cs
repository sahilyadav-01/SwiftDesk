using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using RemoteDesk.Core;
using RemoteDesk.Security;

namespace RemoteDesk.Signaling;

public interface IRelayBackplane : IAsyncDisposable
{
    ValueTask PublishAsync(
        string sessionId,
        SessionRole destinationRole,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default);

    ValueTask PublishAbortAsync(
        string sessionId,
        string reason,
        CancellationToken cancellationToken = default);

    ValueTask<IAsyncDisposable> SubscribeAsync(
        string sessionId,
        SessionRole localRole,
        Func<ReadOnlyMemory<byte>, ValueTask> onMessage,
        Action<string> onAbort,
        CancellationToken cancellationToken = default);
}

public sealed class InMemoryRelayBackplane : IRelayBackplane
{
    private sealed record Subscription(
        Func<ReadOnlyMemory<byte>, ValueTask> OnMessage,
        Action<string> OnAbort);

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<SessionRole, Subscription>> _subscriptions = new(StringComparer.Ordinal);

    public async ValueTask PublishAsync(
        string sessionId,
        SessionRole destinationRole,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_subscriptions.TryGetValue(sessionId, out var room)
            && room.TryGetValue(destinationRole, out var sub))
        {
            try
            {
                await sub.OnMessage(payload);
            }
            catch
            {
                // Isolate subscriber delivery failures from the publisher loop.
            }
        }
    }

    public ValueTask PublishAbortAsync(
        string sessionId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_subscriptions.TryGetValue(sessionId, out var room))
        {
            foreach (var sub in room.Values)
            {
                sub.OnAbort(reason);
            }
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask<IAsyncDisposable> SubscribeAsync(
        string sessionId,
        SessionRole localRole,
        Func<ReadOnlyMemory<byte>, ValueTask> onMessage,
        Action<string> onAbort,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var room = _subscriptions.GetOrAdd(sessionId, _ => new ConcurrentDictionary<SessionRole, Subscription>());
        var sub = new Subscription(onMessage, onAbort);
        room[localRole] = sub;

        return ValueTask.FromResult<IAsyncDisposable>(new Unsubscriber(() =>
        {
            if (_subscriptions.TryGetValue(sessionId, out var currentRoom))
            {
                currentRoom.TryRemove(localRole, out _);
                if (currentRoom.IsEmpty)
                {
                    _subscriptions.TryRemove(sessionId, out _);
                }
            }

            return ValueTask.CompletedTask;
        }));
    }

    public ValueTask DisposeAsync()
    {
        _subscriptions.Clear();
        return ValueTask.CompletedTask;
    }

    private sealed class Unsubscriber(Func<ValueTask> onDispose) : IAsyncDisposable
    {
        private Func<ValueTask>? _onDispose = onDispose;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _onDispose, null) is { } action)
            {
                await action();
            }
        }
    }
}

public sealed class RedisRelayBackplane : IRelayBackplane
{
    private readonly string _host;
    private readonly int _port;
    private readonly string? _password;
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<SessionRole, (Func<ReadOnlyMemory<byte>, ValueTask> OnMessage, Action<string> OnAbort)>> _subscriptions = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();
    private readonly InMemoryRelayBackplane _fallback = new();
    private Task? _subscriberTask;
    private int _subscriberStarted;

    public RedisRelayBackplane(string connectionString)
    {
        // Parse host:port,password=... or [ipv6]:port,password=...
        var parts = connectionString.Split(',', StringSplitOptions.TrimEntries);
        var endpoint = parts[0];
        var lastColon = endpoint.LastIndexOf(':');
        if (lastColon > 0 && !endpoint[lastColon..].Contains(']') && int.TryParse(endpoint[(lastColon + 1)..], out var p))
        {
            _host = endpoint[..lastColon].Trim('[', ']');
            _port = p;
        }
        else
        {
            _host = endpoint.Trim('[', ']');
            _port = 6379;
        }

        foreach (var part in parts.Skip(1))
        {
            if (part.StartsWith("password=", StringComparison.OrdinalIgnoreCase))
            {
                _password = part["password=".Length..];
            }
        }
    }

    public async ValueTask PublishAsync(
        string sessionId,
        SessionRole destinationRole,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default)
    {
        // Fallback local memory deliver if local subscriber exists
        await _fallback.PublishAsync(sessionId, destinationRole, payload, cancellationToken);

        // Clustered Redis PUBLISH
        try
        {
            using var client = new TcpClient();
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
            await client.ConnectAsync(_host, _port, linked.Token);

            using var stream = client.GetStream();
            if (!string.IsNullOrEmpty(_password))
            {
                await SendCommandAsync(stream, ["AUTH", _password], linked.Token);
            }

            var channel = $"swiftdesk:relay:{sessionId}:{destinationRole}";
            var base64Payload = Base64Url.Encode(payload.Span);
            await SendCommandAsync(stream, ["PUBLISH", channel, base64Payload], linked.Token);
        }
        catch
        {
            // Silently allow local-only delivery if Redis is temporarily unreachable
        }
    }

    public async ValueTask PublishAbortAsync(
        string sessionId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        await _fallback.PublishAbortAsync(sessionId, reason, cancellationToken);

        try
        {
            using var client = new TcpClient();
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
            await client.ConnectAsync(_host, _port, linked.Token);

            using var stream = client.GetStream();
            if (!string.IsNullOrEmpty(_password))
            {
                await SendCommandAsync(stream, ["AUTH", _password], linked.Token);
            }

            var channel = $"swiftdesk:relay:{sessionId}:control";
            await SendCommandAsync(stream, ["PUBLISH", channel, $"ABORT:{reason}"], linked.Token);
        }
        catch
        {
            // Continue
        }
    }

    public async ValueTask<IAsyncDisposable> SubscribeAsync(
        string sessionId,
        SessionRole localRole,
        Func<ReadOnlyMemory<byte>, ValueTask> onMessage,
        Action<string> onAbort,
        CancellationToken cancellationToken = default)
    {
        // Subscribe to in-memory fallback
        var localSub = await _fallback.SubscribeAsync(sessionId, localRole, onMessage, onAbort, cancellationToken);

        var room = _subscriptions.GetOrAdd(sessionId, _ => new ConcurrentDictionary<SessionRole, (Func<ReadOnlyMemory<byte>, ValueTask>, Action<string>)>());
        room[localRole] = (onMessage, onAbort);

        if (Interlocked.Exchange(ref _subscriberStarted, 1) == 0)
        {
            _subscriberTask = Task.Run(() => RunSubscriberLoopAsync(_cts.Token), _cts.Token);
        }

        return new RedisUnsubscriber(async () =>
        {
            await localSub.DisposeAsync();
            if (_subscriptions.TryGetValue(sessionId, out var currentRoom))
            {
                currentRoom.TryRemove(localRole, out _);
                if (currentRoom.IsEmpty)
                {
                    _subscriptions.TryRemove(sessionId, out _);
                }
            }
        });
    }

    private async Task RunSubscriberLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(_host, _port, cancellationToken);
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);

                if (!string.IsNullOrEmpty(_password))
                {
                    await SendCommandAsync(stream, ["AUTH", _password], cancellationToken);
                    _ = await reader.ReadLineAsync(cancellationToken);
                }

                await SendCommandAsync(stream, ["PSUBSCRIBE", "swiftdesk:relay:*"], cancellationToken);

                while (!cancellationToken.IsCancellationRequested)
                {
                    var items = await ReadRespArrayAsync(reader, cancellationToken);
                    if (items is null)
                    {
                        break;
                    }

                    if (items.Length == 4
                        && string.Equals(items[0], "pmessage", StringComparison.OrdinalIgnoreCase))
                    {
                        await DispatchRedisMessageAsync(items[2], items[3]);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task DispatchRedisMessageAsync(string channel, string message)
    {
        const string prefix = "swiftdesk:relay:";
        if (!channel.StartsWith(prefix, StringComparison.Ordinal))
        {
            return;
        }

        var remainder = channel[prefix.Length..];
        var separator = remainder.LastIndexOf(':');
        if (separator <= 0)
        {
            return;
        }

        var sessionId = remainder[..separator];
        var suffix = remainder[(separator + 1)..];
        if (!_subscriptions.TryGetValue(sessionId, out var room))
        {
            return;
        }

        if (string.Equals(suffix, "control", StringComparison.Ordinal))
        {
            if (message.StartsWith("ABORT:", StringComparison.Ordinal))
            {
                var reason = message["ABORT:".Length..];
                foreach (var sub in room.Values)
                {
                    sub.OnAbort(reason);
                }
            }

            return;
        }

        if (Enum.TryParse<SessionRole>(suffix, out var targetRole)
            && room.TryGetValue(targetRole, out var subscriber))
        {
            try
            {
                var bytes = Base64Url.Decode(message);
                await subscriber.OnMessage(bytes);
            }
            catch
            {
                // Ignore malformed payloads or broken subscriber sockets.
            }
        }
    }

    private static async Task<string[]?> ReadRespArrayAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var header = await reader.ReadLineAsync(cancellationToken);
        if (header is null)
        {
            return null;
        }

        if (!header.StartsWith('*') || !int.TryParse(header.AsSpan(1), out var count) || count <= 0)
        {
            return [];
        }

        var result = new string[count];
        for (var i = 0; i < count; i++)
        {
            var lenLine = await reader.ReadLineAsync(cancellationToken);
            if (lenLine is null)
            {
                return null;
            }

            if (lenLine.StartsWith('$') && int.TryParse(lenLine.AsSpan(1), out var byteLen))
            {
                if (byteLen < 0)
                {
                    result[i] = string.Empty;
                    continue;
                }

                var value = await reader.ReadLineAsync(cancellationToken);
                if (value is null)
                {
                    return null;
                }

                result[i] = value;
            }
            else
            {
                result[i] = lenLine.TrimStart('+', ':');
            }
        }

        return result;
    }

    private static async Task SendCommandAsync(NetworkStream stream, string[] args, CancellationToken cancellationToken)
    {
        var sb = new StringBuilder();
        sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"*{args.Length}\r\n");
        foreach (var arg in args)
        {
            var bytes = Encoding.UTF8.GetByteCount(arg);
            sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"${bytes}\r\n{arg}\r\n");
        }

        var payload = Encoding.UTF8.GetBytes(sb.ToString());
        await stream.WriteAsync(payload, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_subscriberTask is not null)
        {
            try
            {
                await _subscriberTask;
            }
            catch (OperationCanceledException)
            {
            }
        }

        _cts.Dispose();
        await _fallback.DisposeAsync();
    }

    private sealed class RedisUnsubscriber(Func<ValueTask> onDispose) : IAsyncDisposable
    {
        private Func<ValueTask>? _onDispose = onDispose;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _onDispose, null) is { } action)
            {
                await action();
            }
        }
    }
}
