using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.Platform.Recording;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// While nothing changes on the screen a recording sends the same picture again and again, without copying it,
/// and the memory of a picture the encoder has finished with takes a later one. Neither may change what the clip
/// shows, or when.
/// </summary>
public sealed class RecordingRepeatedFrameTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARepeatedFrameShowsThePictureBeforeItAtItsOwnTime(bool hardware)
    {
        const int Width = 320, Height = 180, Stride = Width * 4, Fps = 30, Frames = 45, ChangesEvery = 5;
        string root = OwnedTestDirectory.Create("mc-recording-repeat-");
        try
        {
            string clip = Path.Combine(root, "clip.mp4");
            byte[] pixels = new byte[Stride * Height], unread = new byte[pixels.Length];
            using (var encoder = new MediaFoundationVideoEncoder(
                new VideoEncoderOptions(clip, Width, Height, Fps, VideoEncoderOptions.DeriveBitrate(Width, Height, Fps))
                {
                    SurvivesInterruption = true,
                    AllowHardwareEncoder = hardware,
                },
                NullLogger.Instance))
            {
                for (int frame = 0; frame < Frames; frame++)
                {
                    bool repeated = frame % ChangesEvery != 0;
                    if (!repeated) FrameIndexClip.Draw(pixels, Width, Height, Stride, frame);
                    // The pixels of a repeated frame are not looked at: black here.
                    encoder.WriteFrame(new EncoderFrame(repeated ? unread : pixels, Width, Height, Stride, Time(frame))
                    {
                        RepeatsPrevious = repeated,
                    });
                }

                encoder.Complete();
            }

            using var reader = new MediaFoundationVideoFrameReader(clip);
            for (int frame = 0; frame < Frames; frame++)
            {
                DecodedVideoFrame shown = reader.ReadFrameAt(Time(frame) + 1);
                Assert.Equal(Time(frame), shown.TimestampMs, 1.0);
                Assert.Equal(frame - (frame % ChangesEvery),
                    FrameIndexClip.Read(shown.Pixels, shown.Width, shown.Height, shown.Stride));
            }
        }
        finally
        {
            OwnedTestDirectory.Delete(root);
        }

        static double Time(int frame) => frame * 1000.0 / Fps;
    }

    /// <summary>
    /// The pictures come faster than they are encoded, so some are still being read when the next one is written:
    /// every frame shows its own picture from top to bottom, and nothing of a later one.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AChangingScreenNeverMixesTwoPictures(bool hardware)
    {
        const int Width = 1280, Height = 720, Stride = Width * 4, Fps = 60, Frames = 90;
        string root = OwnedTestDirectory.Create("mc-recording-change-");
        try
        {
            string clip = Path.Combine(root, "clip.mp4");
            byte[] code = new byte[Stride * 6], pixels = new byte[Stride * Height];
            using (var encoder = new MediaFoundationVideoEncoder(
                new VideoEncoderOptions(clip, Width, Height, Fps, VideoEncoderOptions.DeriveBitrate(Width, Height, Fps))
                {
                    AllowHardwareEncoder = hardware,
                },
                NullLogger.Instance))
            {
                for (int frame = 0; frame < Frames; frame++)
                {
                    // The first row is the bar code of the frame; it fills the whole picture here.
                    FrameIndexClip.Draw(code, Width, 6, Stride, frame);
                    for (int y = 0; y < Height; y++) Buffer.BlockCopy(code, 0, pixels, y * Stride, Stride);
                    encoder.WriteFrame(new EncoderFrame(pixels, Width, Height, Stride, Time(frame)));
                }

                encoder.Complete();
            }

            using var reader = new MediaFoundationVideoFrameReader(clip);
            for (int frame = 0; frame < Frames; frame++)
            {
                DecodedVideoFrame shown = reader.ReadFrameAt(Time(frame) + 1);
                // Read looks at the row a twelfth of the way down the height it is given.
                foreach (int row in new[] { 8, 180, 360, 540, 712 })
                    Assert.Equal(frame, FrameIndexClip.Read(shown.Pixels, shown.Width, row * 12, shown.Stride));
            }
        }
        finally
        {
            OwnedTestDirectory.Delete(root);
        }

        static double Time(int frame) => frame * 1000.0 / Fps;
    }
}
