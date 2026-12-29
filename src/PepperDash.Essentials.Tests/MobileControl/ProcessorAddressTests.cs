using System.Text;
using FluentAssertions;
using PepperDash.Essentials.WebSocketServer;
using Xunit;

namespace PepperDash.Essentials.Tests.MobileControl;

/// <summary>
/// After a power cut the program can start before the processor has an address. The user app's
/// configuration and the touchpanels must end up with the right one without restarting the program.
/// </summary>
public sealed class ProcessorAddressTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"app-config-{Guid.NewGuid():N}.json");
    private string? _address;

    public void Dispose() => File.Delete(_path);

    private AppConfigFile ConfigFile() => new(_path, () => _address!, address => $"http://{address}/mc/api");

    private static string Text(byte[] contents) => Encoding.UTF8.GetString(contents);

    [Fact]
    public void NothingIsWrittenWhileTheAddressIsUnknown()
    {
        ConfigFile().Update().Should().BeFalse();

        File.Exists(_path).Should().BeFalse();
    }

    [Fact]
    public void AnAddressThatArrivesAfterStartupIsServed()
    {
        var file = ConfigFile();
        file.Update();

        _address = "10.0.0.5";

        Text(file.Read("processor.local")).Should().Be("http://10.0.0.5/mc/api");
    }

    [Fact]
    public void AFileLeftByAnEarlierStartIsReplaced()
    {
        File.WriteAllText(_path, "http://Invalid Value/mc/api");
        _address = "10.0.0.5";

        Text(ConfigFile().Read("processor.local")).Should().Be("http://10.0.0.5/mc/api");
    }

    [Fact]
    public void WithNoAddressTheClientIsSentBackToTheHostItUsed()
    {
        Text(ConfigFile().Read("processor.local")).Should().Be("http://processor.local/mc/api");
    }

    [Fact]
    public void AChangedAddressIsServedAndAHandEditLastsUntilThen()
    {
        _address = "10.0.0.5";
        var file = ConfigFile();
        file.Update();
        File.WriteAllText(_path, "edited");

        Text(file.Read("processor.local")).Should().Be("edited");

        _address = "10.0.0.6";
        Text(file.Read("processor.local")).Should().Be("http://10.0.0.6/mc/api");
    }

    [Fact]
    public void AddressesAreAChangeWhenTheyFirstAppearAndWhenTheyDiffer()
    {
        string? lan = null, cs = "169.254.1.1";
        var addresses = new ProcessorAddresses(() => lan!, () => cs!, () => "255.255.255.0");
        addresses.Refresh();
        addresses.Lan.Should().BeNull();

        lan = "10.0.0.5";
        addresses.Refresh().Should().BeTrue();
        addresses.Lan.Should().Be("10.0.0.5");
        addresses.Refresh().Should().BeFalse();

        cs = "192.168.1.1";
        addresses.Refresh().Should().BeTrue();
        addresses.ControlSubnet.ToString().Should().Be("192.168.1.1");
    }

    [Fact]
    public void AnAddressThatCannotBeReadForAMomentIsNotAChange()
    {
        string? lan = "10.0.0.5", cs = "192.168.1.1";
        var addresses = new ProcessorAddresses(() => lan!, () => cs!, () => "255.255.255.0");
        addresses.Refresh();

        lan = cs = null;

        addresses.Refresh().Should().BeFalse();
        addresses.Lan.Should().Be("10.0.0.5");
        addresses.ControlSubnet.Should().NotBeNull();
    }
}
