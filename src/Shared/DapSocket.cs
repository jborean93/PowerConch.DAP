using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace PowerConch.DAP;

/// <summary>The TCP and Unix domain socket endpoints DAP is served on.</summary>
internal static class DapSocket
{
    public const string UnixPrefix = "unix:";

    /// <summary>
    /// Parses [address:]port, like debugpy a port alone is on the loopback
    /// address, or unix:path for a Unix domain socket.
    /// </summary>
    public static EndPoint Parse(string value)
    {
        if (value.StartsWith(UnixPrefix, StringComparison.Ordinal) && value.Length > UnixPrefix.Length)
        {
            return new UnixDomainSocketEndPoint(value[UnixPrefix.Length..]);
        }
        if (ushort.TryParse(value, out ushort port))
        {
            return new IPEndPoint(IPAddress.Loopback, port);
        }
        // IPEndPoint.Parse alone reads a bare number as an IPv4 address.
        if (value.Contains(':') && IPEndPoint.TryParse(value, out IPEndPoint? endpoint))
        {
            return endpoint;
        }
        throw new ArgumentException(
            $"The endpoint '{value}' is not a port, an IP address and port like 127.0.0.1:5678, or unix:<path>");
    }

    /// <summary>What Parse reads for a client on this computer to connect to what listens on the endpoint.</summary>
    public static string Format(EndPoint endpoint) => endpoint switch
    {
        UnixDomainSocketEndPoint => UnixPrefix + endpoint,
        IPEndPoint ip when ip.Address.Equals(IPAddress.Any) => new IPEndPoint(IPAddress.Loopback, ip.Port).ToString(),
        IPEndPoint ip when ip.Address.Equals(IPAddress.IPv6Any) => new IPEndPoint(IPAddress.IPv6Loopback, ip.Port).ToString(),
        _ => endpoint.ToString()!,
    };

    public static Socket Listen(EndPoint endpoint)
    {
        Socket socket = Create(endpoint);
        try
        {
            socket.Bind(endpoint);
            // Only one client is served at a time.
            socket.Listen(1);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public static Socket Connect(EndPoint endpoint, CancellationToken cancellationToken)
    {
        Socket socket = Create(endpoint);
        try
        {
            socket.ConnectAsync(endpoint, cancellationToken).AsTask().GetAwaiter().GetResult();
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public static Stream GetStream(Socket socket) => new NetworkStream(socket, ownsSocket: true);

    /// <summary>A new temporary directory only this user can use, for Unix domain sockets only it can connect to.</summary>
    public static string CreatePrivateDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"powerconch-{Guid.NewGuid():N}");
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return path;
    }

    public static void DeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static Socket Create(EndPoint endpoint) => endpoint is UnixDomainSocketEndPoint
        ? new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
        : new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
}
