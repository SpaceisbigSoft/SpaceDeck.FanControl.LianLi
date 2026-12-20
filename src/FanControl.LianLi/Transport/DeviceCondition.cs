namespace FanControl.LianLi.Transport;

/// <summary>
/// A device's <see cref="DeviceHealth"/>, for how long it has not been <see cref="DeviceHealth.Ok"/>, and
/// why. Immutable, so the worker that measures it can hand it to another thread as it is.
/// </summary>
internal sealed class DeviceCondition {
    /// <summary>
    /// How long a device must have failed before it is called not answering: longer than a wake or a
    /// re-plug takes, so those stay quiet.
    /// </summary>
    public const int NotAnsweringAfterMilliseconds = 15000;

    /// <summary>How many tries at it must have failed as well, so a single slow one is not enough.</summary>
    public const int NotAnsweringAfterFailedTries = 3;

    /// <summary>A device that answers.</summary>
    public static readonly DeviceCondition Ok = new DeviceCondition(DeviceHealth.Ok, 0, DeviceFaultReason.None);

    /// <summary>A condition of <paramref name="health"/> that began <paramref name="seconds"/> ago.</summary>
    public DeviceCondition(DeviceHealth health, long seconds, DeviceFaultReason reason) {
        Health = health;
        Seconds = seconds;
        Reason = reason;
    }

    /// <summary>Whether it answers.</summary>
    public DeviceHealth Health { get; }

    /// <summary>How long ago it stopped answering, in seconds; 0 while it answers.</summary>
    public long Seconds { get; }

    /// <summary>Why it is taken as not answering; <see cref="DeviceFaultReason.None"/> while it answers.</summary>
    public DeviceFaultReason Reason { get; }

    /// <summary>Whether it has failed for long enough that its readings are not to be trusted.</summary>
    public bool IsSilent => Health == DeviceHealth.NotAnswering || Health == DeviceHealth.Missing;

    /// <summary>
    /// The condition of a device that stopped answering <paramref name="milliseconds"/> ago and has
    /// failed <paramref name="failedTries"/> tries since, the latest for <paramref name="reason"/>.
    /// </summary>
    public static DeviceCondition Failing(long milliseconds, int failedTries, DeviceFaultReason reason) {
        DeviceHealth health = DeviceHealth.Recovering;
        if (milliseconds >= NotAnsweringAfterMilliseconds && failedTries >= NotAnsweringAfterFailedTries) {
            health = reason == DeviceFaultReason.NotFound ? DeviceHealth.Missing : DeviceHealth.NotAnswering;
        }

        return new DeviceCondition(health, milliseconds / 1000, reason);
    }
}
