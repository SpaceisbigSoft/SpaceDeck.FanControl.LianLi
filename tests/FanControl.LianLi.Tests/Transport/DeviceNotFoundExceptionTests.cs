using System;
using System.IO;
using FanControl.LianLi.Transport;
using Xunit;

namespace FanControl.LianLi.Tests.Transport;

/// <summary>The one type an open of a device Windows does not have fails with, beside every other failed open.</summary>
public class DeviceNotFoundExceptionTests {
    [Fact]
    public void Constructors_CarryTheirMessageAndCause() {
        var inner = new InvalidOperationException("cause");

        Assert.NotNull(new DeviceNotFoundException().Message);
        Assert.Equal("gone", new DeviceNotFoundException("gone").Message);
        var caused = new DeviceNotFoundException("gone", inner);
        Assert.Equal("gone", caused.Message);
        Assert.Same(inner, caused.InnerException);
    }

    [Theory]
    [InlineData(2, true)]   // ERROR_FILE_NOT_FOUND
    [InlineData(3, true)]   // ERROR_PATH_NOT_FOUND
    [InlineData(433, true)] // ERROR_NO_SUCH_DEVICE
    [InlineData(5, false)]  // ERROR_ACCESS_DENIED
    [InlineData(32, false)] // ERROR_SHARING_VIOLATION
    public void ForOpen_TellsAMissingDeviceFromAnyOtherRefusal(int error, bool missing) {
        IOException failure = DeviceNotFoundException.ForOpen(error, "refused");

        Assert.Equal("refused", failure.Message);
        Assert.Equal(missing, failure is DeviceNotFoundException);
    }
}
