using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using Dalamud.Plugin.Services;
using Kaleidoscope.Models.Universalis;
using OtterGui.Services;

namespace Kaleidoscope.Services.Universalis;

/// <summary>
/// Service for connecting to the Universalis WebSocket API for real-time price updates.
/// Uses BSON serialization for messages as per Universalis specification.
/// </summary>
public sealed class UniversalisWebSocketService : IDisposable, IService
{
    private const string WebSocketUrl = "wss://universalis.app/api/ws";
    private const int InitialReconnectDelayMs = 5000;
    private const int MaxReconnectDelayMs = 60000;
    private const int MaxFeedEntries = 1000;

    // A connect attempt that hangs (DNS, TLS, an unresponsive server) is abandoned after this long
    // and treated like any other failed attempt, so it is retried with backoff.
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(20);

    // Pings detect a half-open connection that would otherwise leave ReceiveAsync waiting forever.
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan KeepAliveTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(2);

    private readonly IPluginLog _log;
    private readonly ConfigurationService _configService;
    private readonly UniversalisService _universalisService;

    private ClientWebSocket? _webSocket;
    private CancellationTokenSource? _cts;
    private Task? _receiveTask;
    private volatile bool _isConnected;
    private volatile bool _disposed;

    // Set by StopAsync so pending or in-flight reconnects give up; cleared by StartAsync.
    private volatile bool _stopped;
    private int _currentReconnectDelayMs = InitialReconnectDelayMs;
    private int _reconnectScheduled;
    private CancellationTokenSource _reconnectCts = new();
    private static Random JitterRng => Random.Shared;

    // One connect at a time; ClientWebSocket also allows only one outstanding send.
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private readonly HashSet<string> _subscribedChannels = new();
    private readonly object _channelLock = new();
    // Read every frame by the inventory value tool, so kept as a flag instead of scanning the set.
    private volatile bool _salesSubscribed;

    // Live feed data - thread-safe circular buffer
    private readonly ConcurrentQueue<PriceFeedEntry> _liveFeed = new();
    private int _feedCount = 0;
    // Count plateaus at MaxFeedEntries once the buffer is full, so consumers detect changes via this instead.
    private long _feedVersion;

    private const int MessageLogIntervalMs = 5000;
    private System.Threading.Timer? _messageLogTimer;
    private int _listingsAddCount;
    private int _listingsRemoveCount;
    private int _salesAddCount;
    private readonly object _messageCountLock = new();

    public event Action<PriceFeedEntry>? OnPriceUpdate;
    public event Action<bool>? OnConnectionStateChanged;
    public bool IsConnected => _isConnected;
    public IEnumerable<PriceFeedEntry> LiveFeed => _liveFeed.ToArray();
    public int LiveFeedCount => _feedCount;
    public long LiveFeedVersion => Interlocked.Read(ref _feedVersion);

    private PriceTrackingSettings Settings => _configService.Config.PriceTracking;

    public UniversalisWebSocketService(
        IPluginLog log,
        ConfigurationService configService,
        UniversalisService universalisService)
    {
        _log = log;
        _configService = configService;
        _universalisService = universalisService;

        _messageLogTimer = new System.Threading.Timer(LogMessageCounts, null, MessageLogIntervalMs, MessageLogIntervalMs);

        LogService.Verbose(LogCategory.Universalis, "[UniversalisWebSocket] Service initialized");
    }

    /// <summary>
    /// Starts the WebSocket connection if price tracking is enabled. A failed attempt is retried
    /// automatically with exponential backoff until it succeeds or <see cref="StopAsync"/> is called.
    /// </summary>
    public async Task StartAsync()
    {
        LogService.Verbose(LogCategory.Universalis, $"[UniversalisWebSocket] StartAsync called - disposed={_disposed}, enabled={Settings.Enabled}, connected={_isConnected}");

        if (_disposed)
        {
            LogService.Verbose(LogCategory.Universalis, "[UniversalisWebSocket] Cannot start - already disposed");
            return;
        }

        if (!Settings.Enabled)
        {
            LogService.Verbose(LogCategory.Universalis, "[UniversalisWebSocket] Price tracking is disabled, not starting");
            return;
        }

        _stopped = false;

        if (_isConnected && _webSocket?.State == WebSocketState.Open)
        {
            LogService.Verbose(LogCategory.Universalis, "[UniversalisWebSocket] Already connected");
            return;
        }

        // Starting explicitly skips any backoff wait that is pending.
        _currentReconnectDelayMs = InitialReconnectDelayMs;
        await ConnectAsync();
    }

    /// <summary>
    /// Stops the WebSocket connection and cancels any pending reconnect.
    /// </summary>
    public async Task StopAsync()
    {
        LogService.Verbose(LogCategory.Universalis, "[UniversalisWebSocket] Stopping WebSocket connection");

        _stopped = true;
        CancelPendingReconnect();

        // Abort an attempt that is still connecting before waiting for it to release the lock.
        try { _cts?.Cancel(); }
        catch (ObjectDisposedException) { }

        await _connectLock.WaitAsync();
        try
        {
            _cts?.Cancel();

            var ws = _webSocket;
            _webSocket = null;
            if (ws != null)
            {
                try
                {
                    if (ws.State == WebSocketState.Open)
                    {
                        using var closeCts = new CancellationTokenSource(CloseTimeout);
                        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Shutting down", closeCts.Token);
                    }
                }
                catch (Exception ex)
                {
                    LogService.Verbose(LogCategory.Universalis, $"[UniversalisWebSocket] Error during close: {ex.Message}");
                }
                finally
                {
                    ws.Dispose();
                }
            }

            _isConnected = false;
        }
        finally
        {
            _connectLock.Release();
        }

        OnConnectionStateChanged?.Invoke(false);
    }

    /// <summary>
    /// Makes one connection attempt. On failure it schedules the next attempt with backoff, so a
    /// connection that never came up is retried exactly like one that dropped.
    /// </summary>
    private async Task ConnectAsync()
    {
        if (_disposed || _stopped)
        {
            LogService.Verbose(LogCategory.Universalis, "[UniversalisWebSocket] ConnectAsync - disposed or stopped");
            return;
        }

        // Another attempt is already running; it schedules its own retry if it fails.
        if (!await _connectLock.WaitAsync(0))
            return;

        try
        {
            if (_disposed || _stopped)
                return;
            if (_isConnected && _webSocket?.State == WebSocketState.Open)
                return;

            LogService.Verbose(LogCategory.Universalis, $"[UniversalisWebSocket] Connecting to {WebSocketUrl}");

            _cts?.Cancel();
            var cts = new CancellationTokenSource();
            _cts = cts;

            _webSocket?.Dispose();
            var ws = new ClientWebSocket();
            ws.Options.SetRequestHeader("User-Agent", "Kaleidoscope-FFXIV-Plugin");
            ws.Options.KeepAliveInterval = KeepAliveInterval;
            ws.Options.KeepAliveTimeout = KeepAliveTimeout;
            _webSocket = ws;

            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
            {
                connectCts.CancelAfter(ConnectTimeout);
                await ws.ConnectAsync(new Uri(WebSocketUrl), connectCts.Token);
            }

            _isConnected = true;
            _currentReconnectDelayMs = InitialReconnectDelayMs; // Reset backoff on success
            LogService.Verbose(LogCategory.Universalis, "[UniversalisWebSocket] Connected successfully");
            OnConnectionStateChanged?.Invoke(true);

            _receiveTask = ReceiveLoopAsync(ws, cts.Token);
            await ResubscribeChannelsAsync();
        }
        catch (Exception ex)
        {
            _isConnected = false;
            if (_disposed || _stopped)
                return;

            LogService.Warning(LogCategory.Universalis, $"[UniversalisWebSocket] Connection failed: {ex.Message}");
            OnConnectionStateChanged?.Invoke(false);
            ScheduleReconnect();
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[8192];
        // Reuse a single MemoryStream across messages to avoid per-message allocation
        var ms = new MemoryStream(8192);

        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                ms.SetLength(0); // Reset without reallocating

                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    LogService.Verbose(LogCategory.Universalis, "[UniversalisWebSocket] Server closed connection");
                    break;
                }

                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    // Universalis sends BSON. ClientWebSocket has no built-in BSON support, so the
                    // payload is decoded with a hand-rolled BSON reader (see ProcessMessage /
                    // UniversalisBsonParser).
                    ProcessMessage(ms.ToArray());
                }
                else if (result.MessageType == WebSocketMessageType.Text)
                {
                    var text = System.Text.Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    LogService.Verbose(LogCategory.Universalis, $"[UniversalisWebSocket] Received text message: {text}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal cancellation
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // The socket was replaced or disposed on purpose
        }
        catch (WebSocketException ex)
        {
            LogService.Warning(LogCategory.Universalis, $"[UniversalisWebSocket] WebSocket error: {ex.Message}");
        }
        catch (Exception ex)
        {
            LogService.Error(LogCategory.Universalis, $"[UniversalisWebSocket] Receive loop error: {ex.Message}");
        }
        finally
        {
            ms.Dispose();

            // A loop for a socket that has since been replaced must not report the new one as down.
            if (ReferenceEquals(_webSocket, ws) || _webSocket == null)
            {
                _isConnected = false;
                OnConnectionStateChanged?.Invoke(false);
            }

            if (!ct.IsCancellationRequested)
                ScheduleReconnect();
        }
    }

    /// <summary>
    /// Schedules one reconnect attempt after the current backoff delay (with jitter), then doubles
    /// the backoff up to <see cref="MaxReconnectDelayMs"/>. At most one attempt is pending at a time;
    /// a successful connect resets the backoff.
    /// </summary>
    private void ScheduleReconnect()
    {
        if (_disposed || _stopped || !Settings.Enabled)
            return;
        if (Interlocked.CompareExchange(ref _reconnectScheduled, 1, 0) != 0)
            return;

        var baseDelay = _currentReconnectDelayMs;
        // Add jitter (±20%) to prevent thundering herd
        var jitter = (int)(baseDelay * 0.2 * (JitterRng.NextDouble() * 2 - 1));
        var delayWithJitter = Math.Max(1000, baseDelay + jitter);
        _currentReconnectDelayMs = Math.Min(baseDelay * 2, MaxReconnectDelayMs);

        LogService.Verbose(LogCategory.Universalis, $"[UniversalisWebSocket] Scheduling reconnect in {delayWithJitter}ms (backoff: {baseDelay}ms)");

        CancellationToken token;
        try { token = _reconnectCts.Token; }
        catch (ObjectDisposedException) { Interlocked.Exchange(ref _reconnectScheduled, 0); return; }

        _ = ReconnectAfterDelayAsync(delayWithJitter, token);
    }

    /// <summary>
    /// Waits for the backoff delay, then attempts to reconnect. Never throws; a failed attempt
    /// schedules the next one from inside <see cref="ConnectAsync"/>.
    /// </summary>
    private async Task ReconnectAfterDelayAsync(int delayMs, CancellationToken token)
    {
        try
        {
            await Task.Delay(delayMs, token);
        }
        catch (OperationCanceledException)
        {
            Interlocked.Exchange(ref _reconnectScheduled, 0);
            return;
        }

        Interlocked.Exchange(ref _reconnectScheduled, 0);
        if (_disposed || _stopped) return;

        try
        {
            await ConnectAsync();
        }
        catch (Exception ex)
        {
            LogService.Warning(LogCategory.Universalis, $"[UniversalisWebSocket] Reconnect failed: {ex.Message}");
        }
    }

    private void CancelPendingReconnect()
    {
        var old = Interlocked.Exchange(ref _reconnectCts, new CancellationTokenSource());
        try { old.Cancel(); }
        catch (ObjectDisposedException) { }
        Interlocked.Exchange(ref _reconnectScheduled, 0);
    }

    private void ProcessMessage(byte[] data)
    {
        try
        {
            // Parsing lives in UniversalisBsonParser so it can be unit-tested.
            var eventType = UniversalisBsonParser.ParseEventType(data);
            if (string.IsNullOrEmpty(eventType))
            {
                return;
            }

            switch (eventType)
            {
                case UniversalisSocketEvents.ListingsAdd:
                    Interlocked.Increment(ref _listingsAddCount);
                    break;
                case UniversalisSocketEvents.ListingsRemove:
                    Interlocked.Increment(ref _listingsRemoveCount);
                    break;
                case UniversalisSocketEvents.SalesAdd:
                    Interlocked.Increment(ref _salesAddCount);
                    break;
                default:
                    LogService.Verbose(LogCategory.Universalis, $"[UniversalisWebSocket] Unknown event type: {eventType}");
                    return;
            }

            foreach (var entry in UniversalisBsonParser.ParseFeedEntries(data, eventType, DateTime.UtcNow))
                AddToFeed(entry);
        }
        catch (Exception ex)
        {
            LogService.Verbose(LogCategory.Universalis, $"[UniversalisWebSocket] Error processing message: {ex.Message}");
        }
    }

    private void AddToFeed(PriceFeedEntry entry)
    {
        _liveFeed.Enqueue(entry);
        Interlocked.Increment(ref _feedCount);

        while (_feedCount > MaxFeedEntries && _liveFeed.TryDequeue(out _))
        {
            Interlocked.Decrement(ref _feedCount);
        }

        Interlocked.Increment(ref _feedVersion);

        OnPriceUpdate?.Invoke(entry);
    }

    /// <summary>
    /// Builds the channel names for the enabled event types. With <paramref name="worldIds"/> null
    /// the channels are global (every world); otherwise each world gets its own filtered channel,
    /// so the server only sends updates for those worlds.
    /// </summary>
    public static List<string> BuildChannels(PriceTrackingSettings settings, IReadOnlyCollection<int>? worldIds)
    {
        var eventChannels = new List<string>(3);
        if (settings.SubscribeListingsAdd) eventChannels.Add("listings/add");
        if (settings.SubscribeListingsRemove) eventChannels.Add("listings/remove");
        if (settings.SubscribeSalesAdd) eventChannels.Add("sales/add");

        if (worldIds == null)
            return eventChannels;

        var channels = new List<string>(eventChannels.Count * worldIds.Count);
        foreach (var worldId in worldIds.OrderBy(id => id))
        {
            foreach (var channel in eventChannels)
                channels.Add($"{channel}{{world={worldId}}}");
        }
        return channels;
    }

    /// <summary>
    /// Replaces the subscribed channels with <paramref name="channels"/>. While connected only the
    /// difference is sent (unsubscribe removed channels, subscribe new ones); otherwise the set is
    /// stored and sent on the next connect.
    /// </summary>
    public async Task SetSubscriptionsAsync(IReadOnlyCollection<string> channels)
    {
        if (_disposed) return;

        List<string> toAdd;
        List<string> toRemove;
        lock (_channelLock)
        {
            var desired = new HashSet<string>(channels);
            toRemove = _subscribedChannels.Where(c => !desired.Contains(c)).ToList();
            toAdd = desired.Where(c => !_subscribedChannels.Contains(c)).ToList();
            _subscribedChannels.Clear();
            _subscribedChannels.UnionWith(desired);
            UpdateSalesFlagLocked();
        }

        if (toAdd.Count == 0 && toRemove.Count == 0)
            return;

        LogService.Debug(LogCategory.Universalis, $"[UniversalisWebSocket] Updating subscriptions: +{toAdd.Count} -{toRemove.Count} channel(s)");

        if (!_isConnected || _webSocket?.State != WebSocketState.Open)
            return;

        foreach (var channel in toRemove)
            await TrySendChannelMessageAsync(CreateUnsubscribeMessage(channel), "unsubscribe from", channel);

        foreach (var channel in toAdd)
            await TrySendChannelMessageAsync(CreateSubscribeMessage(channel), "subscribe to", channel);
    }

    private async Task TrySendChannelMessageAsync(byte[] message, string action, string channel)
    {
        try
        {
            await SendMessageAsync(message);
            LogService.Verbose(LogCategory.Universalis, $"[UniversalisWebSocket] Sent {action}: {channel}");
        }
        catch (Exception ex)
        {
            // A dropped connection resubscribes the whole set when it comes back.
            LogService.Verbose(LogCategory.Universalis, $"[UniversalisWebSocket] Failed to {action} {channel}: {ex.Message}");
        }
    }

    /// <summary>
    /// Subscribes to a specific channel.
    /// </summary>
    public async Task SubscribeAsync(string channel)
    {
        if (_disposed) return;

        lock (_channelLock)
        {
            if (!_subscribedChannels.Add(channel))
                return;
            UpdateSalesFlagLocked();
        }

        if (!_isConnected || _webSocket?.State != WebSocketState.Open)
        {
            return;
        }

        await TrySendChannelMessageAsync(CreateSubscribeMessage(channel), "subscribe to", channel);
    }

    /// <summary>
    /// Unsubscribes from a specific channel.
    /// </summary>
    public async Task UnsubscribeAsync(string channel)
    {
        lock (_channelLock)
        {
            if (!_subscribedChannels.Remove(channel))
                return;
            UpdateSalesFlagLocked();
        }

        if (!_isConnected || _webSocket?.State != WebSocketState.Open)
        {
            return;
        }

        await TrySendChannelMessageAsync(CreateUnsubscribeMessage(channel), "unsubscribe from", channel);
    }

    /// <summary>
    /// Clears all subscribed channels (does not send unsubscribe messages).
    /// Call this before reconnecting to reset channel state.
    /// </summary>
    public void ClearSubscribedChannels()
    {
        lock (_channelLock)
        {
            _subscribedChannels.Clear();
            _salesSubscribed = false;
        }
        LogService.Verbose(LogCategory.Universalis, "[UniversalisWebSocket] Cleared all subscribed channels");
    }

    /// <summary>
    /// Checks if any sales/add channel is currently subscribed (global or per-world).
    /// </summary>
    public bool IsSalesChannelSubscribed() => _salesSubscribed;

    private void UpdateSalesFlagLocked()
        => _salesSubscribed = _subscribedChannels.Any(c => c.StartsWith("sales/add", StringComparison.Ordinal));

    private async Task ResubscribeChannelsAsync()
    {
        List<string> channels;
        lock (_channelLock)
        {
            channels = _subscribedChannels.ToList();
        }

        foreach (var channel in channels)
        {
            try
            {
                var message = CreateSubscribeMessage(channel);
                await SendMessageAsync(message);
                LogService.Verbose(LogCategory.Universalis, $"[UniversalisWebSocket] Re-subscribed to: {channel}");
            }
            catch (Exception ex)
            {
                // The connection went away; the reconnect resubscribes the whole set.
                LogService.Warning(LogCategory.Universalis, $"[UniversalisWebSocket] Failed to re-subscribe to {channel}: {ex.Message}");
                break;
            }
        }

        if (channels.Count > 0)
            LogService.Debug(LogCategory.Universalis, $"[UniversalisWebSocket] Subscribed to {channels.Count} channel(s)");
    }

    private static byte[] CreateSubscribeMessage(string channel)
        => UniversalisBsonParser.CreateMessage("subscribe", channel);

    private static byte[] CreateUnsubscribeMessage(string channel)
        => UniversalisBsonParser.CreateMessage("unsubscribe", channel);

    private async Task SendMessageAsync(byte[] message)
    {
        // ClientWebSocket allows a single outstanding send; subscription updates and the
        // resubscribe on connect can otherwise overlap.
        await _sendLock.WaitAsync();
        try
        {
            var ws = _webSocket;
            if (ws?.State != WebSocketState.Open)
            {
                throw new InvalidOperationException("WebSocket is not connected");
            }

            await ws.SendAsync(
                new ArraySegment<byte>(message),
                WebSocketMessageType.Binary,
                true,
                _cts?.Token ?? CancellationToken.None);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>
    /// Clears the live feed buffer.
    /// </summary>
    public void ClearFeed()
    {
        while (_liveFeed.TryDequeue(out _)) { }
        Interlocked.Exchange(ref _feedCount, 0);
        Interlocked.Increment(ref _feedVersion);
    }

    private void LogMessageCounts(object? state)
    {
        var listingsAdd = Interlocked.Exchange(ref _listingsAddCount, 0);
        var listingsRemove = Interlocked.Exchange(ref _listingsRemoveCount, 0);
        var salesAdd = Interlocked.Exchange(ref _salesAddCount, 0);

        var total = listingsAdd + listingsRemove + salesAdd;
        if (total > 0)
        {
            LogService.Verbose(LogCategory.Universalis, $"[UniversalisWebSocket] Messages received: ListingsAdd={listingsAdd}, ListingsRemove={listingsRemove}, SalesAdd={salesAdd}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        
        LogService.Verbose(LogCategory.Universalis, "[UniversalisWebSocket] Disposing service");

        try
        {
            _messageLogTimer?.Dispose();
            _messageLogTimer = null;
        }
        catch (Exception ex)
        {
            LogService.Verbose(LogCategory.Universalis, $"[UniversalisWebSocket] Error disposing message log timer: {ex.Message}");
        }

        CancelPendingReconnect();

        try
        {
            _cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed
        }

        // Don't wait for the receive task - just abort the WebSocket
        // The cancellation token will cause the receive loop to exit
        if (_webSocket != null)
        {
            try
            {
                // Abort immediately instead of graceful close to avoid blocking
                _webSocket.Abort();
            }
            catch (Exception ex)
            {
                LogService.Verbose(LogCategory.Universalis, $"[UniversalisWebSocket] Error aborting WebSocket: {ex.Message}");
            }
            finally
            {
                try
                {
                    _webSocket.Dispose();
                }
                catch (Exception ex)
                {
                    LogService.Verbose(LogCategory.Universalis, $"[UniversalisWebSocket] Error disposing WebSocket: {ex.Message}");
                }
                _webSocket = null;
            }
        }

        try
        {
            _cts?.Dispose();
        }
        catch (Exception ex)
        {
            LogService.Verbose(LogCategory.Universalis, $"[UniversalisWebSocket] Error disposing CTS: {ex.Message}");
        }
        _cts = null;
        _isConnected = false;

        LogService.Verbose(LogCategory.Universalis, "[UniversalisWebSocket] Disposed");
    }
}
