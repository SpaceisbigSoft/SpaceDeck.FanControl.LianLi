using System;
using System.Reflection;

namespace FanControl.LianLi.Logging;

/// <summary>The version a build says it is, for the lines and messages that name it.</summary>
internal static class PluginVersion {
    /// <summary>The informational version <paramref name="assembly"/> was built with, or <c>unknown</c>.</summary>
    public static string Of(Assembly assembly) {
        if (assembly is null) {
            throw new ArgumentNullException(nameof(assembly));
        }

        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
    }
}
