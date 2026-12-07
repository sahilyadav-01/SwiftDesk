using System.Security.Cryptography;
using RemoteDesk.Protocol;

namespace RemoteDesk.Transport;

public sealed class SafeFileReceiver : IAsyncDisposable
{
    private readonly FileTransferOffer _offer;
    private readonly string _temporaryPath;
    private readonly string _destinationPath;
    private readonly FileStream _stream;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _completed;
    private long _written;

    private SafeFileReceiver(
        FileTransferOffer offer,
        string temporaryPath,
        string destinationPath,
        FileStream stream)
    {
        _offer = offer;
        _temporaryPath = temporaryPath;
        _destinationPath = destinationPath;
        _stream = stream;
    }

    public long BytesWritten => _written;
    public long TotalBytes => _offer.FileSize;

    public static SafeFileReceiver Create(
        string approvedDestinationDirectory,
        FileTransferOffer offer,
        long maxFileBytes = ProtocolValidation.DefaultMaxFileBytes)
    {
        ProtocolValidation.Validate(offer, maxFileBytes);
        ArgumentException.ThrowIfNullOrWhiteSpace(approvedDestinationDirectory);

        var root = Path.GetFullPath(approvedDestinationDirectory);
        Directory.CreateDirectory(root);

        var destinationPath = Path.GetFullPath(Path.Combine(root, offer.FileName));
        var rootPrefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;

        if (!destinationPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("Destination escaped the approved directory.");
        }

        var temporaryPath = Path.Combine(root, $".{offer.TransferId}.{Guid.NewGuid():N}.part");
        var stream = new FileStream(
            temporaryPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        return new SafeFileReceiver(offer, temporaryPath, destinationPath, stream);
    }

    public async ValueTask WriteChunkAsync(
        long offset,
        ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_completed, this);

            if (offset != _written)
            {
                throw new InvalidDataException($"Expected byte offset {_written}, received {offset}.");
            }

            if (data.IsEmpty || _written + data.Length > _offer.FileSize)
            {
                throw new InvalidDataException("Chunk is empty or exceeds the declared file size.");
            }

            await _stream.WriteAsync(data, cancellationToken);
            _hash.AppendData(data.Span);
            _written += data.Length;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<string> CompleteAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_completed, this);

            if (_written != _offer.FileSize)
            {
                throw new InvalidDataException($"Expected {_offer.FileSize} bytes, received {_written}.");
            }

            await _stream.FlushAsync(cancellationToken);
            await _stream.DisposeAsync();
            _completed = true;

            var actualHash = Convert.ToHexString(_hash.GetHashAndReset());
            if (!string.Equals(actualHash, _offer.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteTemporaryFile();
                throw new InvalidDataException("The transferred file failed its SHA-256 integrity check.");
            }

            try
            {
                File.Move(_temporaryPath, _destinationPath, overwrite: false);
            }
            catch
            {
                TryDeleteTemporaryFile();
                throw;
            }

            return _destinationPath;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (!_completed)
            {
                _completed = true;
                await _stream.DisposeAsync();
                TryDeleteTemporaryFile();
            }

            _hash.Dispose();
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }

    private void TryDeleteTemporaryFile()
    {
        try
        {
            if (File.Exists(_temporaryPath))
            {
                File.Delete(_temporaryPath);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

