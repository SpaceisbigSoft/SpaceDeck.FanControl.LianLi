using System;
using System.IO;

namespace FanControl.LianLi.Transport;

/// <summary>
/// A transfer the WinUSB transport refused because the handle is faulted and its next reopen is not due yet: nothing was
/// tried on the device, so it says nothing about it. An <see cref="IOException"/>, so every caller that
/// treats it as a failed transfer still does; a caller that counts a device's failures can leave this
/// one out. A reopen that was tried and failed is any other <see cref="IOException"/>.
/// </summary>
internal sealed class DeviceReopenPendingException : IOException {
    /// <summary>A refused transfer with no detail.</summary>
    public DeviceReopenPendingException() {
    }

    /// <summary>A refused transfer described by <paramref name="message"/>: which one.</summary>
    public DeviceReopenPendingException(string message)
        : base(message) {
    }

    /// <summary>A refused transfer with an inner cause.</summary>
    public DeviceReopenPendingException(string message, Exception innerException)
        : base(message, innerException) {
    }
}
