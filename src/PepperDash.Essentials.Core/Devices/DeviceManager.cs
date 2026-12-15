using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Crestron.SimplSharp;
using Crestron.SimplSharpPro;
using PepperDash.Core;
using Serilog.Events;


namespace PepperDash.Essentials.Core
{
    /// <summary>
    /// Manages the devices in the system
    /// </summary>
    public static class DeviceManager
    {
        /// <summary>
        /// Raised when all devices have been activated
        /// </summary>
        public static event EventHandler<EventArgs> AllDevicesActivated;

        /// <summary>
        /// Raised when all devices have been registered
        /// </summary>
        public static event EventHandler<EventArgs> AllDevicesRegistered;

        /// <summary>
        /// Raised at most once per activation, when every <see cref="EssentialsDevice"/> has finished
        /// its initialization (which runs on the thread pool after <see cref="AllDevicesActivated"/>).
        /// </summary>
        /// <remarks>
        /// Raised on a thread-pool thread, in no fixed order with the tie-line load: the tie lines may
        /// not be loaded yet. Startup work that routes should also wait with
        /// <see cref="RunWhenTieLinesLoaded"/>.
        /// </remarks>
        public static event EventHandler<EventArgs> AllDevicesInitialized;

        /// <summary>
        /// Raised once per load, after the control system has loaded the tie lines from config
        /// (also when the config has none). Devices are activated before the tie lines load, so a route
        /// made during or right after activation can find no path. Prefer
        /// <see cref="RunWhenTieLinesLoaded"/>, which also covers the case where the tie lines are
        /// already loaded.
        /// </summary>
        /// <remarks>
        /// Handlers run synchronously on the thread running the load, one at a time, before the actions
        /// waiting in <see cref="RunWhenTieLinesLoaded"/>. A handler that throws is logged and the rest
        /// still run.
        /// </remarks>
        public static event EventHandler<EventArgs> AllTieLinesLoaded;

        /// <summary>
        /// True once the control system has finished loading the tie lines for the current load (also if
        /// loading them failed, so nothing is left waiting). False again at the start of the next load and
        /// at a teardown (<see cref="Initialize"/>, <see cref="DeactivateAll"/>).
        /// </summary>
        public static bool AreTieLinesLoaded { get; private set; }

        private static readonly object _tieLinesLock = new object();

        private static List<Action> _runWhenTieLinesLoaded = new List<Action>();

        // Incremented by every reset, so a notification in progress can tell it was torn down.
        private static int _tieLinesGeneration;

        private static readonly object _allDevicesInitializedLock = new object();

        // Set once AllDevicesInitialized has been raised for the current activation.
        private static bool _allDevicesInitializedRaised;

        private static readonly CCriticalSection DeviceCriticalSection = new CCriticalSection();

        private static readonly CEvent AllowAddDevicesCEvent = new CEvent(false, true);

        private static readonly Dictionary<string, IKeyed> Devices = new Dictionary<string, IKeyed>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Gets or sets the AllDevices
        /// </summary>
        public static List<IKeyed> AllDevices { get { return new List<IKeyed>(Devices.Values); } }

        /// <summary>
        /// Gets or sets the AddDeviceEnabled
        /// </summary>
        public static bool AddDeviceEnabled;

        /// <summary>
        /// Initialize method
        /// </summary>
        public static void Initialize(CrestronControlSystem cs)
        {
            AddDeviceEnabled = true;
            ResetTieLinesLoaded();
            ResetAllDevicesInitialized();

            CrestronConsole.AddNewConsoleCommand(ListDeviceCommStatuses, "devcommstatus", "Lists the communication status of all devices",
                ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(ListDeviceFeedbacks, "devfb", "Lists current feedbacks",
                ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(ListDevices, "devlist", "Lists current managed devices",
                ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(DeviceJsonApi.DoDeviceActionWithJson, "devjson", "",
                ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(s => CrestronConsole.ConsoleCommandResponse(DeviceJsonApi.GetProperties(s).Replace(Environment.NewLine, "\r\n")), "devprops", "", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(s => CrestronConsole.ConsoleCommandResponse(DeviceJsonApi.GetMethods(s).Replace(Environment.NewLine, "\r\n")), "devmethods", "", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(s => CrestronConsole.ConsoleCommandResponse(DeviceJsonApi.GetApiMethods(s).Replace(Environment.NewLine, "\r\n")), "apimethods", "", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(SimulateComReceiveOnDevice, "devsimreceive",
                "Simulates incoming data on a com device", ConsoleAccessLevelEnum.AccessOperator);

            CrestronConsole.AddNewConsoleCommand(SetDeviceStreamDebugging, "setdevicestreamdebug", "set comm debug [deviceKey] [off/rx/tx/both] ([minutes])", ConsoleAccessLevelEnum.AccessOperator);
            CrestronConsole.AddNewConsoleCommand(s => DisableAllDeviceStreamDebugging(), "disableallstreamdebug", "disables stream debugging on all devices", ConsoleAccessLevelEnum.AccessOperator);
        }

        /// <summary>
        /// ActivateAll method
        /// </summary>
        public static void ActivateAll()
        {
            // Each activation raises AllDevicesInitialized once its devices have initialized.
            ResetAllDevicesInitialized();

            try
            {
                OnAllDevicesRegistered();

                DeviceCriticalSection.Enter();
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
            }
            finally
            {
                DeviceCriticalSection.Leave();
            }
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
        /// DeactivateAll method
        /// </summary>
        public static void DeactivateAll()
        {
            // Reset first: from here on, tie-lines-loaded callbacks that haven't started are skipped
            // rather than run against devices being deactivated.
            ResetTieLinesLoaded();

            try
            {
                DeviceCriticalSection.Enter();
                foreach (var d in Devices.Values.OfType<Device>())
                {
                    d.Deactivate();
                }
            }
            finally
            {
                DeviceCriticalSection.Leave();
            }
        }

        /// <summary>
        /// Marks the tie lines from config as loaded, raises <see cref="AllTieLinesLoaded"/>, and runs the
        /// actions waiting in <see cref="RunWhenTieLinesLoaded"/>. A second call in the same load does nothing.
        /// </summary>
        /// <remarks>
        /// <para>For the Essentials control system, which calls it once per load after loading the tie lines
        /// (including when the config has none), and for test harnesses that stand in for it. Devices
        /// shouldn't call it: an early call releases every waiter before the tie lines exist.</para>
        /// <para>Each handler and action that throws is logged and the rest still run. If a teardown
        /// (<see cref="DeactivateAll"/> or <see cref="Initialize"/>) happens while this runs, the handlers
        /// and actions not yet started are skipped: they belong to devices that have just been deactivated.
        /// The check is made before each one, so a teardown on another thread can still overlap the one
        /// that is running.</para>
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
                _runWhenTieLinesLoaded = new List<Action>();
                generation = _tieLinesGeneration;
            }

            var handlers = AllTieLinesLoaded?.GetInvocationList() ?? new Delegate[0];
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
        // The failure is logged against the subscriber (source).
        private static void RunTieLinesLoadedCallback(Delegate source, Action invoke, string kind)
        {
            try
            {
                invoke();
            }
            catch (Exception ex)
            {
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
        /// caller's thread, and an exception goes to the caller. Otherwise it waits, then runs on the
        /// thread running the load, after the <see cref="AllTieLinesLoaded"/> handlers and in the order the
        /// waiting actions were added; an exception is then logged and the rest still run. Don't block in it.</para>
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
                _runWhenTieLinesLoaded = new List<Action>();
                // Stops a NotifyTieLinesLoaded that is running from starting any more handlers or actions.
                _tieLinesGeneration++;
            }
        }

        private static void ListDevices(string s)
        {
            CrestronConsole.ConsoleCommandResponse($"{Devices.Count} Devices registered with Device Manager:\r\n");

            var sorted = Devices.Values.ToList();
            sorted.Sort((a, b) => a.Key.CompareTo(b.Key));

            foreach (var d in sorted)
            {
                var name = d is IKeyName ? (d as IKeyName).Name : "---";
                CrestronConsole.ConsoleCommandResponse($"  [{d.Key}] {name}\r\n");
            }
        }

        private static void ListDeviceFeedbacks(string devKey)
        {
            var dev = GetDeviceForKey(devKey);
            if (dev == null)
            {
                CrestronConsole.ConsoleCommandResponse($"Device '{devKey}' not found\r\n");
                return;
            }
            if (!(dev is IHasFeedback statusDev))
            {
                CrestronConsole.ConsoleCommandResponse($"Device '{devKey}' does not have visible feedbacks\r\n");
                return;
            }
            statusDev.DumpFeedbacksToConsole(true);
        }

        private static void ListDeviceCommStatuses(string input)
        {

            foreach (var dev in Devices.Values.OfType<ICommunicationMonitor>())
            {
                CrestronConsole.ConsoleCommandResponse($"{dev}: {dev.CommunicationMonitor.Status}\r\n");
            }
        }

        /// <summary>
        /// AddDevice method
        /// </summary>
        public static void AddDevice(IKeyed newDev)
        {
            try
            {
                if (!DeviceCriticalSection.TryEnter())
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
                DeviceCriticalSection.Leave();
            }
        }

        /// <summary>
        /// AddDevice method
        /// </summary>
        public static void AddDevice(IEnumerable<IKeyed> devicesToAdd)
        {
            try
            {
                if (!DeviceCriticalSection.TryEnter())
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
                DeviceCriticalSection.Leave();
            }
        }

        /// <summary>
        /// RemoveDevice method
        /// </summary>
        public static void RemoveDevice(IKeyed newDev)
        {
            try
            {
                DeviceCriticalSection.Enter();
                if (newDev == null)
                    return;
                if (Devices.ContainsKey(newDev.Key))
                    Devices.Remove(newDev.Key);
                //if (_Devices.Contains(newDev))
                //    _Devices.Remove(newDev);
                else
                    Debug.LogMessage(LogEventLevel.Information, "Device manager: Device '{0}' does not exist in manager.  Cannot remove", newDev.Key);
            }
            finally
            {
                DeviceCriticalSection.Leave();
            }
        }

        /// <summary>
        /// GetDeviceKeys method
        /// </summary>
        public static IEnumerable<string> GetDeviceKeys()
        {
            //return _Devices.Select(d => d.Key).ToList();
            return Devices.Keys;
        }

        /// <summary>
        /// GetDevices method
        /// </summary>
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
        /// <summary>
        /// SimulateComReceiveOnDevice method
        /// </summary>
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
        /// <summary>
        /// GetRoutingPorts method
        /// </summary>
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
        /// <summary>
        /// SetDeviceStreamDebugging method
        /// </summary>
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
        /// DisableAllDeviceStreamDebugging method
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
}