using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Pinning;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Pin;
using MyCapture.Core.Primitives;
using MyCapture.Core.Settings;
using MyCapture.Platform.Display;
using Xunit;
using static MyCapture.App.Tests.PinNativeSpeedTestWait;

namespace MyCapture.App.Tests;

/// <summary>The pin key pins what the user meant: pressed twice in a row, just before its copy arrives, or on an image file.</summary>
public sealed class PinPasteTimingTests
{
    [Fact]
    public void CopyAndPinTwiceInARowOpensBothWhileTheFirstIsStillOpening() => StaTestHost.Run(() =>
    {
        using var paste = new Paste("first");
        paste.Manager.LateCopyLimit = TimeSpan.Zero; // Selecting and copying something else takes longer than that.
        var held = new TaskCompletionSource();
        paste.Held = held.Task;
        Task running = paste.Queue.PressAsync();
        paste.Copy("second");
        Assert.True(paste.Queue.PressAsync().IsCompleted); // Remembered, once however often it is pressed.
        Assert.True(paste.Queue.PressAsync().IsCompleted);
        Assert.True(paste.Queue.IsRunning);
        Assert.Empty(paste.Pinned);

        paste.Held = null;
        held.SetResult();
        Complete(running);
        Assert.Equal(["first", "second"], paste.Pinned);
        Assert.False(paste.Queue.IsRunning);
    });

    [Fact]
    public void AnImpatientSecondPressDoesNotPinTheSameCopyTwice() => StaTestHost.Run(() =>
    {
        using var paste = new Paste("first");
        var held = new TaskCompletionSource();
        paste.Held = held.Task;
        paste.Manager.LateCopyLimit = TimeSpan.FromMilliseconds(1);
        Task running = paste.Queue.PressAsync();
        _ = paste.Queue.PressAsync();
        paste.Held = null;
        held.SetResult();
        Complete(running);
        Assert.Equal(["first"], paste.Pinned);
        Assert.Equal([PasteResult.Pinned, PasteResult.AlreadyPinned], paste.Results);

        // Pressed after the pin is open, the key pins the same copy once more, as before.
        Complete(paste.Queue.PressAsync());
        Assert.Equal(["first", "first"], paste.Pinned);
    });

    [Fact]
    public void TheKeyWaitsForTheCopyWhenTheLastOneIsStillPinned() => StaTestHost.Run(() =>
    {
        using var paste = new Paste("first");
        Complete(paste.Queue.PressAsync());
        // Ctrl+C is on its way: the clipboard changes only after the key was pressed.
        paste.CopyAfter(checks: 3, "second");
        Complete(paste.Queue.PressAsync());
        Assert.Equal(["first", "second"], paste.Pinned);

        // Once its pin is closed, the same copy comes back at once.
        paste.Manager.LateCopyLimit = TimeSpan.FromMinutes(1);
        paste.Manager.SnapshotOpenPinWindows().Single(pin => pin.OriginalText == "second").Close();
        Assert.True(paste.Queue.PressAsync().IsCompletedSuccessfully);
        Assert.Equal(["first", "second"], paste.Pinned);
    });

    [Theory]
    [InlineData(10_000, "second", 2)]
    [InlineData(0, "first", 1)] // Too long after the key: a copy the user made since then.
    public void ACopyThatArrivesDuringTheReadIsTheOneToPin(int limit, string pinned, int reads) => StaTestHost.Run(() =>
    {
        using var paste = new Paste("first");
        paste.Manager.LateCopyLimit = TimeSpan.FromMilliseconds(limit);
        paste.CopyDuringRead = "second";
        Complete(paste.Queue.PressAsync());
        Assert.Equal([pinned], paste.Pinned);
        Assert.Equal(reads, paste.Reads);
    });

    [Fact]
    public void OneReadNeverMixesTwoCopies()
    {
        uint version = 7;
        var captured = new List<uint>();
        ClipboardImageReader.CapturedAttempt result = ClipboardImageReader.CaptureOneCopy(() => version, read =>
        {
            captured.Add(read);
            if (read == 7) version = 8; // Another copy arrives while the first is read.
            return ClipboardImageReader.CapturedAttempt.Content(null, null, read, "text " + read);
        });
        Assert.Equal([7u, 8u], captured);
        Assert.Equal("text 8", result.OriginalText);

        captured.Clear();
        ClipboardImageReader.CaptureOneCopy(() => ++version, read =>
        {
            captured.Add(read);
            return ClipboardImageReader.CapturedAttempt.NoImage();
        });
        Assert.Equal(3, captured.Count); // An application that keeps writing does not hold the key.
    }

    [Fact]
    public void OnlyACopyOfOneImageFileAndNothingElseIsReadFromTheFile() => StaTestHost.Run(() =>
    {
        const string image = @"C:\shots\보드 배치.PNG";
        ClipboardImageReader.CapturedAttempt captured = Capture([image]);
        Assert.Equal(image, captured.ImageFile);
        Assert.Equal(5u, captured.ClipboardSequence);
        Assert.Null(Capture([image, @"C:\shots\b.png"]).ImageFile);
        Assert.Null(Capture([@"C:\shots\setup.exe"]).ImageFile);
        Assert.Null(Capture([@"C:\shots"]).ImageFile);
        Assert.Null(Capture([image], text: "text").ImageFile);

        static ClipboardImageReader.CapturedAttempt Capture(string[] files, string? text = null)
        {
            var data = new DataObject(DataFormats.FileDrop, files);
            if (text is not null) data.SetData(DataFormats.UnicodeText, text);
            return ClipboardImageReader.CaptureFrom(data, 5, () => null);
        }
    });

    [Fact]
    public async Task AnImageFileBecomesAPinOfItsPictureWithTheFileAsItsSource()
    {
        string root = OwnedTestDirectory.Create("pin-image-file-");
        try
        {
            string png = Path.Combine(root, "보드 배치.png"), jpeg = Path.Combine(root, "photo.jpg");
            StaTestHost.Run(() =>
            {
                Save(new PngBitmapEncoder(), png, BitmapSource.Create(3, 2, 96, 96, PixelFormats.Bgra32, null,
                    Enumerable.Repeat(0x80FF0000, 6).ToArray(), 12), null);
                var turned = new BitmapMetadata("jpg");
                turned.SetQuery("/app1/ifd/{ushort=274}", (ushort)6); // The camera was held on its side.
                Save(new JpegBitmapEncoder(), jpeg, BitmapSource.Create(80, 40, 96, 96, PixelFormats.Bgr24, null, new byte[80 * 40 * 3], 240), turned);
            });

            PinContent content = await Pin(png);
            Assert.Equal((PinContentKind.Image, 3, 2), (content.Kind, content.PixelWidth, content.PixelHeight));
            Assert.Equal(PixelFormats.Bgra32, content.Image.Format);
            Assert.True(content.Image.IsFrozen);
            Assert.Equal(png, content.Provenance.DocumentPath);
            Assert.Equal("보드 배치.png", content.Provenance.DisplayText);
            File.Delete(png); // The pin does not hold the file.

            content = await Pin(jpeg);
            Assert.Equal((40, 80), (content.PixelWidth, content.PixelHeight));
            Assert.Equal(PixelFormats.Bgr32, content.Image.Format);
        }
        finally { OwnedTestDirectory.Delete(root); }

        static async Task<PinContent> Pin(string file)
        {
            var captured = ClipboardImageReader.CapturedAttempt.NoImage() with { ImageFile = file };
            return (await ClipboardImageReader.CompletePinAttemptAsync(captured, _ => null,
                (_, _) => throw new InvalidOperationException(), _ => throw new InvalidOperationException())).Content!;
        }

        static void Save(BitmapEncoder encoder, string path, BitmapSource picture, BitmapMetadata? metadata)
        {
            encoder.Frames.Add(BitmapFrame.Create(picture, null, metadata, null));
            using FileStream output = File.Create(path);
            encoder.Save(output);
        }
    }

    [Fact]
    public async Task AnImageFileThatCannotBeShownSaysSo()
    {
        using var language = UiText.UseLanguage("ko-KR");
        string root = OwnedTestDirectory.Create("pin-image-file-");
        try
        {
            string damaged = Path.Combine(root, "damaged.png"), wide = Path.Combine(root, "wide.png");
            File.WriteAllText(damaged, "not a picture");
            StaTestHost.Run(() =>
            {
                var encoder = new PngBitmapEncoder(); // 108 million pixels in a few kilobytes.
                encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(12_000, 9_000, 96, 96, PixelFormats.BlackWhite, null,
                    new byte[1500 * 9000], 1500)));
                using FileStream output = File.Create(wide);
                encoder.Save(output);
            });
            using var held = new ManualResetEventSlim();
            foreach (Func<Task> read in new Func<Task>[]
                     {
                         () => PinImageFile.ReadAsync(damaged), () => PinImageFile.ReadAsync(wide),
                         () => PinImageFile.ReadAsync(Path.Combine(root, "missing.png")),
                         () => PinImageFile.ReadAsync(@"\\server\share\slow.png", _ => { held.Wait(); throw new IOException(); }, TimeSpan.FromMilliseconds(20)),
                     })
            {
                NotSupportedException error = await Assert.ThrowsAsync<NotSupportedException>(read);
                Assert.Equal("이미지 파일을 열 수 없습니다. 파일이 없거나, 손상되었거나, 너무 크거나, 지원하지 않는 형식입니다.", ThemedDialog.RecoveryMessage(error));
            }
            held.Set();
        }
        finally { OwnedTestDirectory.Delete(root); }
    }

    /// <summary>A clipboard with one text at a time, pinned through the queue and the real manager.</summary>
    private sealed class Paste : IDisposable
    {
        private readonly Dictionary<uint, string> _copies = [];
        private uint _version;
        private (int Checks, string Text)? _late;

        internal Paste(string text)
        {
            var settings = new PinSettings();
            Manager = new PinManager(() => settings, saveService: null, (_, _, _, _) => Task.FromResult(true),
                _ => Task.FromResult(true), NullLogger.Instance)
            {
                ClipboardVersion = CheckVersion,
                ReadPlacementMonitorForTest = () => new MonitorInfo("fake", new RectD(0, 0, 1920, 1080), new RectD(0, 0, 1920, 1040), 96, true),
                ReadPinOrderForTest = handles => handles,
                ShowPinForTest = (_, _) => { },
                ActivatePinForTest = _ => { },
            };
            Queue = new PinPasteQueue(async again => Results.Add(await Manager.PasteFromClipboardAsync(ReadAsync, again)));
            Copy(text);
        }

        internal PinManager Manager { get; }
        internal PinPasteQueue Queue { get; }
        internal List<PasteResult> Results { get; } = [];
        internal IEnumerable<string?> Pinned => Manager.SnapshotOpenPinWindows().Select(pin => pin.OriginalText).Order();
        internal int Reads { get; private set; }
        internal Task? Held { get; set; }
        internal string? CopyDuringRead { get; set; }

        internal void Copy(string text) => _copies[++_version] = text;

        internal void CopyAfter(int checks, string text) => _late = (checks, text);

        private uint CheckVersion()
        {
            if (_late is { } late)
            {
                _late = late with { Checks = late.Checks - 1 };
                if (late.Checks == 0)
                {
                    _late = null;
                    Copy(late.Text);
                }
            }
            return _version;
        }

        private async Task<ClipboardImageReader.PinReadAttempt> ReadAsync()
        {
            Reads++;
            uint version = _version;
            string text = _copies[version];
            if (CopyDuringRead is { } next)
            {
                CopyDuringRead = null;
                Copy(next);
            }
            if (Held is { } held) await held;
            BitmapSource picture = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null, new byte[16], 8);
            picture.Freeze();
            return ClipboardImageReader.PinReadAttempt.Success(PinContent.FromText(picture, text, false)) with { ClipboardSequence = version };
        }

        public void Dispose() => Manager.CloseAllForExit();
    }
}
