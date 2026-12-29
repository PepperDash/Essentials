using System;
using PepperDash.Core;
using Serilog.Events;

namespace PepperDash.Essentials.Core.Mock;

/// <summary>Logs a mock behavior's failures the same way everywhere they are caught.</summary>
internal static class MockBehaviorLog
{
    /// <summary>Stands in for the device key on lines about a behavior itself.</summary>
    public const string RegistryKey = "behaviors";

    /// <summary>Logs a failure as a [MOCK] warning, with the stack trace at Debug level.</summary>
    public static void Failure(string deviceKey, string what, Exception e)
    {
        MockLog.Warning(deviceKey, $"{what}: {e.Message}", MockSource.Behavior);
        Debug.LogMessage(LogEventLevel.Debug, e, "[MOCK] {deviceKey:l}: {what:l}", deviceKey, what);
    }
}
