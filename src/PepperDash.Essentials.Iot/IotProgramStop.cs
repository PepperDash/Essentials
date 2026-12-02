using System;
using System.Runtime.CompilerServices;
using Crestron.SimplSharp;
using PdCore = PepperDash.Core.Abstractions;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// Tells the IoT connection when the program is stopping. The same approach as Essentials.Core's internal
/// <c>Queues/ProgramStop</c>: the environment registered with <see cref="PdCore.DebugServiceRegistration"/> when there
/// is one (the control system registers the Crestron adapter, tests register a fake), else the Crestron SDK.
/// </summary>
internal static class IotProgramStop
{
    /// <summary>Calls <paramref name="onStopping"/> when the program starts stopping.</summary>
    public static void Subscribe(Action onStopping)
    {
        var environment = PdCore.DebugServiceRegistration.Environment;
        if (environment == null)
        {
            SubscribeToCrestronEnvironment(onStopping);
            return;
        }

        environment.ProgramStatusChanged += (_, args) =>
        {
            if (args.EventType == PdCore.ProgramStatusEventType.Stopping)
                onStopping();
        };
    }

    // Kept out of Subscribe, and never inlined, so compiling Subscribe doesn't load CrestronEnvironment.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SubscribeToCrestronEnvironment(Action onStopping)
    {
        CrestronEnvironment.ProgramStatusEventHandler += programEvent =>
        {
            if (programEvent == eProgramStatusEventType.Stopping)
                onStopping();
        };
    }
}
