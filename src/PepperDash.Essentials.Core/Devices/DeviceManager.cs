using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using Crestron.SimplSharp;
using Crestron.SimplSharpPro;
using PepperDash.Core;
using PepperDash.Essentials.Core.DeviceTypeInterfaces;
using Serilog.Events;
using PdCore = PepperDash.Core.Abstractions;


namespace PepperDash.Essentials.Core;

/// <summary>
/// Manages devices in the system, including activation and console commands to interact with devices
/// </summary>
public static class DeviceManager
{
    /// <summary>
    /// Event raised when all devices have been activated
    /// </summary>
    public static event EventHandler<EventArgs> AllDevicesActivated;

    /// <summary>
    /// Event raised when all devices have been registered
    /// </summary>
    public static event EventHandler<EventArgs> AllDevicesRegistered;

    /// <summary>
    /// Event raised at most once per activation, when every <see cref="EssentialsDevice"/> has finished
    /// its initialization (which runs on the thread pool after <see cref="AllDevicesActivated"/>).
    /// A device raises its <see cref="EssentialsDevice.Initialized"/> only the first time it
    /// initializes, so an activation that adds no new device doesn't raise it.
    /// </summary>
    /// <remarks>
    /// Raised on a thread-pool thread, in no fixed order with the tie-line load: the tie lines may
    /// not be loaded yet. Startup work that routes should also wait with
    /// <see cref="RunWhenTieLinesLoaded"/>.
    /// </remarks>
    public static event EventHandler<EventArgs> AllDevicesInitialized;

    /// <summary>
    /// Event raised once per load, after the control system has loaded the tie lines from config
    /// (also when the config has none). Devices are activated before the tie lines load, so a route
    /// made during or right after activation can find no path; a device that routes at startup can
    /// wait for this. Prefer <see cref="RunWhenTieLinesLoaded"/>, which also covers the case where
    /// the tie lines are already loaded.
    /// </summary>
    /// <remarks>
    /// Handlers run synchronously on the thread running the load, one at a time, before the actions
    /// waiting in <see cref="RunWhenTieLinesLoaded"/>. A handler that throws is logged (and listed by
    /// the <c>getinitexceptions</c> console command) and the rest still run.
    /// </remarks>
    public static event EventHandler<EventArgs> AllTieLinesLoaded;

    /// <summary>
    /// True once the control system has finished loading the tie lines for the current load (also if
    /// loading them failed, so nothing is left waiting). False again at the start of the next load and
    /// at a teardown (<see cref="Initialize"/>, <see cref="DeactivateAll"/>).
    /// </summary>
    public static bool AreTieLinesLoaded { get; private set; }

    // Where a caught tie-lines-loaded callback failure is recorded (for getinitexceptions). Set by the
    // control system; null off a processor. Not read through Global, whose static constructor needs
    // the Crestron data store and so can't run off a processor.
    internal static IInitializationExceptions InitializationExceptionsTarget { get; set; }

    private static readonly object _tieLinesLock = new();

    private static List<Action> _runWhenTieLinesLoaded = new();

    // Incremented by every reset, so a notification in progress can tell it was torn down.
    private static int _tieLinesGeneration;

    private static readonly object _deviceLock = new();

    private static readonly object _allDevicesInitializedLock = new();

    // Set once AllDevicesInitialized has been raised for the current activation.
    private static bool _allDevicesInitializedRaised;

    //public static List<Device> Devices { get { return _Devices; } }
    //static List<Device> _Devices = new List<Device>();

    private static readonly Dictionary<string, IKeyed> Devices = new Dictionary<string, IKeyed>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Returns a copy of all the devices in a list
    /// </summary>
    public static List<IKeyed> AllDevices => [.. Devices.Values];

    /// <summary>
    /// Flag to indicate whether adding devices is currently allowed.  This is set to false once ActivateAll is called to prevent changes to the device list after activation.
    /// </summary>
    public static bool AddDeviceEnabled { get; private set; }

    /// <summary>
    /// Initializes the control system by enabling device management and registering console commands.
    /// </summary>
    /// <remarks>This method sets up the control system for device management by enabling the addition of
    /// devices  and registering a series of console commands for interacting with devices. These commands allow 
    /// operators to list device statuses, feedbacks, and managed devices, as well as perform actions  such as
    /// simulating communication, debugging device streams, and accessing device properties and methods.
    ///
    /// The commands go to the <see cref="PdCore.ICrestronConsole"/> registered with
    /// <see cref="PdCore.DebugServiceRegistration"/>, or straight to the Crestron console if none is.
    /// Neither the control system nor the Crestron SDK is needed, so a test that has registered fakes
    /// can call <c>Initialize(null)</c> to allow adding devices (and again after <see cref="ActivateAll"/>
    /// to allow it again).</remarks>
    /// <param name="cs">The <see cref="CrestronControlSystem"/> instance representing the control system to initialize. Not used; may be null.</param>
    public static void Initialize(CrestronControlSystem cs)
    {
        AddDeviceEnabled = true;
        ResetTieLinesLoaded();
        ResetAllDevicesInitialized();

        AddConsoleCommand(ListDeviceCommStatuses, "devcommstatus", "Lists the communication status of all devices");
        AddConsoleCommand(ListDeviceFeedbacks, "devfb", "Lists current feedbacks");
        AddConsoleCommand(ListDevices, "devlist", "Lists current managed devices");
        AddConsoleCommand(DeviceJsonApi.DoDeviceActionWithJson, "devjson", "");
        AddConsoleCommand(s => CrestronConsole.ConsoleCommandResponse(DeviceJsonApi.GetProperties(s)), "devprops", "");
        AddConsoleCommand(s => CrestronConsole.ConsoleCommandResponse(DeviceJsonApi.GetMethods(s)), "devmethods", "");
        AddConsoleCommand(s => CrestronConsole.ConsoleCommandResponse(DeviceJsonApi.GetApiMethods(s)), "apimethods", "");
        AddConsoleCommand(SimulateComReceiveOnDevice, "devsimreceive", "Simulates incoming data on a com device");

        AddConsoleCommand(SetDeviceStreamDebugging, "setdevicestreamdebug", "set comm debug [deviceKey] [off/rx/tx/both] ([minutes])");
        AddConsoleCommand(s => DisableAllDeviceStreamDebugging(), "disableallstreamdebug", "disables stream debugging on all devices");
    }

    /// <summary>Adds an operator-level console command (see <see cref="Initialize"/>).</summary>
    private static void AddConsoleCommand(Action<string> callback, string command, string helpText)
    {
        var console = PdCore.DebugServiceRegistration.Console;
        if (console == null)
        {
            AddCrestronConsoleCommand(callback, command, helpText);
            return;
        }

        console.AddNewConsoleCommand(callback, command, helpText, PdCore.ConsoleAccessLevel.AccessOperator);
    }

    // Kept out of AddConsoleCommand, and never inlined, so compiling it doesn't load CrestronConsole.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AddCrestronConsoleCommand(Action<string> callback, string command, string helpText)
    {
        CrestronConsole.AddNewConsoleCommand(s => callback(s), command, helpText, ConsoleAccessLevelEnum.AccessOperator);
    }

    /// <summary>
    /// Answers the console command being run, on the console it was typed on, whatever the console log level: through
    /// the console registered with <see cref="PdCore.DebugServiceRegistration"/>, or the Crestron console if none is
    /// (as <see cref="AddConsoleCommand"/> registers them).
    /// </summary>
    /// <param name="message">The text to print, with its own line endings.</param>
    internal static void ConsoleCommandResponse(string message)
    {
        var console = PdCore.DebugServiceRegistration.Console;
        if (console == null)
        {
            CrestronConsoleCommandResponse(message);
            return;
        }

        console.ConsoleCommandResponse(message);
    }

    // Never inlined, so compiling ConsoleCommandResponse doesn't load CrestronConsole.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CrestronConsoleCommandResponse(string message)
    {
        CrestronConsole.ConsoleCommandResponse(message);
    }

    /// <summary>
    /// Calls activate steps on all Device class items
    /// </summary>
    public static void ActivateAll()
    {
        // Each activation raises AllDevicesInitialized once its devices have initialized.
        ResetAllDevicesInitialized();

        OnAllDevicesRegistered();

        lock (_deviceLock)
        {
            AddDeviceEnabled = false;
            // PreActivate all devices
            Debug.LogMessage(LogEventLevel.Information, "****PreActivation starting...****");
            foreach (var d in Devices.Values)
            {
                try
                {
                    if (d is Device)
                        (d as Device).PreActivate();
                }
                catch (Exception e)
                {
                    Debug.LogMessage(LogEventLevel.Information, d, "ERROR: Device {1} PreActivation failure: {0}", e.Message, d.Key);
                    Debug.LogMessage(LogEventLevel.Debug, d, "Stack Trace: {0}", e.StackTrace);
                }
            }
            Debug.LogMessage(LogEventLevel.Information, "****PreActivation complete****");
            Debug.LogMessage(LogEventLevel.Information, "****Activation starting...****");

            // Activate all devices
            foreach (var d in Devices.Values)
            {
                try
                {
                    if (d is Device)
                        (d as Device).Activate();
                }
                catch (Exception e)
                {
                    Debug.LogMessage(LogEventLevel.Information, d, "ERROR: Device {1} Activation failure: {0}", e.Message, d.Key);
                    Debug.LogMessage(LogEventLevel.Debug, d, "Stack Trace: {0}", e.StackTrace);
                }
            }

            Debug.LogMessage(LogEventLevel.Information, "****Activation complete****");
            Debug.LogMessage(LogEventLevel.Information, "****PostActivation starting...****");

            // PostActivate all devices
            foreach (var d in Devices.Values)
            {
                try
                {
                    if (d is Device)
                        (d as Device).PostActivate();
                }
                catch (Exception e)
                {
                    Debug.LogMessage(LogEventLevel.Information, d, "ERROR: Device {1} PostActivation failure: {0}", e.Message, d.Key);
                    Debug.LogMessage(LogEventLevel.Debug, d, "Stack Trace: {0}", e.StackTrace);
                }
            }

            Debug.LogMessage(LogEventLevel.Information, "****PostActivation complete****");

            OnAllDevicesActivated();
        } // end lock
    }

    // Each device's Initialized is raised on its own thread-pool thread (EssentialsDevice), so two
    // devices finishing together could both see every device initialized and raise
    // AllDevicesInitialized twice (#1570). Checked and set under a lock, it's raised once per activation.
    private static void DeviceManager_Initialized(object sender, EventArgs e)
    {
        lock (_allDevicesInitializedLock)
        {
            if (_allDevicesInitializedRaised) return;

            if (!Devices.Values.OfType<EssentialsDevice>().All(d => d.IsInitialized)) return;

            _allDevicesInitializedRaised = true;
        }

        Debug.LogMessage(LogEventLevel.Information, "****All Devices Initialized****");

        OnAllDevicesInitialized();
    }

    private static void ResetAllDevicesInitialized()
    {
        lock (_allDevicesInitializedLock)
        {
            _allDevicesInitializedRaised = false;
        }
    }

    private static void OnAllDevicesActivated()
    {
        var handler = AllDevicesActivated;
        if (handler != null)
        {
            handler(null, new EventArgs());
        }
    }

    private static void OnAllDevicesRegistered()
    {
        var handler = AllDevicesRegistered;
        if (handler != null)
        {
            handler(null, new EventArgs());
        }
    }

    private static void OnAllDevicesInitialized()
    {
        var handler = AllDevicesInitialized;
        if (handler != null)
        {
            handler(null, new EventArgs());
        }
    }

    /// <summary>
    /// Calls activate on all Device class items
    /// </summary>
    public static void DeactivateAll()
    {
        // Reset first: from here on, tie-lines-loaded callbacks that haven't started are skipped
        // rather than run against devices being deactivated.
        ResetTieLinesLoaded();

        lock (_deviceLock)
        {
            foreach (var d in Devices.Values.OfType<Device>())
            {
                d.Deactivate();
            }
        }
    }

    /// <summary>
    /// Marks the tie lines from config as loaded, raises <see cref="AllTieLinesLoaded"/>, and runs the
    /// actions waiting in <see cref="RunWhenTieLinesLoaded"/>. A second call in the same load does nothing.
    /// </summary>
    /// <remarks>
    /// <para>For the Essentials control system, which calls it once per load after loading the tie lines
    /// (including when the config has none), and for test harnesses that stand in for it, e.g. to test
    /// a device that waits with <see cref="RunWhenTieLinesLoaded"/>. Devices shouldn't call it: an early
    /// call releases every waiter before the tie lines exist.</para>
    /// <para>Each handler and action that throws is logged and the rest still run. If a teardown
    /// (<see cref="DeactivateAll"/> or <see cref="Initialize"/>) happens while this runs, for example
    /// from a handler, the handlers and actions not yet started are skipped: they belong to devices
    /// that have just been deactivated. The check is made before each one, so a teardown on another
    /// thread can still overlap the one that is running.</para>
    /// </remarks>
    public static void NotifyTieLinesLoaded()
    {
        List<Action> waiting;
        int generation;
        lock (_tieLinesLock)
        {
            if (AreTieLinesLoaded) return;

            AreTieLinesLoaded = true;
            waiting = _runWhenTieLinesLoaded;
            _runWhenTieLinesLoaded = new();
            generation = _tieLinesGeneration;
        }

        var handlers = AllTieLinesLoaded?.GetInvocationList() ?? Array.Empty<Delegate>();
        foreach (EventHandler<EventArgs> handler in handlers)
        {
            if (!IsTieLinesGeneration(generation)) return;
            RunTieLinesLoadedCallback(handler, () => handler(null, EventArgs.Empty), "AllTieLinesLoaded handler");
        }

        foreach (var action in waiting)
        {
            if (!IsTieLinesGeneration(generation)) return;
            RunTieLinesLoadedCallback(action, action, "RunWhenTieLinesLoaded action");
        }
    }

    // One failing device's startup callback mustn't stop the others or fail the load, as with activation.
    // The failure is logged against the subscriber (source), and listed by getinitexceptions.
    private static void RunTieLinesLoadedCallback(Delegate source, Action invoke, string kind)
    {
        try
        {
            invoke();
        }
        catch (Exception ex)
        {
            InitializationExceptionsTarget?.InitializationExceptions?.Add(ex);

            var method = $"{source.Method.DeclaringType?.FullName}.{source.Method.Name}";
            const string message = "Error in a tie-lines-loaded callback ({kind:l}, {method:l}); continuing with the rest";
            if (source.Target is IKeyed device)
                Debug.LogMessage(LogEventLevel.Error, ex, device, message, kind, method);
            else
                Debug.LogMessage(LogEventLevel.Error, ex, message, kind, method);
        }
    }

    private static bool IsTieLinesGeneration(int generation)
    {
        lock (_tieLinesLock)
        {
            return _tieLinesGeneration == generation;
        }
    }

    /// <summary>
    /// Runs <paramref name="action"/> once the tie lines from config are loaded: at once if they
    /// already are, otherwise when the control system has loaded them. Unlike subscribing to
    /// <see cref="AllTieLinesLoaded"/>, this can't miss a load that happened before the call. Use it
    /// for anything a device does at startup that routes.
    /// </summary>
    /// <remarks>
    /// <para>The action runs synchronously. If the tie lines are already loaded it runs at once on the
    /// caller's thread, and an exception goes to the caller. That includes a call made while the
    /// <see cref="AllTieLinesLoaded"/> handlers are still running. Otherwise it waits, then runs on the
    /// thread running the load, after the handlers and in the order the waiting actions were added;
    /// an exception is then logged (and listed by <c>getinitexceptions</c>) and the rest still run.
    /// Don't block in it.</para>
    /// <para>An action still waiting at a teardown (<see cref="Initialize"/> or <see cref="DeactivateAll"/>)
    /// or at the start of the next load is dropped. There is no way to remove one otherwise.</para>
    /// </remarks>
    /// <param name="action">What to run once the tie lines are loaded.</param>
    /// <exception cref="ArgumentNullException"><paramref name="action"/> is null.</exception>
    public static void RunWhenTieLinesLoaded(Action action)
    {
        if (action == null) throw new ArgumentNullException(nameof(action));

        lock (_tieLinesLock)
        {
            if (!AreTieLinesLoaded)
            {
                _runWhenTieLinesLoaded.Add(action);
                return;
            }
        }

        action();
    }

    /// <summary>
    /// Marks the tie lines as not loaded and drops the actions waiting for them. Called at a teardown
    /// and by the control system at the start of each load, so each load signals once.
    /// </summary>
    internal static void ResetTieLinesLoaded()
    {
        lock (_tieLinesLock)
        {
            AreTieLinesLoaded = false;
            _runWhenTieLinesLoaded = new();
            // Stops a NotifyTieLinesLoaded that is running from starting any more handlers or actions.
            _tieLinesGeneration++;
        }
    }

    //static void ListMethods(string devKey)
    //{
    //    var dev = GetDeviceForKey(devKey);
    //    if(dev != null)
    //    {
    //        var type = dev.GetType().GetType();
    //        var methods = type.GetMethods(BindingFlags.Public|BindingFlags.Instance);
    //        var sb = new StringBuilder();
    //        sb.AppendLine(string.Format("{2} methods on [{0}] ({1}):", dev.Key, type.Name, methods.Length));
    //        foreach (var m in methods)
    //        {
    //            sb.Append(string.Format("{0}(", m.Name));
    //            var pars = m.GetParameters();
    //            foreach (var p in pars)
    //                sb.Append(string.Format("({1}){0} ", p.Name, p.ParameterType.Name));
    //            sb.AppendLine(")");
    //        }
    //        CrestronConsole.ConsoleCommandResponse(sb.ToString());
    //    }
    //}

    // devlist and devfb answer the command (as on 2.x: a00d186c, 3db274ac), not through the log: a log line prints only
    // at the console's log level, with a log prefix, and isn't the command's reply.
    private static void ListDevices(string s)
    {
        ConsoleCommandResponse($"{Devices.Count} Devices registered with Device Manager:\r\n");

        var sorted = Devices.Values.ToList();
        sorted.Sort((a, b) => a.Key.CompareTo(b.Key));

        foreach (var d in sorted)
        {
            var name = d is IKeyName ? (d as IKeyName).Name : "---";
            ConsoleCommandResponse($"  [{d.Key}] {name}\r\n");
        }
    }

    private static void ListDeviceFeedbacks(string devKey)
    {
        var dev = GetDeviceForKey(devKey);
        if (dev == null)
        {
            ConsoleCommandResponse($"Device '{devKey}' not found\r\n");
            return;
        }
        if (!(dev is IHasFeedback statusDev))
        {
            ConsoleCommandResponse($"Device '{devKey}' does not have visible feedbacks\r\n");
            return;
        }
        statusDev.DumpFeedbacksToConsole(true);
    }

    //static void ListDeviceCommands(string devKey)
    //{
    //    var dev = GetDeviceForKey(devKey);
    //    if (dev == null)
    //    {
    //        Debug.LogMessage(LogEventLevel.Information, "Device '{0}' not found", devKey);
    //        return;
    //    }
    //    Debug.LogMessage(LogEventLevel.Information, "This needs to be reworked.  Stay tuned.", devKey);
    //}

    private static void ListDeviceCommStatuses(string input)
    {

        foreach (var dev in Devices.Values.OfType<ICommunicationMonitor>())
        {
            CrestronConsole.ConsoleCommandResponse($"{dev}: {dev.CommunicationMonitor.Status}\r\n");
        }
    }


    //static void DoDeviceCommand(string command)
    //{
    //    Debug.LogMessage(LogEventLevel.Information, "Not yet implemented.  Stay tuned");
    //}

    /// <summary>
    /// Adds a device to the manager
    /// </summary>
    public static void AddDevice(IKeyed newDev)
    {
        var lockAcquired = false;
        try
        {
            lockAcquired = Monitor.TryEnter(_deviceLock);
            if (!lockAcquired)
            {
                Debug.LogMessage(LogEventLevel.Information, "Currently unable to add devices to Device Manager. Please try again");
                return;
            }
            // Check for device with same key
            //var existingDevice = _Devices.FirstOrDefault(d => d.Key.Equals(newDev.Key, StringComparison.OrdinalIgnoreCase));
            ////// If it exists, remove or warn??
            //if (existingDevice != null)

            if (!AddDeviceEnabled)
            {
                Debug.LogMessage(LogEventLevel.Information, "All devices have been activated. Adding new devices is not allowed.");
                return;
            }

            if (Devices.ContainsKey(newDev.Key))
            {
                Debug.LogMessage(LogEventLevel.Information, newDev, "WARNING: A device with this key already exists.  Not added to manager");
                return;
            }
            Devices.Add(newDev.Key, newDev);
            //if (!(_Devices.Contains(newDev)))
            //    _Devices.Add(newDev);

            if (newDev is EssentialsDevice essentialsDev)
                essentialsDev.Initialized += DeviceManager_Initialized;
        }
        finally
        {
            if (lockAcquired)
                Monitor.Exit(_deviceLock);
        }
    }

    /// <summary>
    /// Adds a list of devices to the manager
    /// </summary>
    /// <param name="devicesToAdd"></param>
    public static void AddDevice(IEnumerable<IKeyed> devicesToAdd)
    {
        var lockAcquired = false;
        try
        {
            lockAcquired = Monitor.TryEnter(_deviceLock);
            if (!lockAcquired)
            {
                Debug.LogMessage(LogEventLevel.Information,
                    "Currently unable to add devices to Device Manager. Please try again");
                return;
            }
            if (!AddDeviceEnabled)
            {
                Debug.LogMessage(LogEventLevel.Information,
                    "All devices have been activated. Adding new devices is not allowed.");
                return;
            }

            foreach (var dev in devicesToAdd)
            {
                try
                {
                    Devices.Add(dev.Key, dev);
                }
                catch (ArgumentException ex)
                {
                    Debug.LogMessage(LogEventLevel.Information, "Error adding device with key {0} to Device Manager: {1}\r\nStack Trace: {2}",
                        dev.Key, ex.Message, ex.StackTrace);
                }
            }
        }
        finally
        {
            if (lockAcquired)
                Monitor.Exit(_deviceLock);
        }
    }

    /// <summary>
    /// Removes a device from the manager
    /// </summary>
    /// <param name="newDev">The device to remove</param>
    public static void RemoveDevice(IKeyed newDev)
    {
        lock (_deviceLock)
        {
            if (newDev == null)
                return;
            if (Devices.ContainsKey(newDev.Key))
                Devices.Remove(newDev.Key);
            //if (_Devices.Contains(newDev))
            //    _Devices.Remove(newDev);
            else
                Debug.LogMessage(LogEventLevel.Information, "Device manager: Device '{0}' does not exist in manager.  Cannot remove", newDev.Key);
        }
    }

    /// <summary>
    /// Returns a list of all device keys currently in the manager
    /// </summary>
    /// <returns>A list of device keys</returns>
    /// <remarks>This method provides a way to retrieve a list of all device keys currently registered in the Device Manager. It returns an enumerable collection of strings representing the keys of the devices, allowing for easy access and manipulation of the device list as needed.</remarks>
    public static IEnumerable<string> GetDeviceKeys()
    {
        //return _Devices.Select(d => d.Key).ToList();
        return Devices.Keys;
    }

    /// <summary>
    /// Returns a list of all devices currently in the manager
    /// </summary> <returns>A list of devices</returns>
    public static IEnumerable<IKeyed> GetDevices()
    {
        //return _Devices.Select(d => d.Key).ToList();
        return Devices.Values;
    }

    /// <summary>
    /// GetDeviceForKey method
    /// </summary>
    public static IKeyed GetDeviceForKey(string key)
    {
        //return _Devices.FirstOrDefault(d => d.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (key != null && Devices.ContainsKey(key))
            return Devices[key];

        return null;
    }

    /// <summary>
    /// GetDeviceForKey method
    /// </summary>
    /// <typeparam name="T"></typeparam>
    public static T GetDeviceForKey<T>(string key)
    {
        //return _Devices.FirstOrDefault(d => d.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (key == null || !Devices.ContainsKey(key))
            return default;

        if (!(Devices[key] is T))
        {
            Debug.LogMessage(LogEventLevel.Error, "Device with key '{0}' is not of type '{1}'", key, typeof(T).Name);
            return default;
        }

        return (T)Devices[key];
    }
    /// <summary>
    /// Console handler that simulates com port data receive 
    /// </summary>
    /// <param name="s"></param>
    public static void SimulateComReceiveOnDevice(string s)
    {
        // devcomsim:1 xyzabc
        var match = Regex.Match(s, @"(\S*)\s*(.*)");
        if (match.Groups.Count < 3)
        {
            CrestronConsole.ConsoleCommandResponse("  Format: devsimreceive:P <device key> <string to send>");
            return;
        }
        //Debug.LogMessage(LogEventLevel.Verbose, "**** {0} - {1} ****", match.Groups[1].Value, match.Groups[2].Value);

        if (!(GetDeviceForKey(match.Groups[1].Value) is ComPortController com))
        {
            CrestronConsole.ConsoleCommandResponse("'{0}' is not a comm port device", match.Groups[1].Value);
            return;
        }
        com.SimulateReceive(match.Groups[2].Value);
    }

    /// <summary>
    /// Prints a list of routing inputs and outputs by device key.
    /// </summary>
    /// <param name="s">Device key from which to report data</param>
    public static void GetRoutingPorts(string s)
    {
        var device = GetDeviceForKey(s);

        if (device == null) return;
        var inputPorts = ((device as IRoutingInputs) != null) ? (device as IRoutingInputs).InputPorts : null;
        var outputPorts = ((device as IRoutingOutputs) != null) ? (device as IRoutingOutputs).OutputPorts : null;
        if (inputPorts != null)
        {
            CrestronConsole.ConsoleCommandResponse("Device {0} has {1} Input Ports:{2}", s, inputPorts.Count, CrestronEnvironment.NewLine);
            foreach (var routingInputPort in inputPorts)
            {
                CrestronConsole.ConsoleCommandResponse("key: {0} signalType: {1}{2}", routingInputPort.Key, routingInputPort.Type, CrestronEnvironment.NewLine);
            }
        }
        if (outputPorts == null) return;
        CrestronConsole.ConsoleCommandResponse("Device {0} has {1} Output Ports:{2}", s, outputPorts.Count, CrestronEnvironment.NewLine);
        foreach (var routingOutputPort in outputPorts)
        {
            CrestronConsole.ConsoleCommandResponse("key: {0} signalType: {1}{2}", routingOutputPort.Key, routingOutputPort.Type, CrestronEnvironment.NewLine);
        }
    }

    /// <summary>
    /// Attempts to set the debug level of a device
    /// </summary>
    /// <param name="s"></param>
    public static void SetDeviceStreamDebugging(string s)
    {
        if (String.IsNullOrEmpty(s) || s.Contains("?"))
        {
            CrestronConsole.ConsoleCommandResponse(
                "SETDEVICESTREAMDEBUG [{deviceKey}] [OFF |TX | RX | BOTH] [timeOutInMinutes]\r\n" +
                "    {deviceKey} [OFF | TX | RX | BOTH] - Device to set stream debugging on, and which setting to use\r\n" +
                "    timeOutInMinutes - Set timeout for stream debugging. Default is 30 minutes");
            return;
        }

        var args = s.Split(' ');

        var deviceKey = args[0];
        var setting = args[1];

        var timeout = String.Empty;

        if (args.Length >= 3)
        {
            timeout = args[2];
        }


        if (!(GetDeviceForKey(deviceKey) is IStreamDebugging device))
        {
            CrestronConsole.ConsoleCommandResponse("Unable to get device with key: {0}", deviceKey);
            return;
        }

        eStreamDebuggingSetting debugSetting;

        try
        {
            debugSetting = (eStreamDebuggingSetting)Enum.Parse(typeof(eStreamDebuggingSetting), setting, true);
        }
        catch
        {
            CrestronConsole.ConsoleCommandResponse("Unable to convert setting value.  Please use off/rx/tx/both");
            return;
        }

        if (!string.IsNullOrEmpty(timeout))
        {
            try
            {
                var min = Convert.ToUInt32(timeout);

                device.StreamDebugging.SetDebuggingWithSpecificTimeout(debugSetting, min);
                CrestronConsole.ConsoleCommandResponse("Device: '{0}' debug level set to {1} for {2} minutes", deviceKey, debugSetting, min);

            }
            catch (Exception e)
            {
                CrestronConsole.ConsoleCommandResponse("Unable to convert minutes or settings value.  Please use an integer value for minutes. Error: {0}", e);
            }
        }
        else
        {
            device.StreamDebugging.SetDebuggingWithDefaultTimeout(debugSetting);
            CrestronConsole.ConsoleCommandResponse("Device: '{0}' debug level set to {1} for default time (30 minutes)", deviceKey, debugSetting);
        }
    }

    /// <summary>
    /// Sets stream debugging settings to off for all devices
    /// </summary>
    public static void DisableAllDeviceStreamDebugging()
    {
        foreach (var device in AllDevices)
        {
            if (device is IStreamDebugging streamDevice)
            {
                streamDevice.StreamDebugging.SetDebuggingWithDefaultTimeout(eStreamDebuggingSetting.Off);
            }
        }
    }
}