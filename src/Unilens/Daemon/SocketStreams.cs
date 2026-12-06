using System.Text;
using System.Text.Json;

namespace Unilens.Daemon;

/// <summary>
/// Control requests on a daemon socket. A connection whose first line is <c>{"unilens":"&lt;command&gt;"}</c> is a control
/// connection (<c>ping</c> or <c>stop</c>) and gets one JSON line back; any other first line starts an MCP session.
/// </summary>
internal static class ControlProtocol
{
    public const string Ping = "ping";
    public const string Stop = "stop";

    /// <summary>The control command of a first line, or <c>null</c> for an MCP message.</summary>
    public static string? GetCommand(ReadOnlySpan<byte> line)
    {
        try
        {
            Utf8JsonReader reader = new(line);
            if (!JsonDocument.TryParseValue(ref reader, out JsonDocument? document))
            {
                return null;
            }

            using (document)
            {
                return document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("unilens", out JsonElement command)
                    && command.ValueKind == JsonValueKind.String
                        ? command.GetString()
                        : null;
            }
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static byte[] Request(string command) => Encoding.UTF8.GetBytes($"{{\"unilens\":\"{command}\"}}\n");
}

/// <summary>Reads newline-terminated lines as raw bytes from a stream.</summary>
internal static class LineReader
{
    /// <summary>Reads one line (without the newline); <c>null</c> at the end of the stream before any byte.</summary>
    public static async Task<byte[]?> ReadLineAsync(Stream stream, int maxLength, CancellationToken cancellationToken)
    {
        MemoryStream buffer = new();
        byte[] single = new byte[1];
        while (true)
        {
            int read = await stream.ReadAsync(single, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return buffer.Length == 0 ? null : buffer.ToArray();
            }

            if (single[0] == (byte)'\n')
            {
                return buffer.ToArray();
            }

            if (buffer.Length >= maxLength)
            {
                throw new InvalidDataException("The first message is too long.");
            }

            buffer.WriteByte(single[0]);
        }
    }
}

/// <summary>A read stream that returns <paramref name="prefix"/> before the bytes of <paramref name="inner"/>; writes go to <paramref name="inner"/>.</summary>
internal sealed class PrefixedStream(byte[] prefix, Stream inner) : Stream
{
    private int _position;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => inner.CanWrite;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_position < prefix.Length)
        {
            int count = Math.Min(buffer.Length, prefix.Length - _position);
            prefix.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        return inner.Read(buffer);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_position < prefix.Length)
        {
            int count = Math.Min(buffer.Length, prefix.Length - _position);
            prefix.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return ValueTask.FromResult(count);
        }

        return inner.ReadAsync(buffer, cancellationToken);
    }

    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        inner.WriteAsync(buffer, cancellationToken);

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        inner.WriteAsync(buffer, offset, count, cancellationToken);

    public override void Flush() => inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }
}
