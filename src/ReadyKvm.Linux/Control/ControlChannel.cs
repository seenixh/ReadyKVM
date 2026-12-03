using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ReadyKvm.Core.Diagnostics;

namespace ReadyKvm.Linux.Control;

/// <summary>The background service's end: answers requests from the window.</summary>
internal sealed class ControlServer : IDisposable
{
    private readonly Socket _listener;
    private readonly string _path;
    private readonly Func<ControlRequest, ControlResponse> _handle;
    private readonly CancellationTokenSource _stop = new();

    private ControlServer(Socket listener, string path, Func<ControlRequest, ControlResponse> handle)
    {
        _listener = listener;
        _path = path;
        _handle = handle;
    }

    /// <summary>Starts listening on <paramref name="path"/> (replacing a socket left behind by a crash).</summary>
    public static ControlServer Start(string path, Func<ControlRequest, ControlResponse> handle)
    {
        ControlChannel.TryDelete(path);
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(path));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            listener.Listen(8);
        }
        catch
        {
            listener.Dispose();
            throw;
        }

        var server = new ControlServer(listener, path, handle);
        _ = server.AcceptAsync();
        return server;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Dispose();
        ControlChannel.TryDelete(_path);
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await _listener.AcceptAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Log.Warn($"The window can't reach Ready KVM: {ex.Message}");
                return;
            }

            _ = ServeAsync(client);
        }
    }

    private async Task ServeAsync(Socket client)
    {
        using (client)
        {
            await using var stream = new NetworkStream(client, ownsSocket: false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                ControlResponse response;
                try
                {
                    var request = JsonSerializer.Deserialize<ControlRequest>(
                        await ControlChannel.ReadLineAsync(stream, timeout.Token).ConfigureAwait(false), ControlProtocol.Json)
                        ?? throw new JsonException("empty request");
                    response = _handle(request);
                }
                catch (JsonException)
                {
                    response = new ControlResponse(null, "Ready KVM didn't understand the request. Is the window from another version?");
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException)
                {
                    response = new ControlResponse(null, ex.Message);
                }

                await ControlChannel.WriteLineAsync(stream, response, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Info($"A request from the window failed: {ex.Message}");
            }
        }
    }
}

/// <summary>The window's end: sends one request to the background service.</summary>
internal static class ControlClient
{
    /// <summary>Sends a request and returns the answer. Throws <see cref="SocketException"/> when the service isn't running.</summary>
    public static async Task<ControlResponse> SendAsync(string socketPath, ControlRequest request, CancellationToken ct)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct).ConfigureAwait(false);
        await using var stream = new NetworkStream(socket, ownsSocket: false);
        await ControlChannel.WriteLineAsync(stream, request, ct).ConfigureAwait(false);
        var answer = await ControlChannel.ReadLineAsync(stream, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<ControlResponse>(answer, ControlProtocol.Json)
            ?? throw new InvalidDataException("Ready KVM sent an empty answer");
    }
}

internal static class ControlChannel
{
    /// <summary>Reads up to a line break (JSON written without indenting has none inside).</summary>
    public static async Task<string> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        using var line = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var count = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (count == 0)
            {
                throw new EndOfStreamException("the connection closed early");
            }

            var end = Array.IndexOf(buffer, (byte)'\n', 0, count);
            line.Write(buffer, 0, end < 0 ? count : end);
            if (line.Length > ControlProtocol.MaxMessageBytes)
            {
                throw new InvalidDataException("the message is too long");
            }

            if (end >= 0)
            {
                return Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length);
            }
        }
    }

    public static async Task WriteLineAsync<T>(Stream stream, T message, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, ControlProtocol.Json);
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.WriteAsync("\n"u8.ToArray(), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Not there, or in use.
        }
        catch (UnauthorizedAccessException)
        {
            // Not ours.
        }
    }
}
