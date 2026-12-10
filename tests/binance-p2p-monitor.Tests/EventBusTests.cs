#nullable enable
using System.Collections.Concurrent;
using BinanceP2pMonitor.Events;
using Microsoft.Extensions.Logging;

namespace BinanceP2pMonitor.Tests;

/// <summary>
/// Contains unit tests for the in-memory <see cref="EventBus"/> implementation.
/// </summary>
public class EventBusTests : IDisposable
{
    private readonly Mock<ILogger<EventBus>> _loggerMock;
    private readonly EventBus _bus;

    public EventBusTests()
    {
        _loggerMock = new Mock<ILogger<EventBus>>();
        _bus = new EventBus(_loggerMock.Object);
    }

    public void Dispose()
    {
        _bus.Dispose();
    }

    #region PublishAsync Tests

    /// <summary>
    /// Verifies that publishing with no subscribers completes without error.
    /// </summary>
    [Fact]
    public async Task PublishAsync_WithNoSubscribers_CompletesWithoutError()
    {
        // Arrange
        var evt = new TestEvent();

        // Act
        await _bus.PublishAsync(evt);

        // Assert
        VerifyLog(LogLevel.Debug, "No subscribers for event type", Times.Once());
    }

    /// <summary>
    /// Verifies that every subscriber of the event type is invoked once per publish.
    /// </summary>
    [Fact]
    public async Task PublishAsync_WithMultipleSubscribers_InvokesEachHandler()
    {
        // Arrange
        var handlers = Enumerable.Range(0, 3).Select(_ => new CountingHandler()).ToList();
        foreach (var handler in handlers)
        {
            _bus.Subscribe<TestEvent>(handler.HandleAsync);
        }

        // Act
        await _bus.PublishAsync(new TestEvent());

        // Assert
        handlers.Should().OnlyContain(h => h.Count == 1);
    }

    /// <summary>
    /// Verifies that a handler throwing synchronously is logged and does not stop other handlers or the caller.
    /// </summary>
    [Fact]
    public async Task PublishAsync_WhenHandlerThrowsSynchronously_LogsAndOtherHandlersStillRun()
    {
        // Arrange
        var evt = new TestEvent();
        var survivor = new CountingHandler();
        _bus.Subscribe<TestEvent>((e, ct) => { throw new InvalidOperationException("sync failure"); });
        _bus.Subscribe<TestEvent>(survivor.HandleAsync);

        // Act
        var act = () => _bus.PublishAsync(evt);

        // Assert
        await act.Should().NotThrowAsync();
        survivor.Count.Should().Be(1);
        VerifyLog(LogLevel.Error, $"TestEvent ({evt.EventId})", Times.Once());
    }

    /// <summary>
    /// Verifies that a handler faulting after an await is logged, other handlers still complete,
    /// and PublishAsync does not throw.
    /// </summary>
    [Fact]
    public async Task PublishAsync_WhenHandlerFaultsAfterAwait_OtherHandlersCompleteAndPublishDoesNotThrow()
    {
        // Arrange
        var evt = new TestEvent();
        var survivor = new CountingHandler();
        _bus.Subscribe<TestEvent>(async (e, ct) =>
        {
            await Task.Yield();
            throw new InvalidOperationException("async failure");
        });
        _bus.Subscribe<TestEvent>(survivor.HandleAsync);

        // Act
        var act = () => _bus.PublishAsync(evt);

        // Assert
        await act.Should().NotThrowAsync();
        survivor.Count.Should().Be(1);
        VerifyLog(LogLevel.Error, $"TestEvent ({evt.EventId})", Times.Once());
    }

    /// <summary>
    /// Verifies that cancellation of the supplied token propagates to the publisher.
    /// </summary>
    [Fact]
    public async Task PublishAsync_WhenTokenCancelled_PropagatesOperationCanceledException()
    {
        // Arrange
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        _bus.Subscribe<TestEvent>(async (e, ct) => await Task.Delay(Timeout.Infinite, ct));

        // Act
        var act = () => _bus.PublishAsync(new TestEvent(), cts.Token);

        // Assert
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    #endregion

    #region Subscribe / Unsubscribe Tests

    /// <summary>
    /// Verifies that subscribing the same handler twice results in a single invocation per publish.
    /// </summary>
    [Fact]
    public async Task Subscribe_SameHandlerTwice_InvokesHandlerOnce()
    {
        // Arrange
        var handler = new CountingHandler();
        _bus.Subscribe<TestEvent>(handler.HandleAsync);
        _bus.Subscribe<TestEvent>(handler.HandleAsync);

        // Act
        await _bus.PublishAsync(new TestEvent());

        // Assert
        handler.Count.Should().Be(1);
    }

    /// <summary>
    /// Verifies that Unsubscribe removes the handler so it is no longer invoked.
    /// </summary>
    [Fact]
    public async Task Unsubscribe_RemovesHandler()
    {
        // Arrange
        var handler = new CountingHandler();
        _bus.Subscribe<TestEvent>(handler.HandleAsync);

        // Act
        _bus.Unsubscribe<TestEvent>(handler.HandleAsync);
        await _bus.PublishAsync(new TestEvent());

        // Assert
        handler.Count.Should().Be(0);
    }

    /// <summary>
    /// Verifies that removing the last handler of a type removes the type entry, so later publishes
    /// take the no-subscribers path.
    /// </summary>
    [Fact]
    public async Task Unsubscribe_LastHandler_RemovesTypeEntry()
    {
        // Arrange
        var first = new CountingHandler();
        var second = new CountingHandler();
        _bus.Subscribe<TestEvent>(first.HandleAsync);
        _bus.Subscribe<TestEvent>(second.HandleAsync);
        _bus.Unsubscribe<TestEvent>(first.HandleAsync);
        _bus.Unsubscribe<TestEvent>(second.HandleAsync);

        // Act
        await _bus.PublishAsync(new TestEvent());

        // Assert
        VerifyLog(LogLevel.Debug, "No subscribers for event type", Times.Once());
    }

    #endregion

    #region Concurrency Tests

    /// <summary>
    /// Verifies that concurrent Subscribe and Publish calls from several threads neither throw nor lose handlers.
    /// </summary>
    [Fact]
    public async Task SubscribeAndPublish_FromConcurrentThreads_DoNotLoseHandlers()
    {
        // Arrange
        const int threadCount = 8;
        const int iterations = 50;
        var handlers = new ConcurrentBag<CountingHandler>();

        // Act
        var workers = Enumerable.Range(0, threadCount).Select(t => Task.Run(async () =>
        {
            for (var i = 0; i < iterations; i++)
            {
                if (t % 2 == 0)
                {
                    var handler = new CountingHandler();
                    handlers.Add(handler);
                    _bus.Subscribe<TestEvent>(handler.HandleAsync);
                }
                else
                {
                    await _bus.PublishAsync(new TestEvent());
                }
            }
        }));
        await Task.WhenAll(workers);

        var before = handlers.ToDictionary(h => h, h => h.Count);
        await _bus.PublishAsync(new TestEvent());

        // Assert
        handlers.Should().HaveCount(threadCount / 2 * iterations);
        handlers.Should().OnlyContain(h => h.Count == before[h] + 1);
    }

    #endregion

    private void VerifyLog(LogLevel level, string fragment, Times times)
    {
        _loggerMock.Verify(
            x => x.Log(
                level,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, t) => v.ToString()!.Contains(fragment, StringComparison.Ordinal)),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            times);
    }

    private sealed class TestEvent : DomainEvent
    {
        public override string EventType => nameof(TestEvent);
    }

    /// <summary>
    /// Handler that counts its invocations. Each instance is a distinct delegate target.
    /// </summary>
    private sealed class CountingHandler
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public async Task HandleAsync(TestEvent @event, CancellationToken ct)
        {
            await Task.Yield();
            Interlocked.Increment(ref _count);
        }
    }
}
