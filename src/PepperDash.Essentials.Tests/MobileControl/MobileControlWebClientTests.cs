using FluentAssertions;
using Newtonsoft.Json.Linq;
using PepperDash.Essentials.Core.Config;
using PepperDash.Essentials.Core.DeviceTypeInterfaces;
using PepperDash.Essentials.Touchpanel;
using Xunit;

namespace PepperDash.Essentials.Tests.MobileControl;

/// <summary>
/// A browser-only Mobile Control client (<c>mcwebclient</c>): no panel, no IP-ID, and a fixed URL that can
/// open on a configured app route.
/// </summary>
public class MobileControlWebClientTests
{
    private const string TokenUrl = "http://10.0.0.5:50001/mc/app?token=abc123";

    private static DeviceConfig Config(string properties) => new()
    {
        Key = "tech-browser-1",
        Name = "Tech Browser",
        Type = "mcwebclient",
        Group = "touchpanel",
        Properties = JToken.Parse(properties),
    };

    [Theory]
    [InlineData("/techPin", "http://10.0.0.5:50001/mc/app/techPin?token=abc123")]
    [InlineData("techPin", "http://10.0.0.5:50001/mc/app/techPin?token=abc123")]
    [InlineData("/techPin/", "http://10.0.0.5:50001/mc/app/techPin?token=abc123")]
    [InlineData("/tech/status", "http://10.0.0.5:50001/mc/app/tech/status?token=abc123")]
    [InlineData(null, TokenUrl)]
    [InlineData("", TokenUrl)]
    [InlineData("/", TokenUrl)]
    [InlineData("  ", TokenUrl)]
    public void Insert_PutsThePathBeforeTheQuery(string? path, string expected)
    {
        AppUrlPath.Insert(TokenUrl, path!).Should().Be(expected);
    }

    [Fact]
    public void Insert_HandlesATrailingSlashAndNoQuery()
    {
        AppUrlPath.Insert("http://10.0.0.5:50001/mc/app/?token=abc", "/techPin")
            .Should().Be("http://10.0.0.5:50001/mc/app/techPin?token=abc");
        AppUrlPath.Insert("http://10.0.0.5:50001/mc/app", "/techPin")
            .Should().Be("http://10.0.0.5:50001/mc/app/techPin");
    }

    [Fact]
    public void Insert_LeavesAnEmptyUrlAlone()
    {
        AppUrlPath.Insert(null!, "/techPin").Should().BeNull();
        AppUrlPath.Insert(string.Empty, "/techPin").Should().BeEmpty();
    }

    [Fact]
    public void Factory_BuildsAClientWithNoControlBlockOrIpId()
    {
        var device = new MobileControlWebClientControllerFactory().BuildDevice(Config("""
            { "defaultRoomKey": "room-1", "useDirectServer": true, "defaultPath": "/techPin" }
            """));

        var client = device.Should().BeOfType<MobileControlWebClientController>().Subject;
        client.Should().BeAssignableTo<IMobileControlTouchpanelController>();
        client.Key.Should().Be("tech-browser-1");
        client.DefaultRoomKey.Should().Be("room-1");
        client.UseDirectServer.Should().BeTrue();
        client.ZoomRoomController.Should().BeFalse();
    }

    [Fact]
    public void Properties_DefaultToTheCloudServerAndNoPath()
    {
        var props = JToken.Parse("""{ "defaultRoomKey": "room-1" }""").ToObject<MobileControlWebClientProperties>()!;

        props.UseDirectServer.Should().BeFalse("the same default as the panel types");
        props.DefaultPath.Should().BeNull();
    }

    [Theory]
    [InlineData("{ }")]
    [InlineData("""{ "defaultRoomKey": "" }""")]
    public void Factory_RejectsAClientWithoutARoom(string properties)
    {
        // Mobile Control looks up every touchpanel device's room by this key.
        var build = () => new MobileControlWebClientControllerFactory().BuildDevice(Config(properties));

        build.Should().Throw<ArgumentException>().WithMessage("*defaultRoomKey*");
    }

    [Fact]
    public void SetAppUrl_AddsTheDefaultPathWithNoCacheBuster()
    {
        var client = new MobileControlWebClientController("tech-browser-1", "Tech Browser",
            new MobileControlWebClientProperties { DefaultRoomKey = "room-1", DefaultPath = "/techPin" });

        client.SetAppUrl(TokenUrl);
        client.SetAppUrl(TokenUrl);

        client.AppUrlFeedback.StringValue.Should().Be("http://10.0.0.5:50001/mc/app/techPin?token=abc123",
            "the URL is bookmarked, so it must not change between sends");
        client.Feedbacks.Should().Contain(client.AppUrlFeedback);
    }

    [Fact]
    public void SetAppUrl_IgnoresAnEmptyUrl()
    {
        var client = new MobileControlWebClientController("tech-browser-1", "Tech Browser",
            new MobileControlWebClientProperties { DefaultRoomKey = "room-1" });

        client.SetAppUrl(TokenUrl);
        client.SetAppUrl(string.Empty);

        client.AppUrlFeedback.StringValue.Should().Be(TokenUrl);
    }
}
