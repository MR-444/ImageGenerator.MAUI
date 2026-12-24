using Microsoft.Extensions.Logging;

namespace ImageGenerator.MAUI.Infrastructure.Services;

/// <summary>
/// Debounced single-key writer shared by the API/Pollinations token stores (SecureStorage)
/// and UiStateStore's prompt persistence (Preferences, via the injected writer).
/// Schedule() can be called freely on every keystroke; only the last value within the
/// debounce window is persisted. The CTS swap is locked so concurrent callers can't
/// observe a half-disposed source (the token-store call-sites are UI-thread today, but
/// the lock is cheap defense in depth and the multi-thread test pins the contract).
///
/// The writer is injected (defaults to SecureStorage.Default.SetAsync) so unit tests
/// can verify debounce + race semantics without touching the real platform storage.
/// </summary>
internal sealed class DebouncedSecureStorageWriter
{
    private readonly string _key;
    private readonly TimeSpan _delay;
    private readonly ILogger _logger;
    private readonly Func<string, string, Task> _writer;
    private readonly object _lock = new();
    private CancellationTokenSource? _cts;
    private string? _pending;
    // Bumped by every Schedule and Flush. A delayed write runs only while its own number is current.
    private long _generation;
    // Writes and removals run one after the other in the order they were asked for, so a slow write
    // can never land on top of a later one. Never faults.
    private Task _queue = Task.CompletedTask;
    // How long an operation waits for the one before it. A store that hangs on one write must not
    // block every later one; shorter than FlushTimeout, so a last write still gets its turn.
    private static readonly TimeSpan PredecessorTimeout = TimeSpan.FromSeconds(2);
    // Longest time closing the app waits for a store that does not answer.
    private static readonly TimeSpan FlushTimeout = TimeSpan.FromSeconds(3);

    public DebouncedSecureStorageWriter(
        string key,
        TimeSpan delay,
        ILogger logger,
        Func<string, string, Task>? writer = null)
    {
        _key = key ?? throw new ArgumentNullException(nameof(key));
        _delay = delay;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _writer = writer ?? ((k, v) => SecureStorage.Default.SetAsync(k, v));
    }

    public void Schedule(string value)
    {
        CancellationToken token;
        long generation;
        lock (_lock)
        {
            generation = ++_generation;
            _cts?.Cancel();
            _cts?.Dispose();

            if (string.IsNullOrEmpty(value))
            {
                _cts = null;
                _pending = null;
                return;
            }

            _cts = new CancellationTokenSource();
            _pending = value;
            token = _cts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_delay, token);
                // Cancellation cannot stop a delay that already elapsed, so check again. The writer
                // starts under the lock: a caller that clears the value and then writes the store
                // itself cannot be overtaken by a synchronous writer.
                Task<bool> write;
                lock (_lock)
                {
                    if (generation != _generation) return;
                    write = Enqueue("Set", () => _writer(_key, value));
                }
                if (!await write) return;
                lock (_lock)
                {
                    // Only clear if no newer Schedule replaced it meanwhile.
                    if (generation == _generation) _pending = null;
                }
            }
            catch (OperationCanceledException)
            {
                // Superseded by a later Schedule — drop silently.
            }
        }, token);
    }

    /// <summary>
    /// Drops a pending value and removes the stored one. A write that is already running cannot be
    /// stopped and would bring the value back, so the removal is repeated after it. The result is that
    /// of the last removal: false when the store refused and still holds the value.
    /// </summary>
    public Task<bool> RemoveAsync(Action remove)
    {
        Schedule(string.Empty);
        lock (_lock)
        {
            if (!_queue.IsCompleted) _ = RunAsync(Task.CompletedTask, "Remove", RemoveNow);
            return Enqueue("Remove", RemoveNow);
        }

        Task RemoveNow()
        {
            remove();
            return Task.CompletedTask;
        }
    }

    // Call under the lock. Runs at once, on this thread, when nothing is running.
    private Task<bool> Enqueue(string operation, Func<Task> action)
    {
        var run = RunAsync(_queue, operation, action);
        _queue = run;
        return run;
    }

    /// <summary>False when the store refused, which is also logged.</summary>
    private async Task<bool> RunAsync(Task previous, string operation, Func<Task> action)
    {
        if (!previous.IsCompleted)
            await Task.WhenAny(previous, Task.Delay(PredecessorTimeout)).ConfigureAwait(false);
        try
        {
            await action().ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SecureStorage.{Op} failed", operation);
            return false;
        }
    }

    /// <summary>
    /// Shutdown path: cancel the timer, write whatever is still pending, and block until every
    /// started write and removal has finished. Without this, a value scheduled within the debounce
    /// window of app close (paste-and-quit) never reaches storage. Racing an in-flight timer write
    /// at worst writes the same value twice.
    /// </summary>
    public void Flush()
    {
        Task queue;
        lock (_lock)
        {
            _generation++;
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
            if (_pending is { } value) _ = Enqueue("Flush", () => _writer(_key, value));
            _pending = null;
            queue = _queue;
        }

        if (!queue.Wait(FlushTimeout))
            _logger.LogWarning("SecureStorage did not finish within {Timeout} while closing", FlushTimeout);
    }
}
