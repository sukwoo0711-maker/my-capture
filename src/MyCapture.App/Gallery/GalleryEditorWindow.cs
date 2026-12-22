using MyCapture.App.Themes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MyCapture.App.Editing;
using MyCapture.App.Ocr;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Platform.Display;

namespace MyCapture.App.Gallery;

/// <summary>Gallery-specific constructor over the shared standalone annotation editor.</summary>
internal sealed class GalleryEditorWindow : AnnotationEditorWindow
{
    internal GalleryEditorWindow(
        GalleryReeditContext context,
        IPrivacyRedactionService? privacyRedactionService = null,
        CaptureRecord? record = null,
        Func<int>? retentionHours = null,
        MonitorInfo? pointerMonitor = null)
        : base(
            (context ?? throw new ArgumentNullException(nameof(context))).Frame,
            context.CropRegion,
            context.OriginalBitmap,
            UiText.Get("Text_D9FC5F981274"),
            context.Document,
            context.AssetBitmaps,
            privacyRedactionService,
            context.Record.SourceWindowTitle,
            pointerMonitor: pointerMonitor,
            provenance: MyCapture.Core.Capture.CaptureProvenance.FromRecord(context.Record))
    {
        PartiallyRecovered = context.IsPartialRecovery;
        Editor.RestoreSavedGeometry();
        if (record is null || Content is not UIElement editor)
        {
            return;
        }

        // The base constructor already assigned the editor as this window's Content.
        // Adding that same instance to a DockPanel without disconnecting it throws
        // "Specified element is already the logical child of another element".
        Content = null;

        TimeSpan ttl = CaptureRetention.TimeToLive(new QueueSettings
        {
            ImageRetentionHours = retentionHours?.Invoke() ?? CaptureRetention.DefaultImageRetentionHours,
        });
        string countdown = CaptureRetention.FormatCountdown(
            record.RetentionReference,
            ttl,
            DateTimeOffset.Now,
            record.IsImage,
            record.IsPinned,
            record.FolderId is not null);

        var bannerText = new TextBlock
        {
            Text = countdown,
            FontSize = TypeScale.Caption,
        };
        if (TryFindResource("Font.Mono") is FontFamily mono)
        {
            bannerText.FontFamily = mono;
        }

        // Resource references follow theme changes; token brushes are swapped, not recoloured.
        if (TryFindResource("Text.Secondary") is Brush)
        {
            bannerText.SetResourceReference(TextBlock.ForegroundProperty, "Text.Secondary");
        }

        var banner = new Border
        {
            Padding = new Thickness(16, 8, 16, 8),
            Child = bannerText,
        };
        if (TryFindResource("Surface.Overlay") is Brush)
        {
            banner.SetResourceReference(Border.BackgroundProperty, "Surface.Overlay");
        }
        var root = new DockPanel();
        DockPanel.SetDock(banner, Dock.Top);
        root.Children.Add(banner);
        root.Children.Add(editor);
        Content = root;
    }
}
