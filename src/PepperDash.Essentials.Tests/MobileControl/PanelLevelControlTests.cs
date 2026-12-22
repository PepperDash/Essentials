using FluentAssertions;
using PepperDash.Essentials.Touchpanel;
using Xunit;

namespace PepperDash.Essentials.Tests.MobileControl;

public class PanelLevelControlTests
{
    private ushort _level;
    private bool _muted;

    private PanelLevelControl Level(bool canMute) => new(
        "volume", "Volume", () => _level, level => _level = level, _ => { }, _ => { },
        canMute ? () => _muted : null,
        canMute ? mute => _muted = mute : null);

    [Fact]
    public void SetVolume_SendsTheLevel()
    {
        Level(true).SetVolume(1234);

        _level.Should().Be(1234);
    }

    [Fact]
    public void Update_PublishesWhatThePanelReports()
    {
        var control = Level(true);
        _level = 40000;
        _muted = true;

        control.Update();

        control.VolumeLevelFeedback.IntValue.Should().Be(40000);
        control.MuteFeedback.BoolValue.Should().BeTrue();
    }

    [Fact]
    public void MuteToggle_FlipsTheReportedState()
    {
        var control = Level(true);

        control.MuteToggle();
        _muted.Should().BeTrue();

        control.MuteToggle();
        _muted.Should().BeFalse();
    }

    [Fact]
    public void LevelWithoutMute_IgnoresMuteAndReportsUnmuted()
    {
        var control = Level(false);

        control.MuteOn();
        control.MuteToggle();
        control.Update();

        control.MuteFeedback.BoolValue.Should().BeFalse();
    }
}
