using FluentAssertions;
using PepperDash.Core;
using Xunit;

namespace PepperDash.Essentials.Tests.ControlSystem;

/// <summary>
/// The configuration loads into the running program once; a later request (go, the web API's
/// loadConfig) restarts the program instead of loading on top of the devices already built.
/// </summary>
public sealed class ConfigLoadGateTests : IDisposable
{
    private readonly bool _doNotLoadBefore = Debug.DoNotLoadConfigOnNextBoot;
    private int _restarts;

    public void Dispose() => Debug.SetDoNotLoadConfigOnNextBoot(_doNotLoadBefore);

    private ConfigLoadGate NewGate(bool canRestart = true) =>
        new(() => canRestart, () => Interlocked.Increment(ref _restarts));

    [Fact]
    public void TheFirstRequest_LoadsInPlace()
    {
        var gate = NewGate();
        var loads = 0;

        gate.Run(() => { loads++; return true; });

        loads.Should().Be(1);
        _restarts.Should().Be(0);
        gate.IsLoaded.Should().BeTrue();
    }

    [Fact]
    public void ALaterRequest_RestartsTheProgram_AndLoadsTheConfigWhenItStarts()
    {
        var gate = NewGate();
        var loads = 0;
        gate.Run(() => { loads++; return true; });
        Debug.SetDoNotLoadConfigOnNextBoot(true);

        gate.Run(() => { loads++; return true; });

        loads.Should().Be(1, "nothing loads on top of the devices already built");
        _restarts.Should().Be(1);
        Debug.DoNotLoadConfigOnNextBoot.Should().BeFalse("the restarted program must load the configuration");
    }

    [Fact]
    public void ALoadThatStoppedBeforeBuildingDevices_DoesNotCount()
    {
        // The first start of a new program slot only creates its folders.
        var gate = NewGate();
        var loads = 0;
        gate.Run(() => { loads++; return false; });

        gate.Run(() => { loads++; return true; });

        loads.Should().Be(2);
        _restarts.Should().Be(0);
    }

    [Fact]
    public void RepeatedRequests_RestartOnce()
    {
        var gate = NewGate();
        gate.Run(() => true);

        gate.Run(() => true);
        gate.Run(() => true);

        _restarts.Should().Be(1);
    }

    [Fact]
    public void WhenTheProgramCantRestartItself_ItNeitherLoadsNorRestarts()
    {
        var gate = NewGate(canRestart: false);
        var loads = 0;
        gate.Run(() => { loads++; return true; });
        Debug.SetDoNotLoadConfigOnNextBoot(true);

        gate.Run(() => { loads++; return true; });

        loads.Should().Be(1);
        _restarts.Should().Be(0);
        Debug.DoNotLoadConfigOnNextBoot.Should().BeFalse("a manual restart should load the configuration");
    }

    [Fact]
    public void ARequestDuringTheFirstLoad_WaitsForIt_ThenRestarts()
    {
        var gate = NewGate();
        using var loading = new ManualResetEventSlim();
        using var finishLoad = new ManualResetEventSlim();
        var loads = 0;

        var first = Task.Run(() => gate.Run(() =>
        {
            Interlocked.Increment(ref loads);
            loading.Set();
            finishLoad.Wait(TimeSpan.FromSeconds(5));
            return true;
        }));
        loading.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();

        var second = Task.Run(() => gate.Run(() => { Interlocked.Increment(ref loads); return true; }));
        second.Wait(TimeSpan.FromMilliseconds(200)).Should().BeFalse("it waits for the load in progress");

        finishLoad.Set();
        Task.WaitAll(new[] { first, second }, TimeSpan.FromSeconds(5)).Should().BeTrue();

        loads.Should().Be(1);
        _restarts.Should().Be(1);
    }
}
