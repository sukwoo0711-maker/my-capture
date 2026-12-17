using System.Windows.Media.Imaging;
using MyCapture.Core.Capture;
using MyCapture.App.Pinning;

namespace MyCapture.App.Gallery;

internal sealed class GalleryFloatRequestedEventArgs(BitmapSource image, CaptureProvenance provenance, PinCaptureLink link) : EventArgs
{
    internal BitmapSource Image { get; } = image;
    internal CaptureProvenance Provenance { get; } = provenance;
    internal PinCaptureLink Link { get; } = link;
}
