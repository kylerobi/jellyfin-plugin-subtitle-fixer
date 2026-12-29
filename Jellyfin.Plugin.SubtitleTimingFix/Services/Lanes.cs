namespace Jellyfin.Plugin.SubtitleTimingFix.Services;

/// <summary>
/// Lets a limited number of subtitles be worked on at the same time, and never the same file twice. The limit can change at
/// any moment; what is already running then finishes.
/// </summary>
public sealed class Lanes(Func<int> limit)
{
    private readonly Lock _lock = new();
    private readonly List<Waiter> _waiting = [];
    private readonly HashSet<string> _files = new(StringComparer.Ordinal);
    private int _running;
    private bool _alone;

    /// <summary>Gets how many are running now.</summary>
    public int Running
    {
        get
        {
            lock (_lock)
            {
                return _running;
            }
        }
    }

    /// <summary>Waits for a turn. Dispose the result when done.</summary>
    /// <param name="file">The file that is worked on, or null for work that has to run without any other.</param>
    /// <param name="first">Goes before others that are waiting, because a person is waiting for it.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    public async Task<IDisposable> EnterAsync(string? file, bool first, CancellationToken cancellationToken)
    {
        var waiter = new Waiter(file);
        lock (_lock)
        {
            var place = first ? _waiting.FindIndex(w => !w.First) : -1;
            waiter.First = first;
            _waiting.Insert(place < 0 ? _waiting.Count : place, waiter);
            Next();
        }

        using (cancellationToken.Register(() => Forget(waiter, cancellationToken)))
        {
            await waiter.Turn.Task.ConfigureAwait(false);
        }

        return new Lane(this, file);
    }

    private void Forget(Waiter waiter, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_waiting.Remove(waiter))
            {
                waiter.Turn.TrySetCanceled(cancellationToken);
                Next(); // it may have held up the ones behind it
            }
        }
    }

    private void Leave(string? file)
    {
        lock (_lock)
        {
            _running--;
            if (file is null)
            {
                _alone = false;
            }
            else
            {
                _files.Remove(file);
            }

            Next();
        }
    }

    private void Next()
    {
        var most = Math.Max(1, limit());
        for (var i = 0; i < _waiting.Count && !_alone && _running < most;)
        {
            var waiter = _waiting[i];
            if (waiter.File is null)
            {
                if (_running > 0)
                {
                    return; // nothing else starts until it had its turn
                }

                _alone = true;
            }
            else if (!_files.Add(waiter.File))
            {
                i++;
                continue;
            }

            _waiting.RemoveAt(i);
            _running++;
            waiter.Turn.TrySetResult();
        }
    }

    private sealed class Waiter(string? file)
    {
        public string? File { get; } = file;

        public bool First { get; set; }

        public TaskCompletionSource Turn { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Lane(Lanes lanes, string? file) : IDisposable
    {
        private int _left;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _left, 1) == 0)
            {
                lanes.Leave(file);
            }
        }
    }
}
