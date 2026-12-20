using FanControl.LianLi.Transport;

namespace FanControl.LianLi.Devices;

/// <summary>
/// A controller that says whether its device answers, for SpaceDeck to show beside its readings.
/// Optional beside <see cref="IFanDevice"/>, as <see cref="ITemperatureSource"/> is: today the coolers.
/// </summary>
internal interface IDeviceHealthSource {
    /// <summary>The device's condition as of the worker's last tick. Safe from any thread.</summary>
    DeviceCondition Condition { get; }
}
