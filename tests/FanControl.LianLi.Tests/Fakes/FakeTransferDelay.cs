using System;
using System.Collections.Generic;
using FanControl.LianLi.Transport;

namespace FanControl.LianLi.Tests.Fakes;

/// <summary>Records each pause a transport asks for instead of taking it.</summary>
internal sealed class FakeTransferDelay : ITransferDelay {
    public List<int> Waits { get; } = new List<int>();

    /// <summary>Run after each pause, e.g. to end the failure the code under test is waiting out.</summary>
    public Action? OnWait { get; set; }

    public void Wait(int milliseconds) {
        Waits.Add(milliseconds);
        OnWait?.Invoke();
    }
}
