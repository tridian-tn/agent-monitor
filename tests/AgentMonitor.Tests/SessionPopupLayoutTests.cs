using System.Drawing;
using AgentMonitor.Tray;
using Xunit;

public class SessionPopupLayoutTests
{
    private const int Gap = 12;
    private static readonly Size Popup = new(340, 200);

    [Fact]
    public void Sits_just_above_a_bottom_taskbar_centred_on_the_click()
    {
        var workingArea = new Rectangle(0, 0, 1920, 1040);

        var bounds = SessionPopupLayout.Place(new Point(1000, 1060), Popup, workingArea, Gap);

        Assert.Equal(new Rectangle(830, 828, 340, 200), bounds);
    }

    [Fact]
    public void Stays_inside_the_working_area_when_the_icon_is_near_its_edge()
    {
        var workingArea = new Rectangle(0, 0, 1920, 1040);

        var bounds = SessionPopupLayout.Place(new Point(1900, 1060), Popup, workingArea, Gap);

        Assert.Equal(1920 - Gap, bounds.Right);
        Assert.Equal(1040 - Gap, bounds.Bottom);
    }

    [Fact]
    public void Sits_just_below_a_top_taskbar()
    {
        var workingArea = new Rectangle(0, 48, 1920, 1032);

        var bounds = SessionPopupLayout.Place(new Point(1800, 20), Popup, workingArea, Gap);

        Assert.Equal(48 + Gap, bounds.Top);
    }

    [Fact]
    public void Sits_just_right_of_a_left_taskbar()
    {
        var workingArea = new Rectangle(48, 0, 1872, 1080);

        var bounds = SessionPopupLayout.Place(new Point(20, 1000), Popup, workingArea, Gap);

        Assert.Equal(new Rectangle(48 + Gap, 1000 - Gap - 200, 340, 200), bounds);
    }

    [Fact]
    public void Works_on_a_monitor_left_of_the_primary()
    {
        var workingArea = new Rectangle(-1920, 0, 1920, 1040);

        var bounds = SessionPopupLayout.Place(new Point(-100, 1060), Popup, workingArea, Gap);

        Assert.Equal(new Rectangle(-Gap - 340, 828, 340, 200), bounds);
    }

    [Fact]
    public void Keeps_its_top_on_screen_when_it_is_taller_than_the_working_area()
    {
        var workingArea = new Rectangle(0, 0, 1920, 150);

        var bounds = SessionPopupLayout.Place(new Point(1000, 170), Popup, workingArea, Gap);

        Assert.Equal(Gap, bounds.Top);
    }

    [Theory]
    [InlineData(-5, "now")]          // the clocks disagree a little
    [InlineData(0, "now")]
    [InlineData(59, "now")]
    [InlineData(60, "1m")]
    [InlineData(59 * 60 + 59, "59m")]
    [InlineData(60 * 60, "1h")]
    [InlineData(24 * 60 * 60 - 1, "23h")]
    [InlineData(24 * 60 * 60, "1d")]
    [InlineData(10 * 24 * 60 * 60, "10d")]
    public void Age_is_given_in_its_largest_whole_unit(int seconds, string expected)
    {
        Assert.Equal(expected, SessionPopupLayout.FormatAge(TimeSpan.FromSeconds(seconds)));
    }
}
