using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace CraftingOptimizer;

/// <summary>
/// Runs one plan at a time on the UI thread, a slice per frame. The game's caches and translations are not known to be
/// safe on another thread. Asking for something else drops the running plan, so a stale result can never arrive.
/// </summary>
internal sealed class PlannerSession
{
    private object? _key;
    private IEnumerator<PlannerResult?>? _steps;

    public PlannerResult? Result { get; private set; }

    public bool Running => _steps != null;

    /// <summary>Keeps a finished or running plan for the same inputs; otherwise starts over.</summary>
    public void Request(object key, Func<IEnumerable<PlannerResult?>> plan)
    {
        if (key.Equals(_key) && (Running || Result != null)) return;
        Cancel();
        _key = key;
        _steps = plan().GetEnumerator();
    }

    /// <summary>Works until the budget is spent, at least one slice. True when the result has just arrived.</summary>
    public bool Step(double budgetMs)
    {
        if (_steps == null) return false;
        long start = Stopwatch.GetTimestamp();
        do
        {
            bool more;
            try
            {
                more = _steps.MoveNext();
            }
            catch
            {
                Cancel();
                throw;
            }
            if (!more || _steps.Current != null)
            {
                Result = _steps.Current;
                _steps.Dispose();
                _steps = null;
                return true;
            }
        }
        while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < budgetMs);
        return false;
    }

    public void Cancel()
    {
        _steps?.Dispose();
        _steps = null;
        _key = null;
        Result = null;
    }
}

/// <summary>Open windows, oldest first. The newest is drawn on top and closes first.</summary>
internal sealed class WindowStack<T> where T : class
{
    private readonly List<T> _open = new();

    public IReadOnlyList<T> Open => _open;

    public T? Top => _open.Count == 0 ? null : _open[^1];

    public void Raise(T window)
    {
        _open.Remove(window);
        _open.Add(window);
    }

    public void Remove(T window) => _open.Remove(window);
}
