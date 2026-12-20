using FanControl.LianLi.Transport;
using Xunit;

namespace FanControl.LianLi.Tests.Transport;

/// <summary>When a device that fails is called not answering, and when missing.</summary>
public class DeviceConditionTests {
    [Fact]
    public void Ok_AnswersAndHasNoReason() {
        Assert.Equal(DeviceHealth.Ok, DeviceCondition.Ok.Health);
        Assert.Equal(0, DeviceCondition.Ok.Seconds);
        Assert.Equal(DeviceFaultReason.None, DeviceCondition.Ok.Reason);
        Assert.False(DeviceCondition.Ok.IsSilent);
    }

    // Fifteen seconds and three failed tries, both: a wake takes less of either.
    [Theory]
    [InlineData(14999, 3, DeviceFaultReason.WriteTimeout, DeviceHealth.Recovering)]
    [InlineData(60000, 2, DeviceFaultReason.WriteTimeout, DeviceHealth.Recovering)]
    [InlineData(15000, 3, DeviceFaultReason.WriteTimeout, DeviceHealth.NotAnswering)]
    [InlineData(15000, 3, DeviceFaultReason.NotFound, DeviceHealth.Missing)]
    [InlineData(4000, 1, DeviceFaultReason.NotFound, DeviceHealth.Recovering)]
    internal void Failing_IsSilentOnlyAfterLongEnoughAndEnoughTries(
        long milliseconds, int failedTries, DeviceFaultReason reason, DeviceHealth expected) {
        DeviceCondition condition = DeviceCondition.Failing(milliseconds, failedTries, reason);

        Assert.Equal(expected, condition.Health);
        Assert.Equal(milliseconds / 1000, condition.Seconds);
        Assert.Equal(reason, condition.Reason);
        Assert.Equal(expected != DeviceHealth.Recovering, condition.IsSilent);
    }
}
