using FluentAssertions;
using Newtonsoft.Json;
using PepperDash.Essentials.Touchpanel;
using Xunit;

namespace PepperDash.Essentials.Tests.MobileControl;

public class PanelButtonToolbarTests
{
    private static PanelButtonToolbarConfig Parse(string json) =>
        JsonConvert.DeserializeObject<PanelButtonToolbarConfig>(json)!;

    [Fact]
    public void OmittedConfig_UsesDefaultMode_AndIsNotWrittenBack()
    {
        var properties = JsonConvert.DeserializeObject<MobileControlTouchpanelProperties>("{}")!;

        PanelButtonToolbarPolicy.GetMode(properties.PanelButtonToolbar).Should().Be(PanelButtonToolbarMode.Default);
        JsonConvert.SerializeObject(properties).Should().NotContain("panelButtonToolbar");
    }

    [Theory]
    [InlineData("{}", PanelButtonToolbarMode.Default)]
    [InlineData("{\"overridePanelSettings\":true}", PanelButtonToolbarMode.Default)]
    [InlineData("{\"overridePanelSettings\":false}", PanelButtonToolbarMode.Unmanaged)]
    [InlineData("{\"overridePanelSettings\":false,\"appOpen\":{\"button1\":true}}", PanelButtonToolbarMode.Unmanaged)]
    [InlineData("{\"appHidden\":{\"visible\":true}}", PanelButtonToolbarMode.Configured)]
    public void GetMode_ReflectsConfig(string json, PanelButtonToolbarMode expected)
    {
        PanelButtonToolbarPolicy.GetMode(Parse(json)).Should().Be(expected);
    }

    [Fact]
    public void Resolve_WithoutConfig_ReturnsDefaults()
    {
        PanelButtonToolbarPolicy.Resolve(null, true).Should()
            .Be(new ResolvedButtonToolbarState(true, false, true, false, false, false, false));
        PanelButtonToolbarPolicy.Resolve(null, false).Should()
            .Be(new ResolvedButtonToolbarState(false, false, false, false, false, false, false));
    }

    [Fact]
    public void Resolve_MergesPartialStateOverDefaults()
    {
        var config = Parse("{\"appOpen\":{\"button2\":false,\"button3\":true}}");

        PanelButtonToolbarPolicy.Resolve(config, true).Should()
            .Be(new ResolvedButtonToolbarState(true, false, false, true, false, false, false));
        PanelButtonToolbarPolicy.Resolve(config, false).Should()
            .Be(new ResolvedButtonToolbarState(false, false, false, false, false, false, false));
    }
}
