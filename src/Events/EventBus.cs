#nullable enable
namespace BinanceP2pMonitor.Events;

/// <summary>
/// In-memory event bus implementation with pub-sub pattern
/// </summary>
public class EventBus : IEventBus, IDisposable
{
    private readonly Dictionary<Type, List<Delegate>> _subscribers = new();
    private readonly ReaderWriterLockSlim _lock = new();
    private readonly ILogger<EventBus> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="EventBus"/> class
    /// </summary>
    /// <param name="logger">Logger used for subscription, publishing and handler error diagnostics</param>
    public EventBus(ILogger<EventBus> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Publishes an event to all handlers subscribed to <typeparamref name="TEvent"/> at the time of the call.
    /// Handlers run concurrently and each is awaited in isolation: a handler that throws, synchronously or
    /// after an await, is logged with the event type and id and does not affect other handlers or the caller.
    /// </summary>
    /// <typeparam name="TEvent">Type of the event being published</typeparam>
    /// <param name="event">Event to publish</param>
    /// <param name="ct">Cancellation token passed to every handler</param>
    /// <returns>A task that completes when all handlers have completed</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="event"/> is null</exception>
    /// <exception cref="OperationCanceledException">Thrown when a handler is cancelled by <paramref name="ct"/></exception>
    public async Task PublishAsync<TEvent>(TEvent @event, CancellationToken ct = default) where TEvent : IEvent
    {
        if (@event is null)
            throw new ArgumentNullException(nameof(@event), $"Event of type {typeof(TEvent).Name} cannot be null");

        var eventType = typeof(TEvent);
        List<Delegate> handlersSnapshot;

        _lock.EnterReadLock();
        try
        {
            if (!_subscribers.TryGetValue(eventType, out var handlers))
            {
                _logger.LogDebug("No subscribers for event type: {EventType}", eventType.Name);
                return;
            }

            // Fix: Copy handlers to avoid holding the read lock during async execution
            handlersSnapshot = handlers.ToList();
        }
        finally
        {
            _lock.ExitReadLock();
        }

        _logger.LogInformation("Publishing event: {EventType} ({EventId})", @event.EventType, @event.EventId);

        var tasks = new List<Task>(handlersSnapshot.Count);
        foreach (var handler in handlersSnapshot.Cast<Func<TEvent, CancellationToken, Task>>())
        {
            tasks.Add(InvokeHandlerAsync(handler, @event, ct));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <summary>
    /// Awaits a single handler, logging any failure it raises. Only cancellation of <paramref name="ct"/> escapes.
    /// </summary>
    private async Task InvokeHandlerAsync<TEvent>(Func<TEvent, CancellationToken, Task> handler, TEvent @event, CancellationToken ct) where TEvent : IEvent
    {
        try
        {
            await handler(@event, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Event handler failed for {EventType} ({EventId})", @event.EventType, @event.EventId);
        }
    }

    /// <summary>
    /// Publishes multiple events concurrently, each through <see cref="PublishAsync{TEvent}"/>
    /// </summary>
    /// <typeparam name="TEvent">Type of the events being published</typeparam>
    /// <param name="events">Events to publish</param>
    /// <param name="ct">Cancellation token passed to every handler</param>
    /// <returns>A task that completes when all events have been published</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="events"/> is null</exception>
    public async Task PublishManyAsync<TEvent>(IEnumerable<TEvent> events, CancellationToken ct = default) where TEvent : IEvent
    {
        ArgumentNullException.ThrowIfNull(events);

        var eventList = events.ToList();
        _logger.LogInformation("Publishing {Count} events", eventList.Count);

        var tasks = eventList.Select(@event => PublishAsync(@event, ct));
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <summary>
    /// Registers a handler for events of type <typeparamref name="TEvent"/>.
    /// Subscribing a handler that is already registered for the type is ignored, so it is invoked once per publish.
    /// Handlers are compared by delegate equality (same target and method).
    /// </summary>
    /// <typeparam name="TEvent">Type of the event to handle</typeparam>
    /// <param name="handler">Handler invoked for each published event of this type</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="handler"/> is null</exception>
    public void Subscribe<TEvent>(Func<TEvent, CancellationToken, Task> handler) where TEvent : IEvent
    {
        ArgumentNullException.ThrowIfNull(handler);

        var eventType = typeof(TEvent);
        _lock.EnterWriteLock();
        try
        {
            if (!_subscribers.TryGetValue(eventType, out var handlers))
            {
                handlers = new List<Delegate>();
                _subscribers[eventType] = handlers;
            }

            if (handlers.Contains(handler))
            {
                _logger.LogDebug("Handler already subscribed to event type: {EventType}; ignoring duplicate", eventType.Name);
                return;
            }

            handlers.Add(handler);
            _logger.LogDebug("Subscribed to event type: {EventType}", eventType.Name);
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Removes a previously registered handler for events of type <typeparamref name="TEvent"/>
    /// </summary>
    /// <typeparam name="TEvent">Type of the event the handler was registered for</typeparam>
    /// <param name="handler">Handler instance to remove; no effect if it was not subscribed</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="handler"/> is null</exception>
    public void Unsubscribe<TEvent>(Func<TEvent, CancellationToken, Task> handler) where TEvent : IEvent
    {
        ArgumentNullException.ThrowIfNull(handler);

        var eventType = typeof(TEvent);
        _lock.EnterWriteLock();
        try
        {
            if (_subscribers.TryGetValue(eventType, out var handlers))
            {
                handlers.Remove(handler);
                if (!handlers.Any())
                    _subscribers.Remove(eventType);

                _logger.LogDebug("Unsubscribed from event type: {EventType}", eventType.Name);
            }
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Releases the lock used to guard the subscriber registry. Subsequent calls to
    /// <see cref="Subscribe{TEvent}"/>, <see cref="Unsubscribe{TEvent}"/> or <see cref="PublishAsync{TEvent}"/>
    /// throw <see cref="ObjectDisposedException"/>.
    /// </summary>
    public void Dispose()
    {
        _lock.Dispose();
    }
}
