using System;
using FanControl.LianLi.Devices;

namespace FanControl.LianLi.Tests.Fakes;

internal sealed class FakeClock : IClock {
    public FakeClock()
        : this(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)) {
    }

    public FakeClock(DateTime start) => _now = start;

    private DateTime _now;

    /// <summary>Run at each read of the time, e.g. to act between two steps of what reads it.</summary>
    public Action? OnRead { get; set; }

    public DateTime UtcNow {
        get {
            OnRead?.Invoke();
            return _now;
        }
    }

    public void Advance(TimeSpan delta) => _now += delta;
}
