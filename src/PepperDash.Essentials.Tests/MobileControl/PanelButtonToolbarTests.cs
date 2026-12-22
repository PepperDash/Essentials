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
    public void OmittedConfig_IsNotWrittenBack()
    {
        var properties = JsonConvert.DeserializeObject<MobileControlTouchpanelProperties>("{}")!;

        properties.PanelButtonToolbar.Should().BeNull();
        JsonConvert.SerializeObject(properties).Should().NotContain("panelButtonToolbar");
    }

    [Theory]
    // config, mode on x70 (managed by default), mode on 1080 (left alone by default)
    [InlineData(null, PanelButtonToolbarMode.Default, PanelButtonToolbarMode.Unmanaged)]
    [InlineData("{}", PanelButtonToolbarMode.Default, PanelButtonToolbarMode.Unmanaged)]
    [InlineData("{\"overridePanelSettings\":true}", PanelButtonToolbarMode.Default, PanelButtonToolbarMode.Default)]
    [InlineData("{\"overridePanelSettings\":false}", PanelButtonToolbarMode.Unmanaged, PanelButtonToolbarMode.Unmanaged)]
    [InlineData("{\"overridePanelSettings\":false,\"appOpen\":{\"button1\":true}}", PanelButtonToolbarMode.Unmanaged, PanelButtonToolbarMode.Unmanaged)]
    [InlineData("{\"appOpen\":{\"button1\":true}}", PanelButtonToolbarMode.Configured, PanelButtonToolbarMode.Configured)]
    [InlineData("{\"appHidden\":{\"visible\":true}}", PanelButtonToolbarMode.Configured, PanelButtonToolbarMode.Configured)]
    public void GetMode_ReflectsConfigAndPanelFamily(string? json, PanelButtonToolbarMode x70, PanelButtonToolbarMode tsx80)
    {
        var config = json == null ? null : Parse(json);

        PanelButtonToolbarPolicy.GetMode(config, true).Should().Be(x70);
        PanelButtonToolbarPolicy.GetMode(config, false).Should().Be(tsx80);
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
