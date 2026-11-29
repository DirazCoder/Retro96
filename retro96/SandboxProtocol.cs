using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Retro96;

internal static class SandboxProtocol
{
    // Wire limits. MaxLineCharacters must comfortably exceed the largest legal
    // message: a MaxFileBytes file reply serializes to ~1.34x its size in
    // base64 plus envelope overhead, so the ceiling is 64 Mi characters.
    public const int MaxLineCharacters = 64 * 1024 * 1024;
    public const int MaxFetchBodyBytes = 8 * 1024 * 1024;
    public const int MaxFileBytes = 32 * 1024 * 1024;

    private const int DefaultLineBuilderCapacity = 512;
    private const int MaxRetainedLineBuilderCapacity = 64 * 1024;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.Strict,
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 16,
        WriteIndented = false
    };

    public sealed record Envelope(
        string Op,
        string Id,
        JsonElement? Payload = null);

    public sealed record HelloPayload(
        string TrustMode,
        int ProcessId);

    public sealed record HelloReply(
        bool Accepted,
        string SettingsJson,
        string StartupUrl,
        string SessionId,
        string Error = "");

    public sealed record FetchPayload(
        string Method,
        string Url,
        Dictionary<string, string> Headers,
        string? BodyBase64,
        string ResourceType,
        int MaxBytes);

    public sealed record FetchReply(
        bool Success,
        int StatusCode,
        Dictionary<string, string> Headers,
        string ContentType,
        string Charset,
        string? BodyBase64,
        string EffectiveUrl,
        string? Error,
        string? CertError);

    public sealed record FileReadPayload(
        string Path,
        string ResourceType,
        int MaxBytes);

    public sealed record FileReply(
        bool Success,
        string? BodyBase64,
        string Error = "");

    public sealed record OpenFileReply(
        bool Success,
        string? Path,
        string? Url,
        string? BodyBase64,
        string Error = "");

    public sealed record SettingsPayload(string SettingsJson);
    public sealed record SpawnPayload(string Url);
    public sealed record RestartPayload(string Url);
    public sealed record ExternalPayload(string Url);
    public sealed record AckPayload(bool Success, string Error = "");

    public static async Task WriteAsync(
        StreamWriter writer,
        string op,
        string id,
        object? payload,
        SemaphoreSlim writeLock,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(writeLock);

        if (string.IsNullOrWhiteSpace(op) || op.Length > 128)
            throw new ArgumentException("Sandbox IPC operation name is invalid.", nameof(op));
        if (id is null)
            throw new ArgumentNullException(nameof(id));

        // Serialize into a pooled/bounded MemoryStream first so oversized payloads
        // are rejected before acquiring the pipe lock and without allocating a
        // giant contiguous string on the Large Object Heap.
        using var buffer = new MemoryStream();
        await JsonSerializer.SerializeAsync(
            buffer,
            new Envelope(
                op,
                id,
                payload is null ? null : JsonSerializer.SerializeToElement(payload, JsonOptions)),
            JsonOptions,
            cancellationToken).ConfigureAwait(false);

        if (buffer.Length > MaxLineCharacters)
            throw new InvalidOperationException("Sandbox IPC message is too large.");

        buffer.WriteByte((byte)'\n');

        await writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Flush any buffered StreamWriter state before writing UTF-8 bytes directly
            // to the underlying pipe stream, avoiding double-buffering overhead.
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);

            if (buffer.TryGetBuffer(out ArraySegment<byte> segment))
            {
                await writer.BaseStream.WriteAsync(segment.AsMemory(), cancellationToken).ConfigureAwait(false);
            }
            else
            {
                buffer.Position = 0;
                await buffer.CopyToAsync(writer.BaseStream, cancellationToken).ConfigureAwait(false);
            }

            await writer.BaseStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            writeLock.Release();
        }
    }

    public static T? GetPayload<T>(Envelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        return envelope.Payload.HasValue
            ? envelope.Payload.Value.Deserialize<T>(JsonOptions)
            : default;
    }

    /// <summary>
    /// Bounded, line-oriented envelope reader for the sandbox IPC pipe.
    ///
    /// Rejects lines above <see cref="MaxLineCharacters"/> while they are still
    /// being received so memory stays bounded by the protocol limit.
    ///
    /// One instance must be used exclusively for one stream direction and one
    /// reader task at a time. After a read is cancelled, the underlying reader is
    /// no longer usable; callers only cancel during teardown.
    /// </summary>
    internal sealed class EnvelopeReader
    {
        private const int ChunkCharacters = 8192;

        private readonly TextReader _reader;
        private readonly char[] _chunk = new char[ChunkCharacters];
        private StringBuilder _line = new(DefaultLineBuilderCapacity);
        private int _chunkLength;
        private int _chunkPosition;
        private int _reading;

        public EnvelopeReader(TextReader reader)
        {
            _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        }

        /// <summary>Reads and parses one envelope; returns null when the peer closes the pipe.</summary>
        public async Task<Envelope?> ReadAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.CompareExchange(ref _reading, 1, 0) != 0)
                throw new InvalidOperationException("EnvelopeReader does not support concurrent ReadAsync calls.");

            try
            {
                string? line;
                do
                {
                    line = await ReadLineAsync(cancellationToken).ConfigureAwait(false);
                    if (line is null)
                        return null; // peer closed the pipe
                }
                while (line.Length == 0); // tolerate blank lines

                Envelope? envelope;
                try
                {
                    envelope = JsonSerializer.Deserialize<Envelope>(line, JsonOptions);
                }
                catch (JsonException ex)
                {
                    throw new InvalidOperationException("Malformed sandbox IPC message.", ex);
                }

                if (envelope is null || string.IsNullOrWhiteSpace(envelope.Op) || envelope.Id is null)
                    throw new InvalidOperationException("Malformed sandbox IPC message.");

                return envelope;
            }
            finally
            {
                // Release oversized internal buffers after large file/fetch transfers
                // so a single 32 MiB payload does not pin ~64 MiB for the session lifetime.
                if (_line.Capacity > MaxRetainedLineBuilderCapacity)
                    _line = new StringBuilder(DefaultLineBuilderCapacity);
                else
                    _line.Clear();

                Volatile.Write(ref _reading, 0);
            }
        }

        private async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            _line.Clear();

            while (true)
            {
                if (_chunkPosition >= _chunkLength)
                {
                    int read = await ReadChunkAsync(cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                        return _line.Length == 0 ? null : TakeLine(); // EOF, possibly with a trailing partial line
                }

                int newline = Array.IndexOf(_chunk, '\n', _chunkPosition, _chunkLength - _chunkPosition);
                if (newline >= 0)
                {
                    AppendBounded(_chunkPosition, newline - _chunkPosition);
                    _chunkPosition = newline + 1;
                    return TakeLine();
                }

                AppendBounded(_chunkPosition, _chunkLength - _chunkPosition);
                _chunkPosition = _chunkLength;
            }
        }

        private string TakeLine()
        {
            string line = _line.ToString();
            return line.Length > 0 && line[^1] == '\r'
                ? line[..^1] // normalize \r\n
                : line;
        }

        private void AppendBounded(int index, int count)
        {
            if (count == 0) return;
            if (_line.Length + count > MaxLineCharacters)
                throw new InvalidOperationException("Sandbox IPC message is too large.");
            _line.Append(_chunk, index, count);
        }

        private async Task<int> ReadChunkAsync(CancellationToken cancellationToken)
        {
            _chunkPosition = 0;
            _chunkLength = 0;

            // TextReader.ReadAsync(Memory<char>, CancellationToken) natively supports
            // cancellation on modern .NET runtimes where supported by the underlying stream.
            int count = await _reader.ReadAsync(_chunk.AsMemory(0, _chunk.Length), cancellationToken).ConfigureAwait(false);
            _chunkLength = count;
            return count;
        }
    }
}