using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace PepperDash.Essentials.Core.Mock;

/// <summary>A behavior class and the interface it mocks, which may be an open generic one.</summary>
internal sealed class MockBehaviorDefinition
{
    // For an open generic behavior: the position in the interface's type arguments of each of the
    // behavior's own type parameters. Null for a behavior that isn't generic.
    private readonly int[] _argumentPositions;

    private MockBehaviorDefinition(Type behaviorType, Type interfaceType, int[] argumentPositions)
    {
        BehaviorType = behaviorType;
        InterfaceType = interfaceType;
        _argumentPositions = argumentPositions;
    }

    /// <summary>The behavior class. Open if it covers an open generic interface.</summary>
    public Type BehaviorType { get; }

    /// <summary>The interface it mocks, such as <c>IHasInputs&lt;&gt;</c> for one that covers every type argument.</summary>
    public Type InterfaceType { get; }

    public static bool IsBehavior(Type type) =>
        type != null && type.IsClass && !type.IsAbstract && typeof(MockBehavior).IsAssignableFrom(type);

    /// <summary>Reads what a behavior class mocks.</summary>
    /// <returns>The definition, or null with <paramref name="error"/> saying why the class can't be used.</returns>
    public static MockBehaviorDefinition Create(Type behaviorType, out string error)
    {
        error = null;

        var mocked = behaviorType;
        while (!mocked.IsGenericType || mocked.GetGenericTypeDefinition() != typeof(MockBehavior<>))
            mocked = mocked.BaseType;
        mocked = mocked.GetGenericArguments()[0];

        if (!mocked.IsInterface)
        {
            error = $"{mocked.Name} is not an interface";
            return null;
        }

        if (behaviorType.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null) == null)
        {
            error = "it has no parameterless constructor";
            return null;
        }

        if (!behaviorType.IsGenericTypeDefinition)
            return new MockBehaviorDefinition(behaviorType, mocked, null);

        // The device's interface must supply every type parameter, and nothing else may be fixed.
        var arguments = mocked.GetGenericArguments();
        var positions = behaviorType.GetGenericArguments().Select(p => Array.IndexOf(arguments, p)).ToArray();
        if (positions.Contains(-1) || positions.Length != arguments.Length)
        {
            error = $"its type parameters don't match those of {mocked.Name}";
            return null;
        }

        return new MockBehaviorDefinition(behaviorType, mocked.GetGenericTypeDefinition(), positions);
    }

    /// <summary>True if this behavior mocks an interface a device implements.</summary>
    public bool Matches(Type deviceInterface) =>
        deviceInterface == InterfaceType
        || (_argumentPositions != null && deviceInterface.IsGenericType && deviceInterface.GetGenericTypeDefinition() == InterfaceType);

    /// <summary>Creates the behavior for an interface it matches. Throws if the class can't be created for it.</summary>
    public MockBehavior CreateFor(Type deviceInterface)
    {
        var type = BehaviorType;
        if (_argumentPositions != null)
        {
            var arguments = deviceInterface.GetGenericArguments();
            type = type.MakeGenericType(_argumentPositions.Select(p => arguments[p]).ToArray());
        }

        try
        {
            return (MockBehavior)Activator.CreateInstance(type, nonPublic: true);
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            // What the constructor threw, not that reflection was used to call it.
            throw new InvalidOperationException(e.InnerException.Message, e.InnerException);
        }
    }

    /// <summary>
    /// The behavior to use for an interface: one written for exactly that interface, or else one that
    /// covers it as an open generic.
    /// </summary>
    public static MockBehaviorDefinition Choose(IReadOnlyCollection<MockBehaviorDefinition> definitions, Type deviceInterface) =>
        definitions.FirstOrDefault(d => d.InterfaceType == deviceInterface) ?? definitions.FirstOrDefault(d => d.Matches(deviceInterface));
}
