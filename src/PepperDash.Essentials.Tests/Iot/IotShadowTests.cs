using FluentAssertions;
using PepperDash.Essentials.Iot;
using Xunit;

namespace PepperDash.Essentials.Tests.Iot;

/// <summary>
/// Shadows come only from the framework's fixed list, and every topic is checked against it before it is used.
/// </summary>
public class IotShadowTests
{
    private const string Thing = "test-ggv2-company-device";

    [Fact]
    public void TheFixedListHoldsOnlyEssentialsPush()
    {
        IotShadow.All.Select(s => s.Name).Should().Equal("essentials-push");
    }

    [Fact]
    public void NothingOutsideTheFrameworkCanMakeAShadow()
    {
        typeof(IotShadow).GetConstructors().Should().BeEmpty("the only shadows are the static instances on the list");
        typeof(IotShadow).IsPublic.Should().BeFalse();
    }

    [Fact]
    public void NoPublicTypeInTheIotAssemblyTakesAShadowTopicOrRawJson()
    {
        var publicTypes = typeof(IotPushDevice).Assembly.GetExportedTypes();

        var parameters = publicTypes
            .SelectMany(t => t.GetMethods().Cast<System.Reflection.MethodBase>().Concat(t.GetConstructors()))
            .Where(m => m.IsPublic)
            .SelectMany(m => m.GetParameters().Select(p => (Member: $"{m.DeclaringType!.Name}.{m.Name}", p)))
            .Where(x => x.p.Name != null && (x.p.Name.Contains("topic", StringComparison.OrdinalIgnoreCase)
                || x.p.Name.Contains("shadow", StringComparison.OrdinalIgnoreCase)
                || x.p.Name.Contains("payload", StringComparison.OrdinalIgnoreCase)
                || x.p.ParameterType == typeof(Newtonsoft.Json.Linq.JObject)))
            .Select(x => $"{x.Member}({x.p.Name})");

        parameters.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0, "update")]
    [InlineData(1, "update/accepted")]
    [InlineData(2, "update/rejected")]
    [InlineData(3, "update/delta")]
    [InlineData(4, "get")]
    [InlineData(5, "get/accepted")]
    [InlineData(6, "get/rejected")]
    public void ShadowTopics_AreBuiltFromTheList(int which, string suffix)
    {
        IotTopics.Shadow(Thing, IotShadow.EssentialsPush, (IotShadowTopic)which)
            .Should().Be($"$aws/things/{Thing}/shadow/name/essentials-push/{suffix}");
    }

    [Fact]
    public void AShadowTopicForNoShadow_IsRefused()
    {
        var act = () => IotTopics.Shadow(Thing, null!, IotShadowTopic.Update);

        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("$aws/things/" + Thing + "/shadow/name/essentials-push/update", true)]
    [InlineData("$aws/things/" + Thing + "/shadow/name/essentials-push/get", true)]
    [InlineData("essentials/v1/" + Thing + "/evt/button/pressed", true)]
    [InlineData("$aws/things/" + Thing + "/shadow/name/other/update", false)]
    [InlineData("$aws/things/" + Thing + "/shadow/update", false)]
    [InlineData("$aws/things/" + Thing + "/shadow/name/essentials-push/update/delta", false)]
    [InlineData("$aws/things/other-thing/shadow/name/essentials-push/update", false)]
    [InlineData("essentials/v1/" + Thing + "/evt/unregistered/pressed", false)]
    [InlineData("essentials/v1/" + Thing + "/evt/button/Pressed", false)]
    [InlineData("essentials/v1/" + Thing + "/evt/button/pressed/extra", false)]
    [InlineData("essentials/v1/" + Thing + "/cmd/button/press", false)]
    [InlineData("anything/else", false)]
    public void OnlyTheFrameworksOwnTopicsMayBePublished(string topic, bool allowed)
    {
        IotTopics.IsPublishAllowed(Thing, topic, new[] { "button" }).Should().Be(allowed);
    }

    [Fact]
    public void TheGuard_PassesAllowedTopicsAndRefusesTheRest()
    {
        var sink = new FakeSink { ThingName = Thing, IsConnected = true };
        var guard = new IotTopicGuard(sink, new LogOwner(), new[] { "button" });

        guard.Publish($"$aws/things/{Thing}/shadow/name/essentials-push/update", "{}", 1);
        guard.Publish($"$aws/things/{Thing}/shadow/name/not-on-the-list/update", "{}", 1);
        guard.Publish($"essentials/v1/{Thing}/evt/other/pressed", "{}", 1);

        sink.Sent.Select(p => p.Topic).Should().Equal($"$aws/things/{Thing}/shadow/name/essentials-push/update");
    }
}
