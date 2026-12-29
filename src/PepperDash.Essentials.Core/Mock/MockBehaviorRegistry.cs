using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using PepperDash.Core;

namespace PepperDash.Essentials.Core.Mock;

/// <summary>
/// Finds the mock behaviors and runs them on mocked devices. A device gets the behavior for every
/// interface it implements, for as long as its lease lasts.
/// </summary>
/// <remarks>
/// <para><c>MockMode</c> creates the program's registry and connects it to the lease manager and to
/// <c>DeviceManager</c>. Leases are restored at startup before devices exist, so nothing starts until
/// <see cref="DevicesReady"/> is called.</para>
/// <para>A behavior that can't be loaded, or that throws, is logged and doesn't affect the others.</para>
/// </remarks>
public sealed class MockBehaviorRegistry
{
    private readonly object _lock = new object();
    private readonly Dictionary<string, MockBehaviorSet> _running = new Dictionary<string, MockBehaviorSet>(StringComparer.OrdinalIgnoreCase);
    private readonly List<MockBehaviorDefinition> _definitions = new List<MockBehaviorDefinition>();
    private readonly MockLeaseManager _leases;
    private readonly Func<string, IKeyed> _findDevice;
    private readonly TimeProvider _time;
    private volatile bool _ready;

    /// <summary>Creates a registry with the behaviors found in the given assemblies.</summary>
    /// <param name="assemblies">Where to look. Essentials passes only its own: plugins can't supply behaviors.</param>
    /// <param name="leases">The lease manager, to check which devices are mocked.</param>
    /// <param name="findDevice">Returns the device for a key (case ignored), or null if there is none.</param>
    /// <param name="time">The clock behaviors' timers use. Null uses the system's. Tests pass their own.</param>
    public MockBehaviorRegistry(IEnumerable<Assembly> assemblies, MockLeaseManager leases, Func<string, IKeyed> findDevice, TimeProvider time = null)
        : this((assemblies ?? throw new ArgumentNullException(nameof(assemblies))).SelectMany(ReadTypes), leases, findDevice, time)
    {
    }

    /// <summary>Creates a registry with the given behavior classes, for tests.</summary>
    internal MockBehaviorRegistry(IEnumerable<Type> behaviorTypes, MockLeaseManager leases, Func<string, IKeyed> findDevice, TimeProvider time = null)
    {
        _leases = leases ?? throw new ArgumentNullException(nameof(leases));
        _findDevice = findDevice ?? throw new ArgumentNullException(nameof(findDevice));
        _time = time ?? TimeProvider.System;

        // By name, so which of two behaviors for one interface is used doesn't change between builds.
        foreach (var type in behaviorTypes.OrderBy(t => t.FullName, StringComparer.Ordinal))
            AddDefinition(type);
    }

    /// <summary>The interfaces that have a behavior. An open generic one, such as <c>IHasInputs&lt;&gt;</c>, covers every type argument.</summary>
    public IReadOnlyCollection<Type> Interfaces => _definitions.Select(d => d.InterfaceType).ToList();

    /// <summary>
    /// The devices exist: starts the behaviors of every device with a lease, including leases restored
    /// at startup. Call it again after a reload, to move behaviors to a device that was replaced.
    /// </summary>
    public void DevicesReady()
    {
        // Before the snapshot, so a lease that starts meanwhile is either in it or starts its own.
        _ready = true;

        foreach (var key in _leases.Snapshot().Keys)
        {
            try
            {
                Start(key);
            }
            catch (Exception e)
            {
                MockBehaviorLog.Failure(key, "mock behaviors couldn't be started", e);
            }
        }
    }

    /// <summary>
    /// Starts a mocked device's behaviors. Does nothing if the device has no lease or its behaviors are
    /// already running, so mocking a device again keeps its mocked state.
    /// </summary>
    public void Start(string deviceKey)
    {
        if (!_ready || !_leases.IsMocked(deviceKey))
            return;

        var device = _findDevice(deviceKey);
        if (device == null)
        {
            MockLog.Warning(deviceKey, "no device with this key, so no mock behaviors run", MockSource.Behavior);
            return;
        }

        lock (_lock)
        {
            if (_running.TryGetValue(deviceKey, out var current) && ReferenceEquals(current.Device, device))
                return;
        }

        var created = new MockBehaviorSet(device, _definitions, _time);
        MockBehaviorSet replaced;
        lock (_lock)
        {
            // Another thread may have started them while these were being created.
            if (_running.TryGetValue(deviceKey, out replaced) && ReferenceEquals(replaced.Device, device))
                return;
            _running[deviceKey] = created;
        }

        // Behaviors are called outside the lock: they run other code, which could be waiting for it.
        replaced?.Stop();
        created.Start();

        // The lease may have ended before the set was there for Stop to find.
        if (!_leases.IsMocked(deviceKey))
        {
            Stop(deviceKey);
            Start(deviceKey);
        }
    }

    /// <summary>
    /// Stops a device's behaviors and cancels their timers. When this returns they can't set another
    /// value, so the device's mocked values can be cleared.
    /// </summary>
    public void Stop(string deviceKey)
    {
        if (string.IsNullOrEmpty(deviceKey))
            return;

        MockBehaviorSet stopped;
        lock (_lock)
        {
            if (!_running.Remove(deviceKey, out stopped))
                return;
        }
        stopped.Stop();
    }

    /// <summary>
    /// Sends a command to a mocked device's behaviors in place of the device. Each is offered it until
    /// one handles it, because a command such as <c>PowerOn</c> can be declared on a base interface of
    /// the one the behavior mocks.
    /// </summary>
    /// <param name="deviceKey">The device.</param>
    /// <param name="command">The interface method's name, such as <c>PowerOn</c>.</param>
    /// <param name="source">Where the command came from; see <see cref="MockSource"/>.</param>
    /// <param name="args">The method's arguments, if any.</param>
    /// <returns>What happened. The caller decides whether to call the real method.</returns>
    public MockCommandResult SendCommand(string deviceKey, string command, string source, params object[] args)
    {
        if (!_leases.IsMocked(deviceKey))
            return MockCommandResult.NotMocked;

        MockBehaviorSet running;
        lock (_lock)
        {
            if (!_running.TryGetValue(deviceKey, out running))
                return MockCommandResult.NotHandled;
        }

        return running.SendCommand(command, source, args ?? Array.Empty<object>());
    }

    private void AddDefinition(Type type)
    {
        try
        {
            if (!MockBehaviorDefinition.IsBehavior(type))
                return;

            var definition = MockBehaviorDefinition.Create(type, out var error);
            if (definition == null)
            {
                MockLog.Warning(MockBehaviorLog.RegistryKey, $"{type.Name} can't be used: {error}", MockSource.Behavior);
                return;
            }

            var first = _definitions.FirstOrDefault(d => d.InterfaceType == definition.InterfaceType);
            if (first != null)
            {
                MockLog.Warning(MockBehaviorLog.RegistryKey,
                    $"{type.Name} isn't used: {first.BehaviorType.Name} already mocks {definition.InterfaceType.Name}", MockSource.Behavior);
                return;
            }

            _definitions.Add(definition);
        }
        catch (Exception e)
        {
            MockBehaviorLog.Failure(MockBehaviorLog.RegistryKey, $"{type.Name} can't be used", e);
        }
    }

    private static IEnumerable<Type> ReadTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException e)
        {
            // Some types need an assembly that isn't there. The others can still be used.
            var reasons = e.LoaderExceptions.Where(l => l != null).Select(l => l.Message).Distinct();
            MockLog.Warning(MockBehaviorLog.RegistryKey,
                $"some types in {assembly.GetName().Name} couldn't be loaded: {string.Join("; ", reasons)}", MockSource.Behavior);
            return e.Types.Where(t => t != null);
        }
        catch (Exception e)
        {
            MockBehaviorLog.Failure(MockBehaviorLog.RegistryKey, $"{assembly.GetName().Name} couldn't be searched", e);
            return Type.EmptyTypes;
        }
    }
}
