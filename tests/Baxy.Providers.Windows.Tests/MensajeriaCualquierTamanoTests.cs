using System.Text.Json;
using Baxy.Providers.Windows.External;
using NUnit.Framework;
using Layout = Baxy.Providers.Windows.External.WindowsDesktopMessagingAutomation.ConversationLayout;
using Area = Baxy.Providers.Windows.External.WindowsDesktopMessagingAutomation.CaptureArea;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// Feria 2026-12-02 (a laptop at 125 %): the conversation was clicked and cropped at fixed logical offsets, and its real
/// edge moved with the window's width (WhatsApp's from about 326 to about 440 logical px, a single column below about
/// 700; Discord's from about 375, its list being resizable). The edges are taken from the fields UI Automation reads and
/// the column each one sits in; without them every value is the fixed one it was. Pure geometry: nothing is read,
/// clicked or captured here.
/// </summary>
[TestFixture]
public sealed class MensajeriaCualquierTamanoTests
{
    private static ClientField Field(string id, int left, int top, int width, int height, ScreenBox? column = null) =>
        new(id, new ScreenBox(left, top, width, height)) { Column = column };

    private static Layout LayoutOf(string channel, ScreenBox window, double scale, params ClientField[] fields) =>
        WindowsDesktopMessagingAutomation.ConversationLayoutOf(channel, window, scale, fields);

    private static ScreenBox Crop(Area area, string channel, ScreenBox window, double scale, Layout layout, int band = 320) =>
        WindowsDesktopMessagingAutomation.CaptureBox(area, channel, window.Width, window.Height, scale, layout, band);

    // Measured (content window 1920×1020 at 125 %): the chat search at 175,151 364×26, and the nearest ancestor in the
    // raw view as tall as half the window and narrower than it, the chat list's column, at 90,136 474×893. No composer
    // (no chat open): the conversation starts where that column ends.
    [Test]
    public void TheMeasuredChatListColumnPlacesTheConversation()
    {
        var window = new ScreenBox(0, 0, 1920, 1020);
        Layout layout = LayoutOf(
            "whatsapp", window, 1.25, Field("s", 175, 151, 364, 26, new ScreenBox(90, 136, 474, 893)));

        Assert.Multiple(() =>
        {
            Assert.That(layout.PaneLeft, Is.EqualTo(564), "the fixed offset said 500, inside the list");
            Assert.That(layout.PaneRight, Is.EqualTo(1920));
            Assert.That(Crop(Area.ChatList, "whatsapp", window, 1.25, layout).Width, Is.EqualTo(564));
            Assert.That(Crop(Area.Header, "whatsapp", window, 1.25, layout).Left, Is.EqualTo(564));
        });
    }

    // Built boxes (not measured), screen px, the window placed off the origin so window-relative maths shows:
    // the composer's field in the lower half and the column it sits in, at the sizes the laptop showed.
    private static IEnumerable<TestCaseData> Sizes()
    {
        // WhatsApp, wide window at 125 %: list to 564, conversation 564..1600.
        yield return new TestCaseData(
            "whatsapp", new ScreenBox(100, 50, 1600, 1000), 1.25,
            Field("c", 740, 980, 860, 40, new ScreenBox(664, 130, 1036, 920)), 564, 1600).SetName("WhatsAppWide");
        // WhatsApp at half the screen (944 px at 125 %): the list ends at about 326 logical (408 px), short of 500.
        yield return new TestCaseData(
            "whatsapp", new ScreenBox(0, 0, 944, 1000), 1.25,
            Field("c", 470, 930, 440, 40, new ScreenBox(408, 80, 536, 920)), 408, 944).SetName("WhatsAppHalfScreen");
        // WhatsApp in a single column (860 px at 125 %, 688 logical): the composer with no column, left of 500.
        yield return new TestCaseData(
            "whatsapp", new ScreenBox(20, 10, 860, 1000), 1.25,
            Field("c", 80, 940, 760, 40), 60, 860).SetName("WhatsAppSingleColumn");
        // Discord, the list widened to 477 px, in a 1604 px and a 1002 px window at 100 %.
        yield return new TestCaseData(
            "discord", new ScreenBox(0, 0, 1604, 1000), 1.0,
            Field("c", 530, 920, 1000, 44, new ScreenBox(477, 48, 1127, 952)), 477, 1604).SetName("DiscordWideList1604");
        yield return new TestCaseData(
            "discord", new ScreenBox(0, 0, 1002, 1000), 1.0,
            Field("c", 530, 920, 420, 44, new ScreenBox(477, 48, 525, 952)), 477, 1002).SetName("DiscordWideList1002");
        // Discord with the profile panel open at the right: the conversation's column ends at 1304.
        yield return new TestCaseData(
            "discord", new ScreenBox(0, 0, 1604, 1000), 1.0,
            Field("c", 530, 920, 740, 44, new ScreenBox(477, 48, 827, 952)), 477, 1304).SetName("DiscordRightPanel");
    }

    [TestCaseSource(nameof(Sizes))]
    public void TheComposerAndTheCropsFollowTheComposersField(
        string channel, object windowBox, double scale, object composerField, int paneLeft, int paneRight)
    {
        var window = (ScreenBox)windowBox;
        var composer = (ClientField)composerField;
        var search = Field("s", window.Left + 40, window.Top + 60, 200, 26);
        Layout layout = LayoutOf(channel, window, scale, search, composer);
        int composerLeft = composer.Box.Left - window.Left;
        ScreenBox last = Crop(Area.LastMessages, channel, window, scale, layout);

        Assert.Multiple(() =>
        {
            Assert.That(layout.PaneLeft, Is.EqualTo(paneLeft));
            Assert.That(layout.PaneLeft, Is.LessThanOrEqualTo(composerLeft));
            Assert.That(layout.PaneRight, Is.EqualTo(paneRight));
            Assert.That(window.Left + layout.ClickX, Is.InRange(composer.Box.Left, composer.Box.Left + composer.Box.Width - 1));
            Assert.That(window.Top + layout.ClickY, Is.InRange(composer.Box.Top, composer.Box.Top + composer.Box.Height - 1));
            Assert.That(layout.ComposerLeft(typedText: true), Is.EqualTo(composerLeft));
            Assert.That(layout.ComposerLeft(typedText: false), Is.EqualTo(composerLeft));
            Assert.That(Crop(Area.ComposerText, channel, window, scale, layout).Left, Is.EqualTo(composerLeft));
            Assert.That(last.Left + last.Width, Is.EqualTo(paneRight), "the last messages end at the pane's right edge");
            Assert.That(Crop(Area.LastMessages, channel, window, scale, layout, 0).Left, Is.EqualTo(paneLeft));
            foreach (Area area in new[] { Area.Header, Area.Body, Area.Composer, Area.ComposerText, Area.LastMessages })
            {
                ScreenBox crop = Crop(area, channel, window, scale, layout);
                Assert.That(crop.Left + crop.Width, Is.LessThanOrEqualTo(paneRight), area.ToString());
            }
        });
    }

    // Nothing read (the probe silent or failed): every value is the fixed one of before, at the same sizes.
    [Test]
    public void WithoutFieldsEveryValueIsTheFixedOne()
    {
        var whatsapp = new ScreenBox(100, 50, 1600, 1000);
        var discord = new ScreenBox(0, 0, 1296, 900);
        Layout w = LayoutOf("whatsapp", whatsapp, 1.25);
        Layout d = LayoutOf("discord", discord, 1.0);

        Assert.Multiple(() =>
        {
            Assert.That(w.PaneLeft, Is.EqualTo(500));
            Assert.That(w.PaneRight, Is.EqualTo(1600));
            Assert.That(w.ComposerLeft(true), Is.EqualTo(WindowsDesktopMessagingAutomation.ComposerBandLeft("whatsapp", true, 1600, 1.25)));
            Assert.That(w.ComposerLeft(false), Is.EqualTo(WindowsDesktopMessagingAutomation.ComposerBandLeft("whatsapp", false, 1600, 1.25)));
            Assert.That(w.ComposerLeft(false), Is.EqualTo((int)(WindowsDesktopMessagingAutomation.WhatsAppComposerBandLeftAt96Dpi * 1.25)));
            // (400 + 200) × 1.25 across, 56 × 1.25 above the bottom edge.
            Assert.That((w.ClickX, w.ClickY), Is.EqualTo((750, 1000 - 70)));
            Assert.That(d.PaneLeft, Is.EqualTo(320));
            Assert.That(d.PaneRight, Is.EqualTo(1296));
            Assert.That(d.ComposerLeft(true), Is.EqualTo(WindowsDesktopMessagingAutomation.ComposerBandLeft("discord", true, 1296, 1.0)));
            Assert.That(d.ComposerLeft(false), Is.EqualTo(WindowsDesktopMessagingAutomation.DiscordComposerBandLeft(1296)));
            Assert.That((d.ClickX, d.ClickY), Is.EqualTo((520, 900 - 56)));

            // The crops as CaptureRegion computed them before (1600×1000 at 125 %).
            Assert.That(Crop(Area.Composer, "whatsapp", whatsapp, 1.25, w), Is.EqualTo(new ScreenBox(587, 888, 1013, 112)));
            Assert.That(Crop(Area.ComposerText, "whatsapp", whatsapp, 1.25, w), Is.EqualTo(new ScreenBox(500, 888, 1100, 112)));
            Assert.That(Crop(Area.LastMessages, "whatsapp", whatsapp, 1.25, w), Is.EqualTo(new ScreenBox(1200, 788, 400, 100)));
            Assert.That(Crop(Area.LastMessages, "whatsapp", whatsapp, 1.25, w, 640), Is.EqualTo(new ScreenBox(800, 788, 800, 100)));
            Assert.That(Crop(Area.LastMessages, "whatsapp", whatsapp, 1.25, w, 0), Is.EqualTo(new ScreenBox(500, 788, 1100, 100)));
            Assert.That(Crop(Area.ChatList, "whatsapp", whatsapp, 1.25, w), Is.EqualTo(new ScreenBox(0, 190, 500, 810)));
            Assert.That(Crop(Area.Header, "whatsapp", whatsapp, 1.25, w), Is.EqualTo(new ScreenBox(500, 47, 525, 77)));
            Assert.That(Crop(Area.Body, "whatsapp", whatsapp, 1.25, w), Is.EqualTo(new ScreenBox(500, 80, 1100, 920)));
            Assert.That(Crop(Area.Composer, "discord", discord, 1.0, d), Is.EqualTo(new ScreenBox(427, 810, 869, 90)));
            Assert.That(Crop(Area.LastMessages, "discord", discord, 1.0, d), Is.EqualTo(new ScreenBox(320, 730, 976, 80)));
        });
    }

    // The composer is the lowest field in the window's lower half: never the chat search nor a field of the header.
    [Test]
    public void TheComposerIsTheLowestFieldOfTheLowerHalf()
    {
        var window = new ScreenBox(0, 0, 1600, 921);
        ClientField header = Field("h", 900, 118, 300, 30);
        ClientField search = Field("s", 100, 151, 300, 26);
        ClientField higher = Field("m", 600, 600, 200, 30);
        ClientField composer = Field("c", 600, 860, 800, 40);
        ClientField outside = Field("o", 600, 950, 100, 30);

        Assert.Multiple(() =>
        {
            Assert.That(WindowsDesktopMessagingAutomation.ComposerField([header, search, higher, composer, outside], window), Is.EqualTo(composer));
            Assert.That(WindowsDesktopMessagingAutomation.ComposerField([header, search], window), Is.Null);
            Assert.That(WindowsDesktopMessagingAutomation.ComposerField([], window), Is.Null);
        });
    }

    // Two fields at the bottom (a panel beside the conversation has its own): the conversation's is the left one.
    [Test]
    public void OfTwoFieldsAtTheBottomTheComposerIsTheLeftOne()
    {
        var window = new ScreenBox(0, 0, 1600, 921);
        ClientField conversation = Field("c", 500, 860, 600, 44);
        ClientField panel = Field("t", 1150, 866, 400, 44);

        Assert.Multiple(() =>
        {
            Assert.That(WindowsDesktopMessagingAutomation.ComposerField([panel, conversation], window), Is.EqualTo(conversation));
            Assert.That(WindowsDesktopMessagingAutomation.ComposerField([conversation, panel], window), Is.EqualTo(conversation));
        });
    }

    // A column that does not hold the composer across (an ancestor with a clipped or displaced box) is not the
    // conversation's: the layout is the one of a composer with no column, never a crop of 1 px.
    [Test]
    public void AColumnThatDoesNotHoldTheComposerIsNotTaken()
    {
        var window = new ScreenBox(0, 0, 1600, 1000);
        Layout none = LayoutOf("whatsapp", window, 1.25, Field("c", 700, 940, 800, 40));
        Layout endsBefore = LayoutOf("whatsapp", window, 1.25, Field("c", 700, 940, 800, 40, new ScreenBox(90, 136, 474, 850)));
        Layout startsInside = LayoutOf("whatsapp", window, 1.25, Field("c", 700, 940, 800, 40, new ScreenBox(900, 136, 700, 850)));
        Layout endsInside = LayoutOf("whatsapp", window, 1.25, Field("c", 700, 940, 800, 40, new ScreenBox(600, 136, 700, 850)));

        Assert.Multiple(() =>
        {
            Assert.That(endsBefore, Is.EqualTo(none));
            Assert.That(startsInside, Is.EqualTo(none));
            Assert.That(endsInside, Is.EqualTo(none));
            Assert.That(Crop(Area.ComposerText, "whatsapp", window, 1.25, endsBefore).Width, Is.EqualTo(900));
        });
    }

    // The normalized window fits the monitor's work area; one that already fits keeps its place.
    [TestCase(200, 300, 1000, 600, 0, 0, 1920, 1032, 1.5, 0, 0, 1920, 1032, TestName = "Fhd150")]
    [TestCase(100, 50, 900, 600, 0, 0, 1366, 728, 1.0, 86, 0, 1280, 728, TestName = "Hd100")]
    [TestCase(-9, -9, 1938, 1038, 0, 0, 1920, 1020, 1.25, -9, -9, 1600, 1000, TestName = "MaximizedThatFits")]
    [TestCase(100, 400, 1000, 500, 0, 0, 1920, 1020, 1.25, 100, 20, 1600, 1000, TestName = "LowWindowMovesUp")]
    // GetWindowRect counts the invisible resize border (about 7 logical px a side): a window of the normalized size that
    // touches the taskbar and the right edge stays where it is.
    [TestCase(329, 29, 1600, 1000, 0, 0, 1920, 1020, 1.25, 329, 29, 1600, 1000, TestName = "FlushWithItsInvisibleBorder")]
    public void TheNormalizedWindowFitsTheWorkArea(
        int x, int y, int w, int h, int ax, int ay, int aw, int ah, double scale, int ex, int ey, int ew, int eh)
    {
        var area = new ScreenBox(ax, ay, aw, ah);
        ScreenBox placed = WindowsDesktopMessagingAutomation.NormalizedPlacement(new ScreenBox(x, y, w, h), area, scale);

        Assert.Multiple(() =>
        {
            Assert.That(placed, Is.EqualTo(new ScreenBox(ex, ey, ew, eh)));
            int border = (int)(8 * scale);
            Assert.That(placed.Left + placed.Width, Is.LessThanOrEqualTo(area.Left + area.Width + border));
            Assert.That(placed.Top + placed.Height, Is.LessThanOrEqualTo(area.Top + area.Height + border));
        });
    }

    // A client that is not normalized keeps its size and place while it lies inside the monitor's work area; one that
    // leaves it (its composer under the screen's edge: the click fell on the taskbar and the reads were black) is
    // brought inside for the flow, cut to the area only when it is larger.
    [TestCase(150, 59, 1620, 929, 150, 59, 1620, 929, TestName = "InsideStays")]
    [TestCase(-10, -10, 1940, 1052, -10, -10, 1940, 1052, TestName = "MaximizedStays")]
    [TestCase(700, 400, 1400, 900, 520, 132, 1400, 900, TestName = "LowAndRightMovesIn")]
    [TestCase(960, 0, 1018, 1040, 902, 0, 1018, 1040, TestName = "PastTheRightEdgeMovesLeftOnly")]
    [TestCase(-300, -100, 1000, 700, 0, 0, 1000, 700, TestName = "PastTheLeftAndTopMovesIn")]
    [TestCase(100, 100, 2500, 1500, 0, 0, 1920, 1032, TestName = "LargerThanTheAreaIsCutToIt")]
    public void AClientThatIsNotNormalizedIsBroughtInsideTheWorkArea(
        int x, int y, int w, int h, int ex, int ey, int ew, int eh)
    {
        var area = new ScreenBox(0, 0, 1920, 1032);
        ScreenBox placed = WindowsDesktopMessagingAutomation.FlowPlacement(
            "discord", new ScreenBox(x, y, w, h), area, 1.25, WindowShow.Normal);

        Assert.That(placed, Is.EqualTo(new ScreenBox(ex, ey, ew, eh)));
    }

    // A minimized window draws nothing and has nowhere to be placed (Windows parks it at -32000): moved, its caption
    // strip showed in the corner while the flow ran. No client's is touched.
    [TestCase("discord")]
    [TestCase("whatsapp")]
    public void AMinimizedWindowIsNotPlaced(string channel)
    {
        var area = new ScreenBox(0, 0, 1920, 1032);
        var parked = new ScreenBox(-32000, -32000, 200, 35);

        Assert.That(
            WindowsDesktopMessagingAutomation.FlowPlacement(channel, parked, area, 1.25, WindowShow.Minimized),
            Is.EqualTo(parked));
    }

    // A maximized window already fills its monitor's work area, whatever its rectangle says: a client that does not
    // follow the monitor's scale reads 96 dpi on a 150 % screen, so its invisible border (12 px there) passed the
    // 8 px allowed for it and the window was cut while still maximized.
    [Test]
    public void AMaximizedClientStaysEvenWhenItsScaleIsWrong()
    {
        var area = new ScreenBox(0, 0, 1920, 1032);
        var maximized = new ScreenBox(-12, -12, 1944, 1056);

        Assert.That(
            WindowsDesktopMessagingAutomation.FlowPlacement("discord", maximized, area, 1.0, WindowShow.Maximized),
            Is.EqualTo(maximized));
    }

    // Without the monitor's work area (it could not be read) the window keeps its place, as before it was read.
    [TestCase("discord")]
    [TestCase("whatsapp")]
    public void WithoutAWorkAreaTheWindowKeepsItsPlace(string channel)
    {
        var window = new ScreenBox(700, 400, 1400, 900);
        ScreenBox placed = WindowsDesktopMessagingAutomation.FlowPlacement(
            channel, window, WindowsDesktopMessagingAutomation.NoWorkArea(window), 1.25, WindowShow.Normal);

        Assert.That((placed.Left, placed.Top), Is.EqualTo((window.Left, window.Top)));
    }

    // Windows no case above names (any place, any size, three screens): the flow's window always ends inside the work
    // area (its invisible border aside), keeps its size whenever the area holds it, and is not touched when it was inside.
    [Test]
    public void AnyWindowEndsInsideTheWorkAreaWithItsSizeWhenItFits()
    {
        var random = new Random(20261203);
        (ScreenBox Area, double Scale)[] screens =
        [
            (new ScreenBox(0, 0, 1920, 1032), 1.25),
            (new ScreenBox(0, 0, 1366, 728), 1.0),
            (new ScreenBox(1920, -200, 2560, 1392), 1.5),
        ];
        Assert.Multiple(() =>
        {
            for (int sample = 0; sample < 600; sample++)
            {
                (ScreenBox area, double scale) = screens[sample % screens.Length];
                var window = new ScreenBox(
                    area.Left + random.Next(-600, area.Width + 200),
                    area.Top + random.Next(-400, area.Height + 200),
                    random.Next(400, 3000),
                    random.Next(300, 1800));
                ScreenBox placed = WindowsDesktopMessagingAutomation.FlowPlacement(
                    "discord", window, area, scale, WindowShow.Normal);
                int border = (int)(8 * scale);
                bool acrossInside = window.Left >= area.Left - border
                    && window.Left + window.Width <= area.Left + area.Width + border;
                bool downInside = window.Top >= area.Top - border
                    && window.Top + window.Height <= area.Top + area.Height + border;
                Assert.That(placed.Left, Is.GreaterThanOrEqualTo(area.Left - border), $"{window}");
                Assert.That(placed.Top, Is.GreaterThanOrEqualTo(area.Top - border), $"{window}");
                Assert.That(placed.Left + placed.Width, Is.LessThanOrEqualTo(area.Left + area.Width + border), $"{window}");
                Assert.That(placed.Top + placed.Height, Is.LessThanOrEqualTo(area.Top + area.Height + border), $"{window}");
                // Each way apart: inside, the window keeps its place and length; past the area, it is cut to the
                // area only when it is longer.
                Assert.That(
                    (placed.Left, placed.Width),
                    Is.EqualTo(acrossInside ? (window.Left, window.Width) : (placed.Left, Math.Min(window.Width, area.Width))),
                    $"{window}");
                Assert.That(
                    (placed.Top, placed.Height),
                    Is.EqualTo(downInside ? (window.Top, window.Height) : (placed.Top, Math.Min(window.Height, area.Height))),
                    $"{window}");
            }
        });
    }

    [Test]
    public void OnlyWhatsAppIsNormalized()
    {
        var area = new ScreenBox(0, 0, 1920, 1032);
        var window = new ScreenBox(100, 50, 900, 600);

        Assert.Multiple(() =>
        {
            Assert.That(
                WindowsDesktopMessagingAutomation.FlowPlacement("whatsapp", window, area, 1.25, WindowShow.Normal),
                Is.EqualTo(WindowsDesktopMessagingAutomation.NormalizedPlacement(window, area, 1.25)));
            Assert.That(
                WindowsDesktopMessagingAutomation.FlowPlacement("discord", window, area, 1.25, WindowShow.Normal),
                Is.EqualTo(window));
        });
    }

    [Test]
    public void TheWorkersColumnIsReadWhenItComes()
    {
        using JsonDocument answer = JsonDocument.Parse(
            """
            {"ok":true,"fields":[
              {"id":"1.1","box":{"x":175,"y":151,"w":364,"h":26},"focused":false,"column":{"x":90,"y":136,"w":474,"h":893}},
              {"id":"1.2","box":{"x":700,"y":950,"w":800,"h":40},"focused":true}]}
            """);

        IReadOnlyList<ClientField> fields = UiaClientInteractionProbe.ParseFields(answer.RootElement);

        Assert.That(fields, Is.EqualTo(new[]
        {
            new ClientField("1.1", new ScreenBox(175, 151, 364, 26)) { Column = new ScreenBox(90, 136, 474, 893) },
            new ClientField("1.2", new ScreenBox(700, 950, 800, 40), HasFocus: true),
        }));
    }

    // The worker's rule, taken from the script by its syntax tree and run on the measured raw-view chain of the chat
    // search's ancestors (nearest first): the first as tall as half the root and narrower than 95 % of it.
    [Test]
    public void TheWorkerTakesTheNearestTallNarrowAncestor()
    {
        JsonElement answer = WorkerFunctions.Run(["Select-FieldColumn"], """
            $root=@{ x=0; y=0; w=1920; h=1020 }
            $chain=@(
              @{ x=175; y=151; w=364; h=26 }, @{ x=145; y=136; w=424; h=56 }, @{ x=90; y=136; w=474; h=56 },
              @{ x=90; y=136; w=474; h=893 }, @{ x=89; y=56; w=475; h=973 }, @{ x=9; y=56; w=1920; h=973 })
            $wide=@(@{ x=175; y=151; w=364; h=26 }, @{ x=9; y=56; w=1920; h=973 })
            $taken=Select-FieldColumn $root $chain
            $none=Select-FieldColumn $root $wide
            [Console]::Out.Write((@{ taken="$($taken.x),$($taken.y),$($taken.w),$($taken.h)"; none=($null -eq $none) } | ConvertTo-Json -Compress))
            """);

        Assert.Multiple(() =>
        {
            Assert.That(answer.GetProperty("taken").GetString(), Is.EqualTo("90,136,474,893"));
            Assert.That(answer.GetProperty("none").GetBoolean(), Is.True);
        });
    }
}
