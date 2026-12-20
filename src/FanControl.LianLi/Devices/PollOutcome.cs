namespace FanControl.LianLi.Devices;

/// <summary>What one <see cref="IFanDevice.PollRpm"/> says about its device.</summary>
internal enum PollOutcome {
    /// <summary>The device was read.</summary>
    Polled,

    /// <summary>
    /// Nothing was learned: the poll was not due yet, or the device took the request and did not answer
    /// it. Neither a failure nor a sign that a device which was failing is back.
    /// </summary>
    Skipped,
}
