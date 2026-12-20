using System;
using System.IO;

namespace FanControl.LianLi.Transport;

/// <summary>
/// An open Windows refused because there is no device on the path: it is unplugged, or has no power. An
/// <see cref="IOException"/>, so every caller that treats a refused open as a failure still does; a
/// caller that tells a missing device from one that is there but not answering can tell by the type.
/// </summary>
internal sealed class DeviceNotFoundException : IOException {
    // What CreateFile returns for the path of a device that is gone: ERROR_FILE_NOT_FOUND,
    // ERROR_PATH_NOT_FOUND, and ERROR_NO_SUCH_DEVICE for one being removed.
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorNoSuchDevice = 433;

    /// <summary>A missing device with no detail.</summary>
    public DeviceNotFoundException() {
    }

    /// <summary>A missing device described by <paramref name="message"/>.</summary>
    public DeviceNotFoundException(string message)
        : base(message) {
    }

    /// <summary>A missing device with an inner cause.</summary>
    public DeviceNotFoundException(string message, Exception innerException)
        : base(message, innerException) {
    }

    /// <summary>The exception for an open refused with the Win32 <paramref name="error"/>.</summary>
    public static IOException ForOpen(int error, string message)
        => error == ErrorFileNotFound || error == ErrorPathNotFound || error == ErrorNoSuchDevice
            ? new DeviceNotFoundException(message)
            : new IOException(message);
}
