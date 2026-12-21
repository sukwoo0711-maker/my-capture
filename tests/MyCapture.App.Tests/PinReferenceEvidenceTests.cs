using System.Windows.Media.Imaging;
using MyCapture.App.Pinning;
using MyCapture.App.Threading;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class PinReferenceEvidenceTests
{
    [Fact]
    public async Task CodeWithBrowserColorsRendersAsFrozenText()
    {
        const string source = "public static int Count(int[] values)\n{\n    // Read each value only once.\n    return values.Length;\n}";
        const string html = """
            <pre style="background-color: rgb(242,245,250); font-size:16px; line-height:24px"><span style="color: rgb(72,57,170)">public static int</span> <span style="color:rgb(0,92,124)">Count</span>(<span style="color: rgb(72,57,170)">int</span>[] values)
            {
                <span style="color: rgba(0,50,63,0.7)">// Read each value only once.</span>
                <span style="color: rgb(72,57,170)">return</span> values.<span style="color: rgb(0,92,124)">Length</span>;
            }</pre>
            """;
        BitmapSource? picture = await StaThreadTask.RunAsync(
            () => ClipboardCodeRenderer.TryRender(source, html, 2), "Code colour sample");
        Assert.NotNull(picture);
        Assert.True(picture.IsFrozen);
        PinOriginalSizeTests.SaveEvidence(picture, "code-rgb.png");
    }
}
