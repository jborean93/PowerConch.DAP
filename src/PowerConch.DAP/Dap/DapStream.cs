using System;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace PowerConch.DAP;

/// <summary>
/// Reads and writes DAP messages, a JSON body after a Content-Length header.
/// Writes can come from any thread.
/// </summary>
internal sealed class DapStream
{
    // A request is a small JSON object, anything this large is a broken client.
    private const int MaxMessageLength = 64 * 1024 * 1024;

    private readonly Stream _reader;
    private readonly Stream _writer;
    private readonly object _writeLock = new();
    private int _seq;

    public DapStream(Stream stream) : this(stream, stream)
    {
    }

    /// <summary>Reads from one stream and writes to another, like stdin and stdout.</summary>
    public DapStream(Stream reader, Stream writer)
    {
        _reader = reader;
        _writer = writer;
    }

    /// <summary>Reads the next message, null when the client closed the stream.</summary>
    public JsonObject? Read()
    {
        int length = -1;
        while (true)
        {
            string? line = ReadHeaderLine();
            if (line is null)
            {
                return null;
            }
            if (line.Length == 0)
            {
                break;
            }

            int idx = line.IndexOf(':');
            if (idx > 0 && line[..idx].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(line[(idx + 1)..].Trim(), out length) || length <= 0 || length > MaxMessageLength)
                {
                    throw new InvalidDataException($"Invalid DAP Content-Length header '{line}'");
                }
            }
        }

        if (length < 0)
        {
            throw new InvalidDataException("DAP message is missing the Content-Length header");
        }

        byte[] body = new byte[length];
        _reader.ReadExactly(body);
        return JsonNode.Parse(body) as JsonObject
            ?? throw new InvalidDataException("DAP message is not a JSON object");
    }

    /// <summary>
    /// Writes the message with the next seq of this stream and returns it,
    /// assignSeq false forwards a message from another stream with its seq.
    /// </summary>
    public int Write(JsonObject message, bool assignSeq = true)
    {
        lock (_writeLock)
        {
            if (assignSeq)
            {
                message["seq"] = ++_seq;
            }
            byte[] body = Encoding.UTF8.GetBytes(message.ToJsonString());
            byte[] header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
            _writer.Write(header);
            _writer.Write(body);
            _writer.Flush();
            return _seq;
        }
    }

    private string? ReadHeaderLine()
    {
        StringBuilder sb = new();
        while (true)
        {
            int b = _reader.ReadByte();
            if (b == -1)
            {
                return sb.Length == 0 ? null : throw new EndOfStreamException("DAP stream ended in a header");
            }
            if (b == '\n')
            {
                return sb.ToString().TrimEnd('\r');
            }
            sb.Append((char)b);
        }
    }
}
