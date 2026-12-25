using System;
using System.Reflection;
using System.Reflection.Emit;
using FanControl.LianLi.Logging;
using Xunit;

namespace FanControl.LianLi.Tests.Logging;

public class PluginVersionTests {
    [Fact]
    public void TheVersion_IsTheAssemblysInformationalVersion() {
        Assembly plugin = typeof(PluginVersion).Assembly;

        Assert.Equal(
            plugin.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion,
            PluginVersion.Of(plugin));
    }

    [Fact]
    public void AnAssemblyWithoutAnInformationalVersion_IsUnknown()
        => Assert.Equal(
            "unknown",
            PluginVersion.Of(AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Versionless"), AssemblyBuilderAccess.Run)));

    [Fact]
    public void AMissingAssembly_IsRejected()
        => Assert.Throws<ArgumentNullException>(() => PluginVersion.Of(null!));
}
