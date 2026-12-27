using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.Core.Capture;
using MyCapture.Tests;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>Check both halves of every line against the glyphs WPF actually drew.</summary>
public sealed class AdvancedCaptureScrollKoreanTests
{
    private const int Width = 800, Height = 600, Head = 48, Split = 240, LineHeight = 18;
    private const int Stride = Width * ScrollFrame.BytesPerPixel;

    [Theory]
    [InlineData(18.3, 0.27)]
    [InlineData(18.57, 0.27)]
    [InlineData(18.57, 0.52)]
    [InlineData(18.75, 0.75)]
    [InlineData(18.9, 0.1)]
    [InlineData(19.62, 0.13)]
    [InlineData(20.3, 0.1)]
    [InlineData(21.1, 0.35)]
    [InlineData(22.75, 0.5)]
    [InlineData(23, 0.5)]
    [InlineData(24.1, 0.85)]
    [InlineData(25, 0.5)]
    [InlineData(25.5, 1)]
    [InlineData(25.9, 0.1)]
    [InlineData(25.9, 0.35)]
    [InlineData(26.1, 0.6)]
    [InlineData(27, 0.5)]
    [InlineData(27.9, 0.1)]
    [InlineData(28.83, 0.27)]
    [InlineData(29, 0.5)]
    public void DifferentBaselinesPreserveEveryStroke(double pitch, double lower) => StaTestHost.Run(() =>
    {
        byte[] glyphs = DrawRows();
        var stitcher = new ScrollStitcher(Width, ScrollStitchOptions.Default);
        int top = 0, notch = 0, turns = 1;
        stitcher.Append(View());
        while (top < 60)
        {
            top += 3 * turns;
            ScrollFrame frame = View();
            byte[] input = (byte[])frame.Pixels.Clone();
            var result = stitcher.Append(frame, notch * turns, null, default);
            Assert.Equal(ScrollAppendKind.Appended, result.Kind);
            Assert.True(input.AsSpan().SequenceEqual(frame.Pixels));
            notch = result.AppendedRows / turns;
            turns = Math.Clamp(Math.Min(stitcher.PageRows / 2, stitcher.OpenRows) / notch, 1, turns * 2);
        }

        top += 2;
        Assert.Equal(ScrollAppendKind.Appended, stitcher.Append(View(), notch * turns, null, default).Kind);
        Assert.Equal(ScrollAppendKind.NoNewContent, stitcher.Append(View(), notch * turns, null, default).Kind);
        ScrollFrame picture = stitcher.ToImage();
        for (int line = 0; line < top + ((Height - Head) / pitch); line++)
        {
            Check(line, 0, Split, 0);
            Check(line, Split, Width, lower);
        }

        void Check(int line, int left, int right, double offset)
        {
            int expected = Y(line, offset);
            if (expected + LineHeight + 8 > picture.Height) return;
            for (int y = expected - 8; y <= expected + 8; y++)
            {
                int row = 0;
                for (; row < LineHeight; row++)
                {
                    int start = ((line * LineHeight) + row) * Stride + (left * 4);
                    int dest = (y + row) * Stride + (left * 4);
                    int bytes = (right - left) * 4;
                    if (!glyphs.AsSpan(start, bytes).SequenceEqual(picture.Pixels.AsSpan(dest, bytes))) break;
                }
                if (row == LineHeight) return;
            }

            Assert.Fail($"Incomplete glyphs in column {left} on line {line} at {pitch} DIP.");
        }

        int Y(int line, double offset) => (int)Math.Round(Head + (line * pitch) + offset);

        ScrollFrame View()
        {
            var pixels = new byte[Stride * Height];
            Array.Fill(pixels, (byte)255);
            glyphs.AsSpan(100 * Stride * LineHeight, Stride * LineHeight).CopyTo(pixels.AsSpan(14 * Stride));
            pixels.AsSpan((Head - 1) * Stride, Stride).Fill(120);
            for (int line = top; Y(line - top, 0) < Height; line++)
            {
                Copy(line, 0, Split, 0);
                Copy(line, Split, Width, lower);
            }
            return new ScrollFrame(Width, Height, pixels);

            void Copy(int line, int left, int right, double offset)
            {
                int y = Y(line - top, offset);
                for (int row = 0; row < LineHeight && y + row < Height; row++)
                    glyphs.AsSpan(((line * LineHeight) + row) * Stride + (left * 4), (right - left) * 4)
                        .CopyTo(pixels.AsSpan((y + row) * Stride + (left * 4)));
            }
        }
    });

    private static byte[] DrawRows()
    {
        const int rows = 160;
        string[] labels = ["회의 일정 확인", "주간 계획 검토", "자료 전달 준비", "검색 결과 비교", "화면 캡처 정리", "신규 요청 확인", "문서 표 확인", "일정 변경 확인"];
        string[] notes = ["담당 부서와 진행 상황 및 검토 일정을 확인합니다.", "현재 페이지의 제목과 항목별 수량을 다시 확인합니다.",
            "목록의 순서와 문서의 날짜가 일치하는지 검토합니다.", "한글 문장과 숫자가 줄마다 올바르게 표시됩니다.", "두 표에 기입된 항목별 금액을 비교합니다."];
        var visual = new DrawingVisual();
        var font = new Typeface("Malgun Gothic");
        var culture = CultureInfo.GetCultureInfo("ko-KR");
        TextOptions.SetTextRenderingMode(visual, TextRenderingMode.Grayscale);
        using (DrawingContext context = visual.RenderOpen())
        {
            context.DrawRectangle(Brushes.White, null, new Rect(0, 0, Width, rows * LineHeight));
            for (int i = 0; i < rows; i++)
            {
                Write($"{i + 1:000}    {labels[((7 * i) + 1) % labels.Length]}   {2026 + (i % 12)}년", 14, 12, Brushes.Black);
                Write($"{i + 1:000}   {notes[((i * 3) + 1) % notes.Length]}   {34 + ((i * 37) % 259)}건", 248, 12.5, Brushes.DarkSlateGray);
                void Write(string text, int x, double size, Brush brush) =>
                    context.DrawText(new FormattedText(text, culture, FlowDirection.LeftToRight, font, size, brush, 1), new Point(x, i * LineHeight));
            }
        }
        var bitmap = new RenderTargetBitmap(Width, rows * LineHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var bytes = new byte[rows * LineHeight * Stride];
        bitmap.CopyPixels(bytes, Stride, 0);
        return bytes;
    }
}
