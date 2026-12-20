namespace FanControl.LianLi.Transport;

/// <summary>Why a device is taken as not answering: the kind of its latest failure, never free text.</summary>
internal enum DeviceFaultReason {
    /// <summary>Nothing is wrong.</summary>
    None,

    /// <summary>A write to it ran out its time.</summary>
    WriteTimeout,

    /// <summary>A read from it ran out its time.</summary>
    ReadTimeout,

    /// <summary>A transfer failed with an error of Windows' own.</summary>
    TransferFailed,

    /// <summary>Windows would not open it, or did not finish opening it.</summary>
    OpenFailed,

    /// <summary>Windows has no device on its path.</summary>
    NotFound,

    /// <summary>Its transfers succeed, but it does not answer what it is asked.</summary>
    NoReply,
}
