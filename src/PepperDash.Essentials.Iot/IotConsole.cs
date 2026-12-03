using System;
using System.Runtime.CompilerServices;
using Crestron.SimplSharp;
using PdCore = PepperDash.Core.Abstractions;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// Adds the IoT console commands and answers them. The same approach as Essentials.Core's
/// <c>DeviceManager.AddConsoleCommand</c>: the console registered with <see cref="PdCore.DebugServiceRegistration"/>
/// when there is one (tests register a fake), else the Crestron console. Operator level, as DeviceManager's commands.
/// </summary>
internal static class IotConsole
{
    /// <summary>Adds an operator-level console command.</summary>
    public static void AddCommand(Action<string> callback, string command, string helpText)
    {
        var console = PdCore.DebugServiceRegistration.Console;
        if (console == null)
        {
            AddCrestronConsoleCommand(callback, command, helpText);
            return;
        }

        console.AddNewConsoleCommand(callback, command, helpText, PdCore.ConsoleAccessLevel.AccessOperator);
    }

    /// <summary>Answers the console command being run.</summary>
    public static void Respond(string message)
    {
        var console = PdCore.DebugServiceRegistration.Console;
        if (console == null)
        {
            CrestronConsoleCommandResponse(message);
            return;
        }

        console.ConsoleCommandResponse(message);
    }

    // Kept out of AddCommand, and never inlined, so compiling it doesn't load CrestronConsole.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AddCrestronConsoleCommand(Action<string> callback, string command, string helpText)
    {
        CrestronConsole.AddNewConsoleCommand(s => callback(s), command, helpText, ConsoleAccessLevelEnum.AccessOperator);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CrestronConsoleCommandResponse(string message)
    {
        CrestronConsole.ConsoleCommandResponse(message);
    }
}
