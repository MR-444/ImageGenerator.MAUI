using FluentAssertions;
using ImageGenerator.MAUI.Infrastructure.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.Collections.Concurrent;

namespace ImageGenerator.MAUI.Tests.Infrastructure.Services;

public class DebouncedSecureStorageWriterTests
{
    // 50 ms keeps the test fast while still being a real (non-mocked) debounce
    // window. The waits below add comfortable slack so a slow CI runner doesn't
    // race the await.
    private static readonly TimeSpan DebounceDelay = TimeSpan.FromMilliseconds(50);
    private const int WaitPastDelayMs = 250;

    [Fact]
    public async Task Schedule_SingleValue_WritesAfterDebounceWindow()
    {
        var writes = new ConcurrentBag<(string Key, string Value)>();
        var sut = new DebouncedSecureStorageWriter(
            "k", DebounceDelay, NullLogger.Instance,
            (k, v) => { writes.Add((k, v)); return Task.CompletedTask; });

        sut.Schedule("hello");
        await Task.Delay(WaitPastDelayMs);

        writes.Should().ContainSingle()
            .Which.Should().Be(("k", "hello"));
    }

    [Fact]
    public async Task Schedule_RapidBurst_OnlyLastValueIsWritten()
    {
        // Debounce contract: a 10-keystroke paste must collapse to a single write of
        // the last value. If the cancellation chain ever breaks, this fails because
        // multiple intermediate writes will land.
        var writes = new ConcurrentBag<(string Key, string Value)>();
        var sut = new DebouncedSecureStorageWriter(
            "k", DebounceDelay, NullLogger.Instance,
            (k, v) => { writes.Add((k, v)); return Task.CompletedTask; });

        for (var i = 0; i < 10; i++)
        {
            sut.Schedule($"value-{i}");
        }
        await Task.Delay(WaitPastDelayMs);

        writes.Should().ContainSingle()
            .Which.Should().Be(("k", "value-9"));
    }

    [Fact]
    public async Task Schedule_EmptyString_DoesNotWrite()
    {
        // Empty value is the "user cleared the field" path; the original stores
        // explicitly returned without scheduling a write. Preserve that.
        var writes = new ConcurrentBag<(string Key, string Value)>();
        var sut = new DebouncedSecureStorageWriter(
            "k", DebounceDelay, NullLogger.Instance,
            (k, v) => { writes.Add((k, v)); return Task.CompletedTask; });

        sut.Schedule(string.Empty);
        await Task.Delay(WaitPastDelayMs);

        writes.Should().BeEmpty();
    }

    [Fact]
    public async Task Schedule_EmptyAfterPendingValue_CancelsPendingWrite()
    {
        // A user typing then clearing should not leave the typed value queued.
        var writes = new ConcurrentBag<(string Key, string Value)>();
        var sut = new DebouncedSecureStorageWriter(
            "k", DebounceDelay, NullLogger.Instance,
            (k, v) => { writes.Add((k, v)); return Task.CompletedTask; });

        sut.Schedule("typed");
        sut.Schedule(string.Empty);
        await Task.Delay(WaitPastDelayMs);

        writes.Should().BeEmpty();
    }

    [Fact]
    public async Task Schedule_BurstFromManyThreads_NoExceptionAndOneFinalWrite()
    {
        // The race fix the lock guards against: 200 concurrent Schedule() calls
        // from a Parallel.For. Without the lock, two threads can observe a
        // disposed-but-not-yet-replaced CTS and trigger ObjectDisposedException
        // from Cancel() — which currently escapes nowhere (no outer try/catch in
        // Persist call-sites). With the lock, exactly one final task survives.
        var writes = new ConcurrentBag<(string Key, string Value)>();
        var sut = new DebouncedSecureStorageWriter(
            "k", DebounceDelay, NullLogger.Instance,
            (k, v) => { writes.Add((k, v)); return Task.CompletedTask; });

        var exceptions = new ConcurrentBag<Exception>();
        Parallel.For(0, 200, i =>
        {
            try { sut.Schedule($"v{i}"); }
            catch (Exception ex) { exceptions.Add(ex); }
        });
        await Task.Delay(WaitPastDelayMs);

        exceptions.Should().BeEmpty("the lock must serialize the CTS swap");
        writes.Count.Should().BeLessThanOrEqualTo(1,
            "debounce should collapse the entire burst to at most one final write");
    }

    [Fact]
    public async Task Schedule_WriterThrows_LoggerReceivesWarning()
    {
        // SecureStorage failures are non-actionable; the contract is "log + carry on".
        var logger = new Mock<ILogger>();
        var sut = new DebouncedSecureStorageWriter(
            "k", DebounceDelay, logger.Object,
            (_, _) => throw new InvalidOperationException("boom"));

        sut.Schedule("trigger");
        await Task.Delay(WaitPastDelayMs);

        logger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.Is<Exception>(ex => ex is InvalidOperationException),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public async Task Flush_WritesPendingValueImmediately()
    {
        // Shutdown contract: a value still inside the debounce window must reach the
        // store synchronously when Flush is called (the app-close path).
        var writes = new ConcurrentBag<(string Key, string Value)>();
        var sut = new DebouncedSecureStorageWriter(
            "k", TimeSpan.FromMinutes(5), NullLogger.Instance,
            (k, v) => { writes.Add((k, v)); return Task.CompletedTask; });

        sut.Schedule("about-to-close");
        sut.Flush();

        writes.Should().ContainSingle()
            .Which.Should().Be(("k", "about-to-close"));

        // And the flushed value must not land a second time via the (cancelled) timer.
        await Task.Delay(WaitPastDelayMs);
        writes.Should().ContainSingle();
    }

    [Fact]
    public void Flush_WithoutPending_DoesNothing()
    {
        var writes = new ConcurrentBag<(string Key, string Value)>();
        var sut = new DebouncedSecureStorageWriter(
            "k", DebounceDelay, NullLogger.Instance,
            (k, v) => { writes.Add((k, v)); return Task.CompletedTask; });

        sut.Flush();

        writes.Should().BeEmpty();
    }

    [Fact]
    public void Flush_AfterEmptySchedule_DoesNothing()
    {
        // Forget()/clear path: Schedule("") cancels the pending value, so a later
        // shutdown Flush must NOT resurrect it.
        var writes = new ConcurrentBag<(string Key, string Value)>();
        var sut = new DebouncedSecureStorageWriter(
            "k", TimeSpan.FromMinutes(5), NullLogger.Instance,
            (k, v) => { writes.Add((k, v)); return Task.CompletedTask; });

        sut.Schedule("typed");
        sut.Schedule(string.Empty);
        sut.Flush();

        writes.Should().BeEmpty();
    }

    [Fact]
    public async Task Schedule_EmptyWhileAWriteIsInFlight_ReturnsOnlyAfterThatWrite()
    {
        // UiStateStore clears with Schedule("") and then writes the store itself. The delayed
        // write must not land after that and bring the cleared prompt back.
        var stored = string.Empty;
        using var writeStarted = new ManualResetEventSlim();
        using var letWriteFinish = new ManualResetEventSlim();
        var sut = new DebouncedSecureStorageWriter(
            "k", TimeSpan.FromMilliseconds(1), NullLogger.Instance,
            (_, v) =>
            {
                writeStarted.Set();
                letWriteFinish.Wait(TimeSpan.FromSeconds(10));
                Volatile.Write(ref stored, v);
                return Task.CompletedTask;
            });

        sut.Schedule("typed");
        writeStarted.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        var clear = Task.Run(() =>
        {
            sut.Schedule(string.Empty);
            Volatile.Write(ref stored, "cleared");
        });
        await Task.Delay(DebounceDelay);
        letWriteFinish.Set();
        await clear;
        await Task.Delay(DebounceDelay);

        Volatile.Read(ref stored).Should().Be("cleared");
    }

    [Fact]
    public async Task Schedule_EmptyAfterTheDelayElapsed_DropsTheWaitingWrite()
    {
        // A flush runs the store callback before any other write may start. "typed" is scheduled inside
        // it, so its delay elapses while it has to wait, and cancelling the timer no longer reaches it.
        var writes = new ConcurrentQueue<string>();
        DebouncedSecureStorageWriter sut = null!;
        sut = new DebouncedSecureStorageWriter(
            "k", DebounceDelay, NullLogger.Instance,
            (_, v) =>
            {
                writes.Enqueue(v);
                if (v != "first") return Task.CompletedTask;
                sut.Schedule("typed");
                Thread.Sleep(WaitPastDelayMs);
                sut.Schedule(string.Empty);
                return Task.CompletedTask;
            });

        sut.Schedule("first");
        sut.Flush();
        await Task.Delay(WaitPastDelayMs);

        writes.Should().Equal("first");
    }

    [Fact]
    public async Task Flush_AfterCompletedWrite_DoesNotDuplicate()
    {
        // Once the timer has fired and written, a later Flush has nothing pending.
        var writes = new ConcurrentBag<(string Key, string Value)>();
        var sut = new DebouncedSecureStorageWriter(
            "k", DebounceDelay, NullLogger.Instance,
            (k, v) => { writes.Add((k, v)); return Task.CompletedTask; });

        sut.Schedule("settled");
        await Task.Delay(WaitPastDelayMs);
        sut.Flush();

        writes.Should().ContainSingle();
    }

    [Fact]
    public async Task Schedule_SupersededValue_DoesNotLogCancellation()
    {
        // OCE on the inner Task.Delay is the normal debounce path on every keystroke
        // after the first. The catch must swallow it silently — logging here would
        // flood the log with one warning per keystroke.
        var logger = new Mock<ILogger>();
        var sut = new DebouncedSecureStorageWriter(
            "k", DebounceDelay, logger.Object,
            (_, _) => Task.CompletedTask);

        sut.Schedule("first");
        sut.Schedule("second");
        await Task.Delay(WaitPastDelayMs);

        logger.Verify(
            l => l.Log(
                It.IsAny<LogLevel>(),
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Never);
    }
}
