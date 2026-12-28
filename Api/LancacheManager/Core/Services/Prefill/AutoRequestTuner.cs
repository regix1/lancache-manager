// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

namespace LancacheManager.Core.Services;

/// <summary>
/// One request total for every prefill running at once, moved by the download speed the runs report. The runs share
/// one cache server and one link, so tuning each run alone would make them compete for it.
/// </summary>
internal sealed class AutoRequestTuner
{
    // 30 is SteamPrefill's tested default, so a burst of Auto prefills starts where one prefill ran before.
    internal const int StartingTotal = 30;

    private readonly object _sync = new();
    private int _total = StartingTotal;
    private DateTimeOffset? _windowStart;
    private Dictionary<Guid, AutoRunReading> _window = [];
    private double? _reference;
    private int _referenceTotal = StartingTotal;
    private int _direction = 1;
    private bool _worse;

    public int Total { get { lock (_sync) return _total; } }

    public void Reset()
    {
        lock (_sync)
        {
            _total = StartingTotal;
            _referenceTotal = StartingTotal;
            _direction = 1;
            _windowStart = null;
        }
    }

    /// <summary>Reads every active run at <paramref name="now"/>.</summary>
    /// <returns>True when the total moved, so the running Auto runs need their new shares.</returns>
    public bool Sample(DateTimeOffset now, IReadOnlyList<AutoRunReading> runs, int lowest, int highest)
    {
        lock (_sync)
        {
            if (_windowStart is not DateTimeOffset start || runs.Count != _window.Count
                || runs.Any(run => !_window.ContainsKey(run.RunId)))
            {
                // A run that started or ended changes the speed and the requests at once, so the reference says
                // nothing about the new set. The direction stays, so frequent starts and ends do not push the total
                // one way, and a step not judged yet is undone.
                _windowStart = now;
                _window = runs.ToDictionary(run => run.RunId);
                _reference = null;
                _worse = false;
                var settled = Math.Clamp(_referenceTotal, lowest, highest);
                var moved = settled != _total;
                _total = _referenceTotal = settled;
                return moved;
            }
            // Reconciles count outside this lock, so a reading taken before the window started can arrive after it.
            if (runs.Any(run => run.Bytes < _window[run.RunId].Bytes)) return false;
            var seconds = (now - start).TotalSeconds;
            // Two of FastBioDL's 5 s probing windows, so a burst of cache hits or misses does not decide a step alone.
            if (seconds < 10) return false;
            // A run that is ending, or a tuned run that finished an app (it reads the next manifest) or moved nothing
            // (stalled or checking the cache), was slow for its own reason, not because of the total. A run whose count
            // does not follow the total only shares the link: while it pauses the tuned runs may take its share, so it
            // never holds a window, and its bytes count again as soon as it moves. A window with no tuned run read says
            // nothing about the total.
            var judged = runs.Any(run => run.Tuned) && runs.All(run => !run.Ending && (!run.Tuned
                || run.AppsDone == _window[run.RunId].AppsDone && run.Bytes > _window[run.RunId].Bytes));
            var bytes = runs.Sum(run => run.Bytes - _window[run.RunId].Bytes);
            _windowStart = now;
            _window = runs.ToDictionary(run => run.RunId);
            if (!judged) return false;
            // FastBioDL's score, speed / 1.02^requests: a step up is kept only while each added request still adds
            // about 2% speed.
            var score = bytes / seconds / Math.Pow(1.02, _total);
            if (_reference is not double reference || score > reference)
            {
                _reference = score;
                _referenceTotal = _total;
                _worse = false;
            }
            else if (!_worse)
            {
                // One slower window holds the total: a depot change inside an app slows a window the readings
                // above do not show, and turning on it walks the total down at every such change.
                _worse = true;
                return false;
            }
            else
            {
                _worse = false;
                _direction = -_direction;
                _reference = score;
                _referenceTotal = _total;
            }
            // 4 requests a step: 1.02^4 is about the 8% gain a step must show.
            var next = Math.Clamp(_total + 4 * _direction, lowest, highest);
            var changed = next != _total;
            _total = next;
            return changed;
        }
    }
}
