namespace FanControl.LianLi.Transport;

/// <summary>Whether a device answers, as its transport and its controller see it.</summary>
internal enum DeviceHealth {
    /// <summary>It answers.</summary>
    Ok,

    /// <summary>
    /// It stopped answering a moment ago, or has only just come back: what every wake from sleep looks
    /// like for a few seconds, so nothing is made of it.
    /// </summary>
    Recovering,

    /// <summary>
    /// Windows lists it, but for a while it has answered nothing, or could not be opened at all;
    /// <see cref="DeviceFaultReason"/> says which.
    /// </summary>
    NotAnswering,

    /// <summary>Windows has no such device: it is unplugged, or has no power.</summary>
    Missing,
}
