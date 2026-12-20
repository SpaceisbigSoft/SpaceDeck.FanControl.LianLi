using System;
using System.Globalization;

namespace FanControl.LianLi.Plugin;

/// <summary>
/// When to log that FanControl did not update the plugin for a while. FanControl calls the plugin about
/// once a second, from the thread that drives every device it has, so a longer gap means something held
/// that thread up - or the PC slept. It tells a stall in FanControl from one in SpaceDeck's collector.
/// Pure apart from what it remembers: the caller hands it the time.
/// </summary>
internal sealed class UpdateGapDecision {
    /// <summary>The longest gap that is not worth a line.</summary>
    public const int LongestGapMilliseconds = 3000;

    /// <summary>The most lines an hour, so a FanControl that stalls all day does not fill the log.</summary>
    public const int MostLinesAnHour = 20;

    private readonly object _gate = new object();

    // Under _gate: FanControl updates on one thread and refreshes on another.
    private DateTime? _lastUtc;
    private DateTime _hourStartedUtc;
    private int _lines;
    private int _unlogged;

    /// <summary>The host is refreshing the plugin, which takes as long as it takes: the next update has no gap.</summary>
    public void Restart() {
        lock (_gate) {
            _lastUtc = null;
        }
    }

    /// <summary>FanControl updates the plugin at <paramref name="nowUtc"/>: the line to log, or null for none.</summary>
    public string? Updated(DateTime nowUtc) {
        lock (_gate) {
            DateTime? last = _lastUtc;
            _lastUtc = nowUtc;

            // A clock that stepped back gives a negative gap, which is none.
            if (last is not DateTime then || (nowUtc - then).TotalMilliseconds <= LongestGapMilliseconds) {
                return null;
            }

            if (nowUtc - _hourStartedUtc >= TimeSpan.FromHours(1) || nowUtc < _hourStartedUtc) {
                _hourStartedUtc = nowUtc;
                _lines = 0;
            }

            if (_lines == MostLinesAnHour) {
                _unlogged++;
                return null;
            }

            _lines++;
            string line = string.Format(
                CultureInfo.InvariantCulture, "FanControl did not update the plugin for {0:0} ms", (nowUtc - then).TotalMilliseconds);
            if (_unlogged > 0) {
                line += string.Format(CultureInfo.InvariantCulture, " ({0} earlier gap(s) not logged)", _unlogged);
                _unlogged = 0;
            }

            return line;
        }
    }
}
