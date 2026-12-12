using Matgate.Display;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Matgate.Access.Tests;

// How large the picture of a remote desktop is encoded. A desktop that takes the window's size (RDP, most VNC servers)
// comes as it is. One that keeps its own (a Mac on 3440 x 1440) is made as small as the window shows it - its device
// pixels, zoom included -, unless "as on the machine" is chosen. Nothing is ever larger than a browser decodes.
public sealed class PictureSizeTests
{
    private static ScreenSession Session(bool canResize, string resolution = "auto", int viewWidth = 0, int viewHeight = 0)
    {
        var backend = new AppStage3Tests.FakeBackend(16, 16) { CanResize = canResize };
        return new ScreenSession(
            new ScreenTarget { Protocol = "vnc", Host = "mac", Session = "picture-size", Resolution = resolution, ViewWidth = viewWidth, ViewHeight = viewHeight },
            (_, host) => backend.With(host),
            NullLogger.Instance);
    }

    [Fact]
    public void A_desktop_that_keeps_its_size_is_made_as_small_as_the_window_shows_it()
    {
        var screen = Session(canResize: false, viewWidth: 1400, viewHeight: 900);

        Assert.Equal((1400, 586), screen.PictureSize(3440, 1440));
        Assert.Equal((1400, 788), screen.PictureSize(1920, 1080));
    }

    [Fact]
    public void Zoomed_in_it_comes_larger_up_to_the_desktops_own_size()
    {
        Assert.Equal((2800, 1172), Session(canResize: false, viewWidth: 2800, viewHeight: 1800).PictureSize(3440, 1440));
        Assert.Equal((3440, 1440), Session(canResize: false, viewWidth: 7000, viewHeight: 4500).PictureSize(3440, 1440));
    }

    [Fact]
    public void As_on_the_machine_keeps_every_pixel()
    {
        Assert.Equal((3440, 1440), Session(canResize: false, resolution: "native", viewWidth: 1400, viewHeight: 900).PictureSize(3440, 1440));
    }

    [Fact]
    public void A_desktop_that_takes_the_windows_size_comes_as_it_is()
    {
        Assert.Equal((3440, 1440), Session(canResize: true, viewWidth: 1400, viewHeight: 900).PictureSize(3440, 1440));
        Assert.Equal((1352, 1630), Session(canResize: true).PictureSize(1352, 1630));
    }

    [Fact]
    public void Without_a_window_size_only_odd_rows_and_columns_go()
    {
        Assert.Equal((3440, 1440), Session(canResize: false).PictureSize(3440, 1440));
        Assert.Equal((1366, 768), Session(canResize: false).PictureSize(1367, 769));
    }

    [Fact]
    public void Nothing_is_larger_than_a_browser_decodes()
    {
        // A Mac with a 5K display: 5120 x 2880 is more than H.264's 4096 x 2304.
        Assert.Equal((4096, 2304), Session(canResize: false).PictureSize(5120, 2880));
        Assert.Equal((4096, 2304), Session(canResize: false, resolution: "native").PictureSize(5120, 2880));
        Assert.Equal((4096, 2304), Session(canResize: true).PictureSize(5120, 2880));
    }

    [Fact]
    public void A_tiny_window_still_gets_a_picture_that_can_be_read()
    {
        Assert.Equal((478, 200), Session(canResize: false, viewWidth: 100, viewHeight: 100).PictureSize(3440, 1440));
    }

    [Fact]
    public void A_window_that_is_a_little_larger_keeps_the_picture_there_is()
    {
        var screen = Session(canResize: false, viewWidth: 1420, viewHeight: 900);

        Assert.Equal((1400, 586), screen.PictureSize(3440, 1440, 1400, 586));
        Assert.Equal((1600, 670), Session(canResize: false, viewWidth: 1600, viewHeight: 900).PictureSize(3440, 1440, 1400, 586));
    }
}
