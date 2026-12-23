using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using ReadyKvm.Core.Diagnostics;
using ReadyKvm.Core.Protocol;
using ReadyKvm.Core.Security;

namespace ReadyKvm.Core.Net;

/// <summary>
/// One authenticated connection to another PC. Input and control messages go through a high-priority
/// queue so a large file transfer never delays mouse movement. When the network can't keep up, only the newest of
/// several pointer positions waiting in a row is sent, so the pointer doesn't trail behind the mouse.
/// </summary>
public sealed class PeerConnection : IAsyncDisposable
{
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromSeconds(10);

    private readonly TcpClient _client;
    private readonly SecureChannel _channel;
    private readonly Queue<Frame> _high = new();
    private readonly ConcurrentQueue<byte[]> _bulk = new();
    private readonly SemaphoreSlim _pending = new(0);
    private readonly SemaphoreSlim _bulkSlots = new(48);
    private readonly CancellationTokenSource _cts = new();
    private long _lastReceivedTicks = Environment.TickCount64;
    private int _closed;
    private int _started;

    /// <summary>The last queued message, if it's a pointer position that hasn't been sent yet. Guarded by <see cref="_high"/>.</summary>
    private Frame? _waitingMove;

    public PeerConnection(TcpClient client, SecureChannel channel)
    {
        _client = client;
        _channel = channel;
        RemoteEndPoint = client.Client.RemoteEndPoint as IPEndPoint;
    }

    public Guid RemoteId => _channel.RemoteId;

    public string RemoteName => _channel.RemoteName;

    public AuthMode Mode => _channel.Mode;

    /// <summary>The security key this connection was made with (null in trusted network mode).</summary>
    internal string? UsedKey => _channel.UsedKey;

    /// <summary>The other PC's proven identity public key.</summary>
    public byte[] RemoteIdentityKey => _channel.RemoteIdentityKey;

    public string VerificationCode => _channel.VerificationCode;

    public bool IsInitiator => _channel.IsInitiator;

    public IPEndPoint? RemoteEndPoint { get; }

    public DateTime ConnectedAt { get; } = DateTime.UtcNow;

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    public event Action<PeerConnection, IMessage>? MessageReceived;

    public event Action<PeerConnection, string?>? Closed;

    public bool IsStarted => Volatile.Read(ref _started) != 0;

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        _ = Task.Run(ReadLoopAsync);
        _ = Task.Run(WriteLoopAsync);
        _ = Task.Run(HeartbeatLoopAsync);
    }

    /// <summary>Queues a latency-sensitive message. Never blocks.</summary>
    public bool Send(IMessage message)
    {
        if (IsClosed)
        {
            return false;
        }

        var data = MessageCodec.Encode(message);
        lock (_high)
        {
            if (message is MouseMoveMessage)
            {
                if (_waitingMove is { } waiting)
                {
                    // Nothing was queued after it, so putting the new position in its place changes no order: a click
                    // or key in between always keeps the position it happened at.
                    waiting.Data = data;
                    return true;
                }

                _waitingMove = new Frame(data);
                _high.Enqueue(_waitingMove);
            }
            else
            {
                _waitingMove = null;
                _high.Enqueue(new Frame(data));
            }
        }

        _pending.Release();
        return true;
    }

    /// <summary>Queues a bulk message (file data). Waits when too much bulk data is already queued.</summary>
    public async ValueTask<bool> SendBulkAsync(IMessage message, CancellationToken ct)
    {
        if (IsClosed)
        {
            return false;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        try
        {
            await _bulkSlots.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        _bulk.Enqueue(MessageCodec.Encode(message));
        _pending.Release();
        return true;
    }

    public void Close(string? reason = null)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            _client.Close();
        }
        catch
        {
            // Ignore socket teardown errors.
        }

        Closed?.Invoke(this, reason);
    }

    public ValueTask DisposeAsync()
    {
        Close("Disposed");
        _channel.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task ReadLoopAsync()
    {
        string? reason = "Connection closed";
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var payload = await _channel.ReceiveAsync(_cts.Token).ConfigureAwait(false);
                if (payload is null)
                {
                    break;
                }

                Interlocked.Exchange(ref _lastReceivedTicks, Environment.TickCount64);
                if (!MessageCodec.IsKnown(payload))
                {
                    Log.InfoRepeating($"unknown message {RemoteId}", $"{RemoteName} sent something this version doesn't know (it may run a newer version)", TimeSpan.FromHours(12));
                    continue;
                }

                var message = MessageCodec.Decode(payload);
                if (message is HeartbeatMessage)
                {
                    continue;
                }

                try
                {
                    MessageReceived?.Invoke(this, message);
                }
                catch (Exception ex)
                {
                    Log.Error($"Handler failed for {message.Type} from {RemoteName}", ex);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            reason = ex.Message;
        }

        Close(reason);
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await _pending.WaitAsync(_cts.Token).ConfigureAwait(false);
                if (TakeHigh() is { } frame)
                {
                    await _channel.SendAsync(frame, _cts.Token).ConfigureAwait(false);
                }
                else if (_bulk.TryDequeue(out var bulk))
                {
                    _bulkSlots.Release();
                    await _channel.SendAsync(bulk, _cts.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Close(ex.Message);
        }
    }

    private byte[]? TakeHigh()
    {
        lock (_high)
        {
            if (!_high.TryDequeue(out var frame))
            {
                return null;
            }

            if (ReferenceEquals(frame, _waitingMove))
            {
                _waitingMove = null;
            }

            return frame.Data;
        }
    }

    private async Task HeartbeatLoopAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(HeartbeatInterval);
            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
            {
                var silentFor = Environment.TickCount64 - Interlocked.Read(ref _lastReceivedTicks);
                if (silentFor > HeartbeatTimeout.TotalMilliseconds)
                {
                    Close("Timed out");
                    return;
                }

                Send(HeartbeatMessage.Instance);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private sealed class Frame(byte[] data)
    {
        public byte[] Data { get; set; } = data;
    }
}
