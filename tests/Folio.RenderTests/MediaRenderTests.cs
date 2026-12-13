using Folio.Dom;
using Folio.Painting;
using Folio.Skia;
using Folio.Typography;
using SkiaSharp;

namespace Folio.RenderTests;

public sealed class MediaRenderTests
{
    [Theory]
    [InlineData(ColorScheme.Light, 255, 255, 255)]
    [InlineData(ColorScheme.Dark, 18, 18, 18)]
    public void ControlsAndActiveCuesPaintInBothColorSchemes(ColorScheme scheme, byte backgroundRed, byte backgroundGreen, byte backgroundBlue)
    {
        Assert.SkipWhen(!OperatingSystem.IsWindows(), "Media control goldens use the Windows Skia font and text rasterization baseline.");
        using var document = Document.Parse(
            $"<body style='margin:0;background:rgb({backgroundRed},{backgroundGreen},{backgroundBlue})'><video controls style='width:200px;height:100px'></video></body>",
            new FolioOptions { ColorScheme = scheme, Fonts = TestRenderer.Options.Fonts,
                Capabilities = new FeatureCapabilities { Media = true } });
        var video = document.Node.Descendants.OfType<ElementNode>().Single(e => e.LocalName == "video");
        video.MediaPresentation = new RenderMedia();

        var (displayList, _) = document.Paint(240, 140);
        Assert.Contains(displayList.Items, item => item.Text == "Caption");
        Assert.Contains(displayList.Items, item => item.Text is { } text && text.Contains("Ⅱ") && text.Contains("0:04 / 0:12"));

        using var rendered = HeadlessRenderer.Render(document, new RenderRequest(240, 140));
        var controlPixel = Pixel(rendered, 100, 90);
        Assert.True(controlPixel.Red < 80 && controlPixel.Green < 80 && controlPixel.Blue < 80,
            $"expected dark controls, got {controlPixel}");

        var actual = new PixelBuffer(rendered.Width, rendered.Height, rendered.Pixels.ToArray());
        var golden = $"media/runtime-controls-and-cues-{scheme.ToString().ToLowerInvariant()}";
        Assert.Null(GoldenSuite.Repo.Check(golden, actual));
    }

    [Theory]
    [InlineData("contain", 200, 50)]
    [InlineData("cover", 400, 100)]
    public void VideoFramesHonorObjectFitAndClipToTheContentBox(string fit, float expectedWidth, float expectedHeight)
    {
        using var document = Document.Parse($"<video style='margin:0;width:200px;height:100px;object-fit:{fit}'></video>",
            new FolioOptions { Fonts = TestRenderer.Options.Fonts, Capabilities = new FeatureCapabilities { Media = true } });
        var video = document.Node.Descendants.OfType<ElementNode>().Single(e => e.LocalName == "video");
        video.MediaPresentation = new RenderFrameMedia();

        var (displayList, _) = document.Paint(220, 120);
        var image = Assert.Single(displayList.Items, item => item.Kind == DisplayItemKind.Image);
        Assert.Equal(expectedWidth, image.Shape.Rect.Width, 3);
        Assert.Equal(expectedHeight, image.Shape.Rect.Height, 3);
        if (fit == "cover") Assert.Contains(displayList.Items, item => item.Kind == DisplayItemKind.PushClip);
    }

    [Theory]
    [InlineData("fill")]
    [InlineData("contain")]
    [InlineData("cover")]
    [InlineData("none")]
    [InlineData("scale-down")]
    public void VideoFrameGoldensCoverEveryObjectFitMode(string fit)
    {
        using var document = Document.Parse($"<body style='margin:0;background:#20242a'><video style='width:320px;height:180px;object-fit:{fit}'></video></body>",
            new FolioOptions { Fonts = TestRenderer.Options.Fonts, Capabilities = new FeatureCapabilities { Media = true } });
        var video = document.Node.Descendants.OfType<ElementNode>().Single(e => e.LocalName == "video");
        video.MediaPresentation = new RenderFrameMedia();
        using var rendered = HeadlessRenderer.Render(document, new RenderRequest(360, 220));
        var actual = new PixelBuffer(rendered.Width, rendered.Height, rendered.Pixels.ToArray());
        Assert.Null(GoldenSuite.Repo.Check($"media/video-frame-{fit}", actual));
    }

    [Fact]
    public void VideoPosterGoldenCoversPausedPosterState()
    {
        using var document = Document.Parse("<body style='margin:0;background:#20242a'><video style='width:320px;height:180px'></video></body>",
            new FolioOptions { Fonts = TestRenderer.Options.Fonts, Capabilities = new FeatureCapabilities { Media = true } });
        var video = document.Node.Descendants.OfType<ElementNode>().Single(e => e.LocalName == "video");
        video.MediaPresentation = new RenderPosterMedia();
        using var rendered = HeadlessRenderer.Render(document, new RenderRequest(360, 220));
        var actual = new PixelBuffer(rendered.Width, rendered.Height, rendered.Pixels.ToArray());
        Assert.Null(GoldenSuite.Repo.Check("media/video-poster", actual));
    }

    // https://www.w3.org/TR/css-backgrounds-3/#corner-clipping: a video's frame or poster is trimmed to the curve of its
    // content edge (the radii less the 5px border and 8px padding, per corner). The reference clips an unrounded video
    // with a box of those inner radii that hides its overflow. The media panel's tint fills the video's padding box, so
    // the reference's frame carries the same tint there. The border is transparent because the panel goes over the
    // border's inner edge and the reference's background under it, which blends that antialiased seam differently
    // (TheMediaPanelLeavesTheBorderAsStyled covers the border). The reference's video paints the tint once more under
    // its frame, which moves antialiased edge pixels by a level or two; an unclipped corner differs by far more.
    [Theory]
    [InlineData("fill", true)]
    [InlineData("cover", true)]
    [InlineData("fill", false)]
    public void VideoContentIsClippedToTheCurveOfItsContentEdge(string fit, bool frame)
    {
        const string Frame = "border:5px solid transparent;padding:8px;border-radius:50px 20px 36px 13px / 40px 30px 60px 20px";
        var actual = RenderVideo($"<video style='display:block;width:240px;height:120px;object-fit:{fit};{Frame}'></video>", frame);
        var expected = RenderVideo($"<div style='width:240px;height:120px;background:rgba(0,0,0,0.08);background-clip:padding-box;{Frame}'><div style='width:240px;height:120px;overflow:hidden;"
            + $"border-radius:37px 7px 23px 0 / 27px 17px 47px 7px'><video style='display:block;width:240px;height:120px;object-fit:{fit}'></video></div></div>", frame);
        var result = ImageComparer.Compare(expected, actual, new Tolerance(2, 0));
        if (!result.Passed)
            RenderOutput.Write(Path.Combine(RenderOutput.Root, "media", $"video-border-radius-{fit}-{(frame ? "frame" : "poster")}"), actual, expected, result.Diff);
        Assert.True(result.Passed, $"{result.DifferingPixels} pixels differ");
    }

    // The media panel is the video's stand-in content: it fills inside the border and leaves the border as styled.
    [Theory]
    [InlineData("frame")]
    [InlineData("poster")]
    [InlineData("idle")]
    [InlineData("controls")]
    public void TheMediaPanelLeavesTheBorderAsStyled(string state)
    {
        using var document = Document.Parse("<body style='margin:0;background:#20242a'><video style='display:block;width:240px;height:120px;"
            + "border:5px solid #fc0;border-radius:20px'></video></body>",
            new FolioOptions { Fonts = TestRenderer.Options.Fonts, Capabilities = new FeatureCapabilities { Media = true } });
        var video = document.Node.Descendants.OfType<ElementNode>().Single(e => e.LocalName == "video");
        video.MediaPresentation = state switch
        {
            "frame" => new RenderFrameMedia(),
            "poster" => new RenderPosterMedia(),
            "controls" => new RenderMedia(),
            _ => null,
        };
        using var rendered = HeadlessRenderer.Render(document, new RenderRequest(300, 180));
        var border = new SKColor(255, 204, 0);
        Assert.Equal(border, Pixel(rendered, 125, 2));
        Assert.Equal(border, Pixel(rendered, 2, 65));
        Assert.Equal(border, Pixel(rendered, 247, 65));
        Assert.Equal(border, Pixel(rendered, 125, 127));
        // Outside the rounded corner, the page shows through.
        Assert.Equal(new SKColor(32, 36, 42), Pixel(rendered, 1, 1));
    }

    private static PixelBuffer RenderVideo(string body, bool frame)
    {
        using var document = Document.Parse($"<body style='margin:0;background:#20242a'>{body}</body>",
            new FolioOptions { Fonts = TestRenderer.Options.Fonts, Capabilities = new FeatureCapabilities { Media = true } });
        var video = document.Node.Descendants.OfType<ElementNode>().Single(e => e.LocalName == "video");
        video.MediaPresentation = frame ? new RenderFrameMedia() : new RenderPosterMedia();
        using var rendered = HeadlessRenderer.Render(document, new RenderRequest(300, 180));
        return new PixelBuffer(rendered.Width, rendered.Height, rendered.Pixels.ToArray());
    }

    private static SKColor Pixel(RenderResult result, int x, int y)
    {
        var p = result.Pixels.Slice((y * result.Width + x) * 4, 4);
        return new SKColor(p[2], p[1], p[0], p[3]);
    }

    private sealed class RenderMedia : IMediaPresentation
    {
        public bool Controls => true;
        public bool Paused => false;
        public bool Muted => false;
        public double CurrentTime => 4;
        public double Duration => 12;
        public double Volume => 1;
        public IMediaPoster? Poster => null;
        public IReadOnlyList<IMediaCue> ActiveCues { get; } = [new Cue()];
        public void TogglePlayPause() { }
        public void SeekBy(double seconds) { }
        public void ToggleMute() { }
        public void SetVolume(double volume) { }
    }

    private sealed class Cue : IMediaCue
    {
        public string Text => "Caption";
    }

    private sealed class RenderFrameMedia : IMediaPresentation, IMediaFrameSource
    {
        public bool Controls => false;
        public bool Paused => false;
        public bool Muted => false;
        public double CurrentTime => 0;
        public double Duration => 1;
        public double Volume => 1;
        public IMediaPoster? Poster => null;
        public IMediaPoster? CurrentFrame { get; } = new Frame(4, 1, true);
        public IReadOnlyList<IMediaCue> ActiveCues { get; } = [];
        public void TogglePlayPause() { }
        public void SeekBy(double seconds) { }
        public void ToggleMute() { }
        public void SetVolume(double volume) { }
    }

    private sealed class RenderPosterMedia : IMediaPresentation
    {
        public bool Controls => false;
        public bool Paused => true;
        public bool Muted => false;
        public double CurrentTime => 0;
        public double Duration => 1;
        public double Volume => 1;
        public IMediaPoster? Poster { get; } = new Frame(4, 1, false);
        public IReadOnlyList<IMediaCue> ActiveCues { get; } = [];
        public void TogglePlayPause() { }
        public void SeekBy(double seconds) { }
        public void ToggleMute() { }
        public void SetVolume(double volume) { }
    }

    private sealed class Frame(int width, int height, bool frame) : IMediaPoster
    {
        public int Width => width;
        public int Height => height;
        public ReadOnlyMemory<byte> Pixels { get; } = CreatePixels(width, height, frame);

        private static byte[] CreatePixels(int width, int height, bool frame)
        {
            var pixels = new byte[width * height * 4];
            for (var i = 0; i < pixels.Length; i += 4)
            {
                pixels[i] = frame ? (byte)220 : (byte)40;
                pixels[i + 1] = frame ? (byte)80 : (byte)180;
                pixels[i + 2] = frame ? (byte)40 : (byte)220;
                pixels[i + 3] = 255;
            }
            return pixels;
        }
    }
}
