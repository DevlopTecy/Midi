namespace WhereWindsMeetMidiPlayer.Helpers;

/// <summary>
/// Live shuffle: every "next" is a fresh random draw, never a precomputed order,
/// so picking a song by hand never replays the same sequence afterwards.
/// A song cannot come back before <see cref="RepeatWindow"/> other songs have played
/// (half the list, when it is shorter, so short lists still come out in a new order). "Previous" walks back through what
/// actually played, and "next" after going back replays that path forward.
/// </summary>
public sealed class ShuffleHistory
{
    public const int RepeatWindow = 15;
    private const int MaxHistory = 500;

    private readonly List<string> _history = new();
    private int _cursor = -1;

    /// <summary>Returns the index of the next song, or -1 when the list is empty.</summary>
    public int Next(IReadOnlyList<string> keys, int current, Random rng)
    {
        if (keys.Count == 0)
            return -1;
        if (keys.Count == 1)
            return 0;

        Sync(keys, current);

        // Replay forward through songs we stepped back over.
        while (_cursor < _history.Count - 1)
        {
            var replay = IndexOf(keys, _history[_cursor + 1]);
            if (replay >= 0)
            {
                _cursor++;
                return replay;
            }

            _history.RemoveAt(_cursor + 1);
        }

        // Half the list at most: with "all but one" a short list had a single candidate left at
        // every draw, so it replayed in the same order forever.
        var window = Math.Min(RepeatWindow, Math.Max(1, keys.Count / 2));
        var recent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = _cursor; i >= 0 && recent.Count < window; i--)
            recent.Add(_history[i]);

        var candidates = new List<int>(keys.Count);
        for (var i = 0; i < keys.Count; i++)
        {
            if (!recent.Contains(keys[i]))
                candidates.Add(i);
        }

        if (candidates.Count == 0)
        {
            for (var i = 0; i < keys.Count; i++)
            {
                if (i != current)
                    candidates.Add(i);
            }
        }

        var pick = candidates[rng.Next(candidates.Count)];
        Push(keys[pick]);
        return pick;
    }

    /// <summary>Returns the index of the previously played song, or -1 when there is none in this list.</summary>
    public int Previous(IReadOnlyList<string> keys, int current)
    {
        if (keys.Count == 0)
            return -1;

        Sync(keys, current);

        while (_cursor > 0)
        {
            var back = IndexOf(keys, _history[_cursor - 1]);
            if (back >= 0)
            {
                _cursor--;
                return back;
            }

            _history.RemoveAt(_cursor - 1);
            _cursor--;
        }

        return -1;
    }

    /// <summary>Records the song that is actually current (a hand pick included) before moving.</summary>
    private void Sync(IReadOnlyList<string> keys, int current)
    {
        if (current < 0 || current >= keys.Count)
            return;

        var key = keys[current];
        if (_cursor >= 0 && string.Equals(_history[_cursor], key, StringComparison.OrdinalIgnoreCase))
            return;

        Push(key);
    }

    private void Push(string key)
    {
        if (_cursor < _history.Count - 1)
            _history.RemoveRange(_cursor + 1, _history.Count - _cursor - 1);

        _history.Add(key);
        _cursor = _history.Count - 1;

        if (_history.Count > MaxHistory)
        {
            var drop = _history.Count - MaxHistory;
            _history.RemoveRange(0, drop);
            _cursor -= drop;
        }
    }

    private static int IndexOf(IReadOnlyList<string> keys, string key)
    {
        for (var i = 0; i < keys.Count; i++)
        {
            if (string.Equals(keys[i], key, StringComparison.OrdinalIgnoreCase))
                return i;
        }

        return -1;
    }
}
