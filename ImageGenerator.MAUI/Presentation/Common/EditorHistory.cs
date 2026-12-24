namespace ImageGenerator.MAUI.Presentation.Common;

/// <summary>
/// Undo/redo over immutable snapshots. The owner records the state after each change. Changes with
/// the same key in quick succession (typing in one field, a held arrow key) become one step, and so
/// does everything between <see cref="BeginStep"/> and <see cref="EndStep"/>.
/// </summary>
public sealed class EditorHistory<T>(T initial, Func<DateTime>? clock = null) where T : class, IEquatable<T>
{
    public const int MaxSteps = 100;

    /// <summary>A pause longer than this starts a new step.</summary>
    public static readonly TimeSpan MergeWindow = TimeSpan.FromSeconds(1);

    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);
    private readonly LinkedList<T> _undo = [];
    private readonly Stack<T> _redo = [];
    private object? _lastKey;
    private DateTime _lastChange;
    private int _openSteps;
    private bool _stepRecorded;

    public T Current { get; private set; } = initial;

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    /// <summary>Forgets every step and starts from this state.</summary>
    public void Reset(T state)
    {
        _undo.Clear();
        _redo.Clear();
        _lastKey = null;
        Current = state;
    }

    /// <summary>Replaces the current state by an equal one that differs in what equality ignores.</summary>
    public void Refresh(T state) => Current = state;

    /// <param name="next">The state after the change. An unchanged state is ignored.</param>
    /// <param name="key">What was changed. Null never merges with the change before.</param>
    public void Record(T next, object? key = null)
    {
        if (next.Equals(Current)) return;

        var now = _clock();
        var merges = _openSteps > 0
            ? _stepRecorded
            : key is not null && key.Equals(_lastKey) && now - _lastChange <= MergeWindow;
        if (!merges)
        {
            _undo.AddLast(Current);
            if (_undo.Count > MaxSteps) _undo.RemoveFirst();
        }

        _redo.Clear();
        _stepRecorded = true;
        if (_openSteps == 0) _lastKey = key;
        _lastChange = now;
        Current = next;
        if (_openSteps == 0) DropEmptyStep();
    }

    /// <summary>Everything recorded until the matching <see cref="EndStep"/> is one step. Nests.</summary>
    /// <param name="key">Lets the whole step merge with the one before it, as in <see cref="Record"/>.</param>
    public void BeginStep(object? key = null)
    {
        if (_openSteps++ > 0) return;
        _stepRecorded = key is not null && key.Equals(_lastKey) && _clock() - _lastChange <= MergeWindow;
        _lastKey = key;
    }

    public void EndStep()
    {
        if (_openSteps == 0 || --_openSteps > 0) return;
        DropEmptyStep();
    }

    // A drag that ends where it began, or a typed letter taken back, changed nothing.
    private void DropEmptyStep()
    {
        if (_undo.Last is not { } last || !last.Value.Equals(Current)) return;
        _undo.RemoveLast();
        _lastKey = null;
    }

    /// <summary>The state to go back to, or null when there is none.</summary>
    public T? Undo()
    {
        if (_openSteps > 0 || _undo.Last is not { } last) return null;
        _undo.RemoveLast();
        _redo.Push(Current);
        _lastKey = null;
        return Current = last.Value;
    }

    public T? Redo()
    {
        if (_openSteps > 0 || _redo.Count == 0) return null;
        _undo.AddLast(Current);
        _lastKey = null;
        return Current = _redo.Pop();
    }
}
