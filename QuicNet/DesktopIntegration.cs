using System.Reflection;
using System.Runtime.CompilerServices;

namespace QuicNet;

internal static class DesktopIntegration
{
    // Development builds must not take ownership of an installed app's OS integration.
    internal static bool IsDevelopmentBuild => IsDevelopment(
        RuntimeFeature.IsDynamicCodeSupported,
        typeof(DesktopIntegration).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration);

    internal static bool IsDevelopment(bool dynamicCodeSupported, string? configuration) =>
        dynamicCodeSupported || string.Equals(configuration, "Debug", StringComparison.OrdinalIgnoreCase);
}
