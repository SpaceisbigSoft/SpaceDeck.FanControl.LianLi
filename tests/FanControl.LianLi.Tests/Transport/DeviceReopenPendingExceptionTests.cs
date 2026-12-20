using System;
using System.IO;
using FanControl.LianLi.Transport;
using Xunit;

namespace FanControl.LianLi.Tests.Transport;

/// <summary>A refused transfer is an <see cref="IOException"/> a caller can tell apart from one the device failed.</summary>
public class DeviceReopenPendingExceptionTests {
    [Fact]
    public void IsAnIoException_WithTheUsualConstructors() {
        var inner = new InvalidOperationException("inner");

        var bare = new DeviceReopenPendingException();
        var described = new DeviceReopenPendingException("not due yet");
        var caused = new DeviceReopenPendingException("not due yet", inner);

        Assert.IsAssignableFrom<IOException>(bare);
        Assert.Equal("not due yet", described.Message);
        Assert.Same(inner, caused.InnerException);
    }
}
