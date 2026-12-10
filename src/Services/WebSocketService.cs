#nullable enable
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BinanceP2pMonitor.Exceptions;
using Microsoft.Extensions.Logging;

namespace BinanceP2pMonitor.Services;

/// <summary>
/// Service for managing WebSocket connections to real-time price feeds
/// </summary>
public class WebSocketService : IWebSocketService, IDisposable
{
    private static readonly TimeSpan KeepaliveInterval = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan ReconnectBaseDelay = TimeSpan.FromSeconds(5);
    private const int MaxReconnectAttempts = 10;
    private const string WebSocketEndpointUrl = "wss://stream.binance.com:9443/ws";
    private const string SubscribeMethod = "SUBSCRIBE";
    private const string UnsubscribeMethod = "UNSUBSCRIBE";
    private const string TickerSuffix = "@ticker";
    private const string CloseReason = "Closing";
    private const int ReceiveBufferSize = 4096;
    private const int BackoffBase = 2;
    private const int DefaultFiatCodeLength = 3;
    private static readonly TimeSpan ReceiveLoopShutdownTimeout = TimeSpan.FromSeconds(2);
    private static readonly JsonSerializerOptions TickerJsonOptions = new() { NumberHandling = JsonNumberHandling.AllowReadingFromString };

    private readonly ILogger<WebSocketService> _logger;
    private ClientWebSocket? _webSocket;
    private bool _isConnected;
    private readonly HashSet<string> _subscribedPairs;
    // Lives across reconnects; cancelled only by DisconnectAsync/Dispose and stops the reconnect loop
    private CancellationTokenSource? _lifetimeCts;
    private CancellationTokenSource? _cancellationTokenSource;
    private Task? _receiveLoopTask;
    private Task? _reconnectTask;

    public event EventHandler<PriceUpdateEventArgs>? OnPriceUpdate;

    public bool IsConnected => _isConnected && _webSocket?.State == WebSocketState.Open;

    public WebSocketService(ILogger<WebSocketService> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _subscribedPairs = new HashSet<string>();
    }

    /// <summary>
    /// Connects to the WebSocket server
    /// </summary>
    /// <exception cref="ApiException">Thrown with code <c>WEBSOCKET_CONNECT_FAILED</c> when the handshake or re-subscription fails.</exception>
    public async Task ConnectAsync()
    {
        if (IsConnected)
            return;

        // A new lifetime source is needed after DisconnectAsync cancelled the previous one
        if (_lifetimeCts == null || _lifetimeCts.IsCancellationRequested)
        {
            _lifetimeCts?.Dispose();
            _lifetimeCts = new CancellationTokenSource();
        }

        await ConnectCoreAsync(_lifetimeCts.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens one connection attempt and starts its receive loop. Used by ConnectAsync and by the reconnect loop.
    /// </summary>
    /// <param name="lifetimeToken">Token of the lifetime source; cancelling it aborts the handshake and discards the new socket.</param>
    private async Task ConnectCoreAsync(CancellationToken lifetimeToken)
    {
        try
        {
            if (IsConnected)
                return;

            // Cancel and dispose old cancellation token source before creating new one
            _cancellationTokenSource?.Cancel();
            _cancellationTokenSource?.Dispose();
            _cancellationTokenSource = new CancellationTokenSource();

            _webSocket?.Dispose();
            var socket = new ClientWebSocket();
            socket.Options.KeepAliveInterval = KeepaliveInterval;
            _webSocket = socket;

            // Connect to Binance WebSocket endpoint; the handshake is also cancelled by DisconnectAsync
            var uri = new Uri(WebSocketEndpointUrl);
            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken))
            {
                await ConnectSocketAsync(socket, uri, connectCts.Token).ConfigureAwait(false);
            }

            if (lifetimeToken.IsCancellationRequested)
            {
                socket.Dispose();
                _webSocket = null;
                throw new OperationCanceledException("WebSocket connect cancelled by DisconnectAsync", lifetimeToken);
            }

            _isConnected = true;
            _logger.LogInformation("WebSocket connected successfully");

            // Re-subscribe to all previously subscribed pairs after reconnection
            foreach (var pairKey in _subscribedPairs.ToList())
            {
                var parsedPair = ParsePairKey(pairKey);
                if (parsedPair.HasValue)
                {
                    var (asset, fiat) = parsedPair.Value;
                    _logger.LogInformation("Re-subscribing to {Asset}/{Fiat} after reconnection", asset, fiat);
                    var subscriptionMessage = new
                    {
                        method = SubscribeMethod,
                        @params = new[] { $"{pairKey}{TickerSuffix}" },
                        id = DateTime.UtcNow.Ticks
                    };
                    var json = System.Text.Json.JsonSerializer.Serialize(subscriptionMessage);
                    await SendMessageAsync(json).ConfigureAwait(false);
                }
            }

            // Start listening for messages
            _receiveLoopTask = ListenForMessagesAsync(_cancellationTokenSource.Token);
        }
        catch (Exception ex) when (ex is not ApiException)
        {
            _isConnected = false;
            _logger.LogError(ex, "Failed to connect to WebSocket");
            throw new ApiException("Failed to connect to WebSocket", ex, "WEBSOCKET_CONNECT_FAILED");
        }
    }

    /// <summary>
    /// Performs the WebSocket handshake. Overridable so tests can simulate connection failures without a network.
    /// </summary>
    protected virtual Task ConnectSocketAsync(ClientWebSocket socket, Uri uri, CancellationToken cancellationToken) =>
        socket.ConnectAsync(uri, cancellationToken);

    /// <summary>
    /// Returns the wait before a reconnect attempt. Overridable so tests can use short delays.
    /// </summary>
    /// <param name="attempt">1-based reconnect attempt number.</param>
    /// <returns>Delay before the attempt: 5s for attempt 1, doubling on each later attempt.</returns>
    protected virtual TimeSpan GetReconnectDelay(int attempt) =>
        TimeSpan.FromSeconds(ReconnectBaseDelay.TotalSeconds * Math.Pow(BackoffBase, attempt - 1));

    /// <summary>
    /// Marks the connection as lost and starts the reconnect loop, unless the service was stopped by DisconnectAsync/Dispose.
    /// </summary>
    protected void HandleConnectionLost()
    {
        _isConnected = false;

        var lifetime = _lifetimeCts;
        if (lifetime == null || lifetime.IsCancellationRequested)
            return;

        _reconnectTask = ReconnectAsync(lifetime.Token);
    }

    /// <summary>
    /// Attempts to reconnect with exponential backoff after an unexpected disconnect
    /// </summary>
    private async Task ReconnectAsync(CancellationToken lifetimeToken)
    {
        for (int attempt = 1; attempt <= MaxReconnectAttempts; attempt++)
        {
            if (lifetimeToken.IsCancellationRequested)
                return;

            var delay = GetReconnectDelay(attempt);
            _logger.LogWarning("WebSocket reconnect attempt {Attempt}/{Max} in {Delay}s...",
                attempt, MaxReconnectAttempts, (int)delay.TotalSeconds);

            try
            {
                await Task.Delay(delay, lifetimeToken).ConfigureAwait(false);
                await ConnectCoreAsync(lifetimeToken).ConfigureAwait(false);
                _logger.LogInformation("WebSocket reconnected successfully on attempt {Attempt}", attempt);
                return;
            }
            catch (Exception ex)
            {
                if (lifetimeToken.IsCancellationRequested)
                    return;

                _logger.LogError(ex, "WebSocket reconnect attempt {Attempt} failed", attempt);
            }
        }

        _logger.LogError("WebSocket failed to reconnect after {Max} attempts", MaxReconnectAttempts);
    }

    /// <summary>
    /// Disconnects from the WebSocket server. Stops any pending or future reconnect attempts.
    /// </summary>
    public async Task DisconnectAsync()
    {
        try
        {
            // Cancel the lifetime source first: a Close frame arriving during the close handshake must not trigger a reconnect
            _lifetimeCts?.Cancel();

            if (_webSocket?.State == WebSocketState.Open)
            {
                await _webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure,
                    CloseReason, CancellationToken.None);
            }

            _isConnected = false;
            _logger.LogInformation("WebSocket disconnected");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error disconnecting WebSocket");
            throw;
        }
    }

    /// <summary>
    /// Subscribes to price updates for a trading pair
    /// </summary>
    public async Task SubscribeToPairAsync(string asset, string fiat)
    {
        try
        {
            if (!IsConnected)
                await ConnectAsync().ConfigureAwait(false);

            var pairKey = $"{asset.ToLowerInvariant()}{fiat.ToLowerInvariant()}";

            if (_subscribedPairs.Contains(pairKey))
                return;

            var subscriptionMessage = new
            {
                method = SubscribeMethod,
                @params = new[] { $"{pairKey}{TickerSuffix}" },
                id = DateTime.UtcNow.Ticks
            };

            var json = System.Text.Json.JsonSerializer.Serialize(subscriptionMessage);
            await SendMessageAsync(json).ConfigureAwait(false);

            _subscribedPairs.Add(pairKey);
            _logger.LogInformation("Subscribed to {Asset}/{Fiat}", asset, fiat);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error subscribing to {Asset}/{Fiat}", asset, fiat);
            throw;
        }
    }

    /// <summary>
    /// Unsubscribes from a trading pair
    /// </summary>
    public async Task UnsubscribeFromPairAsync(string asset, string fiat)
    {
        try
        {
            var pairKey = $"{asset.ToLowerInvariant()}{fiat.ToLowerInvariant()}";

            if (!_subscribedPairs.Contains(pairKey))
                return;

            var unsubscriptionMessage = new
            {
                method = UnsubscribeMethod,
                @params = new[] { $"{pairKey}{TickerSuffix}" },
                id = DateTime.UtcNow.Ticks
            };

            var json = System.Text.Json.JsonSerializer.Serialize(unsubscriptionMessage);
            await SendMessageAsync(json).ConfigureAwait(false);

            _subscribedPairs.Remove(pairKey);
            _logger.LogInformation("Unsubscribed from {Asset}/{Fiat}", asset, fiat);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error unsubscribing from {Asset}/{Fiat}", asset, fiat);
            throw;
        }
    }

    /// <summary>
    /// Listens for incoming WebSocket messages
    /// </summary>
    private async Task ListenForMessagesAsync(CancellationToken cancellationToken)
    {
        try
        {
            var buffer = new byte[ReceiveBufferSize];
            using var messageStream = new MemoryStream();

            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    // Check if socket is still valid before attempting to receive
                    if (_webSocket == null || _webSocket.State != WebSocketState.Open)
                    {
                        _logger.LogDebug("WebSocket is not open, stopping receive loop");
                        break;
                    }

                    var result = await _webSocket.ReceiveAsync(
                        new ArraySegment<byte>(buffer), cancellationToken);

                    if (result.MessageType == WebSocketMessageType.Text)
                    {
                        // Accumulate fragments until the full message has arrived
                        messageStream.Write(buffer, 0, result.Count);
                        if (result.EndOfMessage)
                        {
                            var json = Encoding.UTF8.GetString(messageStream.GetBuffer(), 0, (int)messageStream.Length);
                            messageStream.SetLength(0);
                            ProcessMessage(json);
                        }
                    }
                    else if (result.MessageType == WebSocketMessageType.Binary)
                    {
                        _logger.LogDebug("Received binary WebSocket frame, ignoring");
                    }
                    else if (result.MessageType == WebSocketMessageType.Close)
                    {
                        _logger.LogWarning("WebSocket server closed the connection (status: {Status}, description: {Description}). Reconnecting...",
                            result.CloseStatus, result.CloseStatusDescription);

                        HandleConnectionLost();
                        break;
                    }
                }
                catch (OperationCanceledException)
                {
                    _logger.LogDebug("Receive loop cancelled");
                    break;
                }
                catch (WebSocketException wsEx) when (wsEx.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely ||
                                                     wsEx.WebSocketErrorCode == WebSocketError.InvalidState)
                {
                    _logger.LogWarning(wsEx, "WebSocket connection closed prematurely or in invalid state. Reconnecting...");
                    HandleConnectionLost();
                    break;
                }
                catch (WebSocketException wsEx)
                {
                    _logger.LogError(wsEx, "WebSocket connection lost unexpectedly. Reconnecting...");
                    HandleConnectionLost();
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error in receive loop");
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is not ApiException)
        {
            _isConnected = false;
            _logger.LogError(ex, "Error listening to WebSocket messages");
        }
    }

    /// <summary>
    /// Processes incoming WebSocket message
    /// </summary>
    private void ProcessMessage(string json)
    {
        try
        {
            if (TryParseTicker(json, out var eventArgs))
            {
                OnPriceUpdateRaised(eventArgs);
                return;
            }

            LogNonTickerMessage(json);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing WebSocket message: {Message}", json);
        }
    }

    /// <summary>
    /// Parses a Binance <c>@ticker</c> stream frame into price update arguments.
    /// Prices may be JSON strings (<c>"b":"600.10"</c>) or JSON numbers.
    /// </summary>
    /// <param name="json">Raw text frame received from the socket.</param>
    /// <param name="args">Populated with asset, fiat, bid/ask and UTC event time when the method returns <c>true</c>; otherwise <c>null</c>.</param>
    /// <returns>
    /// <c>true</c> when the frame is a ticker with a symbol, bid and ask greater than zero and a positive event time;
    /// <c>false</c> for acknowledgements, error replies, invalid JSON, or tickers that fail these checks.
    /// </returns>
    public bool TryParseTicker(string json, [NotNullWhen(true)] out PriceUpdateEventArgs? args)
    {
        args = null;

        BinanceTickerMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<BinanceTickerMessage>(json, TickerJsonOptions);
        }
        catch (JsonException)
        {
            return false;
        }

        if (message == null || string.IsNullOrWhiteSpace(message.s))
            return false;

        if (message.b <= 0 || message.a <= 0 || message.E <= 0)
            return false;

        // Extract Asset and Fiat from the symbol
        var parsedPair = ParsePairKey(message.s);
        if (!parsedPair.HasValue)
            return false;

        var (asset, fiat) = parsedPair.Value;

        args = new PriceUpdateEventArgs
        {
            Asset = asset,
            Fiat = fiat,
            BuyPrice = message.b,
            SellPrice = message.a,
            UpdateTime = DateTimeOffset.FromUnixTimeMilliseconds(message.E).UtcDateTime
        };
        return true;
    }

    /// <summary>
    /// Logs a frame that is not a usable ticker: server errors as warnings, subscription acknowledgements
    /// at debug level, and anything else as a malformed message.
    /// </summary>
    private void LogNonTickerMessage(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Error parsing WebSocket JSON message: {Message}", json);
            return;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                _logger.LogWarning("Received malformed WebSocket message: {Message}", json);
                return;
            }

            if (root.TryGetProperty("error", out var error))
            {
                var code = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var codeElement)
                    ? codeElement.ToString()
                    : "unknown";
                var description = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("msg", out var msgElement)
                    ? msgElement.ToString()
                    : string.Empty;
                _logger.LogWarning("WebSocket server returned error {Code}: {Description}", code, description);
                return;
            }

            if (root.TryGetProperty("result", out _) || root.TryGetProperty("id", out _))
            {
                _logger.LogDebug("Received WebSocket acknowledgement");
                return;
            }

            _logger.LogWarning("Received malformed WebSocket message: {Message}", json);
        }
    }

    /// <summary>
    /// Represents a simplified Binance ticker message for deserialization.
    /// </summary>
    private class BinanceTickerMessage
    {
        public string s { get; set; } = string.Empty; // Symbol
        public decimal b { get; set; } // Best bid price
        public decimal a { get; set; } // Best ask price
        public long E { get; set; } // Event time in milliseconds
    }

    /// <summary>
    /// Sends a message through the WebSocket
    /// </summary>
    private async Task SendMessageAsync(string message)
    {
        try
        {
            if (!IsConnected)
                throw new InvalidOperationException("WebSocket is not connected");

            var bytes = Encoding.UTF8.GetBytes(message);
            await _webSocket.SendAsync(
                new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true,
                _cancellationTokenSource!.Token);
        }
        catch (Exception ex) when (ex is not ApiException)
        {
            _logger.LogError(ex, "Error sending WebSocket message");
            throw new ApiException("Failed to send WebSocket message", ex);
        }
    }

    /// <summary>
    /// Raises the price update event
    /// </summary>
    protected virtual void OnPriceUpdateRaised(PriceUpdateEventArgs args)
    {
        OnPriceUpdate?.Invoke(this, args);
    }

    // Known quote currencies, longer suffixes first so they win over 3-char fallback
    private static readonly string[] KnownQuoteSuffixes = ["USDT", "BUSD", "DAI", "EUR", "RUB", "GBP"];

    private (string Asset, string Fiat)? ParsePairKey(string pairKey)
    {
        var symbol = pairKey.ToUpperInvariant();

        foreach (var suffix in KnownQuoteSuffixes)
        {
            // Trim the suffix from the end only; Replace would also corrupt
            // assets that contain the quote code (e.g. EURSEUR -> S)
            if (symbol.Length > suffix.Length && symbol.EndsWith(suffix, StringComparison.Ordinal))
                return (symbol[..^suffix.Length], suffix);
        }

        // Fallback: assume the last 3 characters are the fiat code
        if (symbol.Length > DefaultFiatCodeLength)
            return (symbol[..^DefaultFiatCodeLength], symbol[^DefaultFiatCodeLength..]);

        _logger.LogWarning("Could not parse asset and fiat from pair key: {PairKey}", pairKey);
        return null;
    }

    public void Dispose()
    {
        try
        {
            // Stop reconnect attempts first, so the reconnect task finishes promptly
            _lifetimeCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed; nothing left to cancel
        }

        try
        {
            // Cancel the cancellation token to stop the receive loop
            _cancellationTokenSource?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed; nothing left to cancel
        }

        // Wait for receive loop to complete if it's running
        try
        {
            if (_receiveLoopTask != null && !_receiveLoopTask.IsCompleted)
            {
                // Give it a moment to complete gracefully
                if (!_receiveLoopTask.Wait(ReceiveLoopShutdownTimeout))
                {
                    _logger.LogWarning("Receive loop did not complete gracefully within timeout");
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error waiting for receive loop to complete");
        }

        // Wait for an in-flight reconnect loop; it exits as soon as the lifetime token is cancelled
        try
        {
            if (_reconnectTask != null && !_reconnectTask.IsCompleted)
            {
                if (!_reconnectTask.Wait(ReceiveLoopShutdownTimeout))
                {
                    _logger.LogWarning("Reconnect loop did not complete within timeout");
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error waiting for reconnect loop to complete");
        }

        _webSocket?.Dispose();
        _webSocket = null;

        _cancellationTokenSource?.Dispose();
        _cancellationTokenSource = null;

        _lifetimeCts?.Dispose();
        _lifetimeCts = null;

        GC.SuppressFinalize(this);
    }
}
