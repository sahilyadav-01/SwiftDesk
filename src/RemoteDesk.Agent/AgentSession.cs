using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Threading.Channels;
using RemoteDesk.Core;
using RemoteDesk.Protocol;
using RemoteDesk.Transport;

namespace RemoteDesk.Agent;

internal sealed class AgentSession(
    string deviceId,
    PendingSessionRequest request,
    SessionPermission grantedPermissions,
    IRemotePlatformAdapter platform,
    string? downloadDirectory) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, SafeFileReceiver> _transfers = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly DataChannelMessageFramer _relayFrameFramer = new();
    private long _sequence;
    private RtcPeerCoordinator? _rtc;
    private CancellationTokenSource? _sessionCts;
    private Task? _screenStreamTask;
    private TaskCompletionSource<long>? _pendingRelayFrameAck;
    private long _pendingRelayFrameSequence;

    public async Task RunAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _sessionCts = linkedCts;

        var ready = new PeerReadyMessage(deviceId, SessionRole.Agent);
        await SendEnvelopeAsync(socket, ControlMessageKind.PeerReady, ready, cancellationToken);

        if (grantedPermissions.HasFlag(SessionPermission.ViewScreen))
        {
            _rtc = new RtcPeerCoordinator();
            _rtc.OnLocalIceCandidate += async candidate =>
            {
                try
                {
                    await SendEnvelopeAsync(socket, ControlMessageKind.RtcIceCandidate, candidate, _sessionCts.Token);
                }
                catch
                {
                    // Ignore transient network errors during ICE exchange
                }
            };

            _screenStreamTask = Task.Run(() => StreamScreenLoopAsync(socket, _sessionCts.Token), _sessionCts.Token);
        }

        long lastSequence = -1;
        try
        {
            while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
            {
                var envelope = await WebSocketProtocol.ReceiveAsync(socket, cancellationToken);
                if (envelope is null)
                {
                    break;
                }

                if (envelope.SessionId != request.SessionId || envelope.Sequence <= lastSequence)
                {
                    throw new InvalidDataException("Received an invalid or replayed control message.");
                }

                lastSequence = envelope.Sequence;
                await HandleAsync(socket, envelope, cancellationToken);
            }
        }
        finally
        {
            linkedCts.Cancel();
            if (_screenStreamTask is not null)
            {
                try
                {
                    await _screenStreamTask;
                }
                catch (OperationCanceledException)
                {
                    // Expected during teardown
                }
            }

            foreach (var receiver in _transfers.Values)
            {
                await receiver.DisposeAsync();
            }

            _transfers.Clear();
            if (_rtc is not null)
            {
                await _rtc.DisposeAsync();
                _rtc = null;
            }
        }
    }

    private async Task StreamScreenLoopAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        const int relayFrameIntervalMs = 150;
        var latestFrames = Channel.CreateBounded<ScreenFrame>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.DropOldest,
        });

        var captureTask = CaptureLatestFramesAsync(latestFrames.Writer, cancellationToken);
        long lastRelayFrameAt = -relayFrameIntervalMs;
        try
        {
            await foreach (var frame in latestFrames.Reader.ReadAllAsync(cancellationToken))
            {
                try
                {
                    var frameBytes = frame.Data.ToArray();

                    if (_rtc is not null && _rtc.TrySendData(frameBytes))
                    {
                        continue;
                    }

                    // The relay is reliable and therefore vulnerable to stale-frame
                    // buildup. Keep its bandwidth modest and favour a current 6-7 FPS
                    // view over a smoother stream that is several seconds behind.
                    var now = Environment.TickCount64;
                    if (now - lastRelayFrameAt < relayFrameIntervalMs)
                    {
                        continue;
                    }

                    lastRelayFrameAt = now;

                    // Reliable WebSocket relay fallback for networks where direct WebRTC cannot connect.
                    var acknowledgement = new TaskCompletionSource<long>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    Volatile.Write(ref _pendingRelayFrameSequence, frame.Sequence);
                    Volatile.Write(ref _pendingRelayFrameAck, acknowledgement);

                    foreach (var packet in _relayFrameFramer.Encode(frameBytes, 36 * 1024))
                    {
                        var message = new ScreenFrameChunkMessage(frame.Sequence, Convert.ToBase64String(packet));
                        await SendEnvelopeAsync(socket, ControlMessageKind.ScreenFrameChunk, message, cancellationToken);
                    }

                    // Do not put another frame into the reliable relay until the
                    // controller has assembled this one. The capture task continues
                    // replacing the single pending slot, so the next frame sent is
                    // the newest available rather than the next stale queued frame.
                    try
                    {
                        await acknowledgement.Task.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken);
                    }
                    catch (TimeoutException)
                    {
                        // Resume streaming with the latest frame if an ack is lost.
                    }
                    finally
                    {
                        Interlocked.CompareExchange(ref _pendingRelayFrameAck, null, acknowledgement);
                        Volatile.Write(ref _pendingRelayFrameSequence, 0);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    Console.WriteLine($"Transient error sending frame: {exception.Message}");
                    await Task.Delay(50, cancellationToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when session stops
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Screen capture stream ended: {exception.Message}");
        }
        finally
        {
            try
            {
                await captureTask;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Expected when session stops
            }
        }
    }

    private async Task CaptureLatestFramesAsync(
        ChannelWriter<ScreenFrame> writer,
        CancellationToken cancellationToken)
    {
        Exception? completionError = null;
        try
        {
            await foreach (var frame in platform.CaptureAsync(15, cancellationToken))
            {
                writer.TryWrite(frame);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected when session stops
        }
        catch (Exception exception)
        {
            completionError = exception;
        }
        finally
        {
            writer.TryComplete(completionError);
        }
    }

    private async Task HandleAsync(ClientWebSocket socket, ControlEnvelope envelope, CancellationToken cancellationToken)
    {
        switch (envelope.Kind)
        {
            case ControlMessageKind.PeerReady:
                return;

            case ControlMessageKind.RtcOffer:
            {
                SessionAuthorization.Demand(grantedPermissions, SessionPermission.ViewScreen);
                if (_rtc is not null)
                {
                    var offer = ProtocolJson.Deserialize<RtcSessionDescriptionMessage>(envelope.PayloadJson);
                    ProtocolValidation.Validate(offer);
                    var answer = await _rtc.HandleOfferAndCreateAnswerAsync(offer);
                    await SendEnvelopeAsync(socket, ControlMessageKind.RtcAnswer, answer, cancellationToken);
                }
                return;
            }

            case ControlMessageKind.RtcIceCandidate:
            {
                if (_rtc is not null)
                {
                    var candidate = ProtocolJson.Deserialize<RtcIceCandidateMessage>(envelope.PayloadJson);
                    ProtocolValidation.Validate(candidate);
                    _rtc.AddIceCandidate(candidate);
                }
                return;
            }

            case ControlMessageKind.ScreenFrameAck:
            {
                var acknowledgement = ProtocolJson.Deserialize<ScreenFrameAckMessage>(envelope.PayloadJson);
                var pending = Volatile.Read(ref _pendingRelayFrameAck);
                if (pending is not null
                    && acknowledgement.FrameSequence == Volatile.Read(ref _pendingRelayFrameSequence))
                {
                    pending.TrySetResult(acknowledgement.FrameSequence);
                }
                return;
            }

            case ControlMessageKind.Input:
            {
                SessionAuthorization.Demand(grantedPermissions, SessionPermission.ControlInput);
                var command = ProtocolJson.Deserialize<InputCommand>(envelope.PayloadJson);
                ProtocolValidation.Validate(command);
                await platform.InjectInputAsync(
                    new RemoteInput(
                        command.Kind,
                        command.NormalizedX,
                        command.NormalizedY,
                        command.Key,
                        command.WheelDelta),
                    cancellationToken);
                return;
            }

            case ControlMessageKind.FileOffer:
            {
                SessionAuthorization.Demand(grantedPermissions, SessionPermission.TransferFiles);
                if (downloadDirectory is null)
                {
                    throw new UnauthorizedAccessException("No file destination was approved by the device owner.");
                }

                var offer = ProtocolJson.Deserialize<FileTransferOffer>(envelope.PayloadJson);
                var receiver = SafeFileReceiver.Create(downloadDirectory, offer);
                if (!_transfers.TryAdd(offer.TransferId, receiver))
                {
                    await receiver.DisposeAsync();
                    throw new InvalidDataException("Transfer identifier is already active.");
                }

                return;
            }

            case ControlMessageKind.FileChunk:
            {
                SessionAuthorization.Demand(grantedPermissions, SessionPermission.TransferFiles);
                var chunk = ProtocolJson.Deserialize<FileChunkMessage>(envelope.PayloadJson);
                if (!_transfers.TryGetValue(chunk.TransferId, out var receiver))
                {
                    throw new InvalidDataException("Transfer is not active.");
                }

                var bytes = Convert.FromBase64String(chunk.Base64Data);
                if (bytes.Length > 48 * 1024)
                {
                    throw new InvalidDataException("File chunk exceeds the 48 KiB limit.");
                }

                await receiver.WriteChunkAsync(chunk.Offset, bytes, cancellationToken);
                return;
            }

            case ControlMessageKind.FileComplete:
            {
                SessionAuthorization.Demand(grantedPermissions, SessionPermission.TransferFiles);
                var complete = ProtocolJson.Deserialize<FileTransferComplete>(envelope.PayloadJson);
                if (!_transfers.TryRemove(complete.TransferId, out var receiver))
                {
                    throw new InvalidDataException("Transfer is not active.");
                }

                await using (receiver)
                {
                    var path = await receiver.CompleteAsync(cancellationToken);
                    Console.WriteLine($"Received file: {path}");
                }

                return;
            }

            case ControlMessageKind.FileCancel:
            {
                var cancel = ProtocolJson.Deserialize<FileTransferCancel>(envelope.PayloadJson);
                if (_transfers.TryRemove(cancel.TransferId, out var receiver))
                {
                    await receiver.DisposeAsync();
                }

                return;
            }

            case ControlMessageKind.Reboot:
            {
                SessionAuthorization.Demand(grantedPermissions, SessionPermission.RebootDevice);
                var reboot = ProtocolJson.Deserialize<RebootRequest>(envelope.PayloadJson);
                ProtocolValidation.RequireText(reboot.Reason, ProtocolValidation.MaxReasonLength, nameof(reboot.Reason));
                await platform.RebootAsync(reboot.Reason, cancellationToken);
                return;
            }

            case ControlMessageKind.Disconnect:
                throw new OperationCanceledException("Controller requested disconnect.", cancellationToken);

            default:
                throw new InvalidDataException("Unknown control message kind.");
        }
    }

    private async Task SendEnvelopeAsync<T>(
        ClientWebSocket socket,
        ControlMessageKind kind,
        T payload,
        CancellationToken cancellationToken)
    {
        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            var sequence = Interlocked.Increment(ref _sequence);
            await WebSocketProtocol.SendAsync(
                socket,
                new ControlEnvelope(kind, request.SessionId, sequence, ProtocolJson.Serialize(payload)),
                cancellationToken);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_sessionCts is not null)
        {
            _sessionCts.Cancel();
        }

        if (_screenStreamTask is not null)
        {
            try
            {
                await _screenStreamTask;
            }
            catch (OperationCanceledException)
            {
            }
        }

        if (_rtc is not null)
        {
            await _rtc.DisposeAsync();
        }

        _sessionCts?.Dispose();
        _sessionCts = null;
        _sendLock.Dispose();
    }
}
