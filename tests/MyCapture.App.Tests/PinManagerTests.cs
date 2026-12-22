using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Diagnostics;
using MyCapture.App.Pinning;
using MyCapture.Core.Pin;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Platform.Display;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// PinManager bookkeeping and hide/show behaviour.
/// </summary>
/// <remarks>
/// PinWindow is a real WPF <see cref="Window"/>, so these run on a dedicated STA thread and
/// close their windows before the thread ends. The manager's counting, hide-all toggle, and
/// close-all are what is verified; the pure geometry/hit-testing is covered in the Core
/// tests where no window is needed.
/// </remarks>
public sealed class PinManagerTests : KoreanCaptionTest
{
    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = WpfTestThread.Create(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException($"STA body threw: {failure}");
        }
    }

    private static Task RunStaAsync(Func<Task> action)
    {
        var completion = new TaskCompletionSource<object?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = WpfTestThread.Create(() =>
        {
            Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(
                new DispatcherSynchronizationContext(dispatcher));

            try
            {
                Task work = action();
                _ = work.ContinueWith(
                    _ => dispatcher.BeginInvokeShutdown(DispatcherPriority.Send),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                Dispatcher.Run();
                work.GetAwaiter().GetResult();
                completion.TrySetResult(null);
            }
            catch (Exception ex)
            {
                completion.TrySetException(
                    new Xunit.Sdk.XunitException($"Async STA body threw: {ex}"));
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static BitmapSource SolidImage(int width = 64, int height = 48)
    {
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (DrawingContext ctx = visual.RenderOpen())
        {
            ctx.DrawRectangle(Brushes.CornflowerBlue, null, new Rect(0, 0, width, height));
        }

        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static PinManager NewManager() =>
        new(() => new PinSettings(), NullLogger.Instance);

    [Fact]
    public void UserZoomSignalIdentifiesThePinAndUnsubscribesWhenItCloses() => RunSta(() =>
    {
        var manager = new PinManager(() => new PinSettings { ClosedWindowRestoreLimit = 0 }, NullLogger.Instance);
        var changedPins = new List<Guid>();
        manager.UserZoomChanged += changedPins.Add;
        try
        {
            PinWindow first = manager.PinImage(SolidImage());
            PinWindow second = manager.PinImage(SolidImage());
            Assert.NotEqual(first.PracticeId, second.PracticeId);
            Assert.Empty(changedPins);
            second.State.SetZoom(1.5);
            Assert.Empty(changedPins);
            second.HandleMouseWheel(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120)
                { RoutedEvent = Mouse.MouseWheelEvent }, ModifierKeys.None);
            Assert.Equal(new[] { second.PracticeId }, changedPins);
            first.HandleMouseWheel(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120)
                { RoutedEvent = Mouse.MouseWheelEvent }, ModifierKeys.None);
            Assert.Equal(new[] { second.PracticeId, first.PracticeId }, changedPins);
            second.Close();
            var observers = typeof(PinWindow).GetField("UserZoomChanged",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(second);
            Assert.Null(observers);
        }
        finally { manager.CloseAll(); }
    });

    [Fact]
    public void PinImage_IncrementsCount()
    {
        RunSta(() =>
        {
            PinManager manager = NewManager();
            Assert.Equal(0, manager.Count);

            PinWindow first = manager.PinImage(SolidImage());
            Assert.Equal(1, manager.Count);

            manager.PinImage(SolidImage());
            Assert.Equal(2, manager.Count);

            Assert.False(first.IsClosed);
            manager.CloseAll();
            Assert.Equal(0, manager.Count);
        });
    }

    [Fact]
    public void ClosingAPin_IsPrunedFromCount()
    {
        RunSta(() =>
        {
            PinManager manager = NewManager();
            PinWindow pin = manager.PinImage(SolidImage());
            Assert.Equal(1, manager.Count);

            pin.Close();
            Assert.True(pin.IsClosed);
            Assert.Equal(0, manager.Count);

            manager.CloseAll();
        });
    }

    [Fact]
    public void HideOrShowAll_TogglesHiddenState()
    {
        RunSta(() =>
        {
            PinManager manager = NewManager();
            manager.PinImage(SolidImage());
            manager.PinImage(SolidImage());

            Assert.False(manager.AreHidden);

            manager.HideOrShowAll();
            Assert.True(manager.AreHidden);

            manager.HideOrShowAll();
            Assert.False(manager.AreHidden);

            manager.CloseAll();
        });
    }

    [Fact]
    public void HideOrShowAll_NoPins_DoesNothing()
    {
        RunSta(() =>
        {
            PinManager manager = NewManager();
            manager.HideOrShowAll();
            Assert.False(manager.AreHidden);
        });
    }

    [Fact]
    public void CloseAll_ResetsHiddenState()
    {
        RunSta(() =>
        {
            PinManager manager = NewManager();
            manager.PinImage(SolidImage());
            manager.HideOrShowAll();
            Assert.True(manager.AreHidden);

            manager.CloseAll();
            Assert.False(manager.AreHidden);
            Assert.Equal(0, manager.Count);
        });
    }

    [Fact]
    public void PinViewState_InitialSizeMatchesImageAtFit()
    {
        RunSta(() =>
        {
            PinManager manager = NewManager();
            double scale = MonitorEnumerator.GetFromCursor().ScaleFactor;
            scale = scale <= 0 ? 1.0 : scale;
            try
            {
                PinWindow pin = manager.PinImage(SolidImage(64, 48));

                // A 1:1 image preserves physical pixels; DIP size depends on monitor scaling.
                Assert.Equal(1.0, pin.State.Zoom, 6);
                Assert.Equal(64, pin.State.WidthDip * scale, 3);
                Assert.Equal(48, pin.State.HeightDip * scale, 3);
            }
            finally
            {
                manager.CloseAll();
            }
        });
    }

    [Fact]
    public void ToggleClickThroughUnderCursor_NoPinUnderCursor_ReturnsFalse()
    {
        RunSta(() =>
        {
            PinManager manager = NewManager();
            // No pins at all: nothing under the cursor.
            Assert.False(manager.ToggleClickThroughUnderCursor());
        });
    }

    [Fact]
    public void HideOrShowAll_RevealClearsClickThrough_MakesHiddenPinInteractiveAgain()
    {
        RunSta(() =>
        {
            PinManager manager = NewManager();
            PinWindow pin = manager.PinImage(SolidImage());

            // The pin turns on click-through (as the context menu would), which carries
            // WS_EX_TRANSPARENT and leaves no mouse path to reverse it when the global
            // toggle hotkey is unassigned.
            Assert.True(pin.ToggleClickThrough());
            Assert.True(pin.State.IsClickThrough);

            // Two Shift+F3 presses = hide, then reveal. Revealing is the documented safety
            // escape: it clears click-through so the pin is interactive again.
            manager.HideOrShowAll();
            Assert.True(manager.AreHidden);

            manager.HideOrShowAll();
            Assert.False(manager.AreHidden);

            Assert.False(pin.State.IsClickThrough);

            manager.CloseAll();
        });
    }

    [Fact]
    public void ClearClickThroughAll_ReachesEveryPinTheMouseCannotAndKeepsHiddenPinsHidden()
    {
        RunSta(() =>
        {
            PinManager manager = NewManager();
            PinWindow first = manager.PinImage(SolidImage());
            PinWindow second = manager.PinImage(SolidImage());
            PinWindow ordinary = manager.PinImage(SolidImage());
            try
            {
                Assert.Equal(0, manager.ClickThroughCount);
                Assert.True(first.ToggleClickThrough());
                Assert.True(second.ToggleClickThrough());
                Assert.Equal(2, manager.ClickThroughCount);
                Assert.True(WindowStyleFacade.IsClickThrough(first.Handle));

                // The tray command: every click-through pin takes clicks again, hidden ones too,
                // and hiding stays the user's choice.
                manager.HideOrShowAll();
                Assert.Equal(2, manager.ClearClickThroughAll());
                Assert.True(manager.AreHidden);
                foreach (PinWindow pin in new[] { first, second, ordinary })
                {
                    Assert.False(pin.State.IsClickThrough);
                    Assert.False(WindowStyleFacade.IsClickThrough(pin.Handle));
                }

                Assert.Equal(0, manager.ClickThroughCount);
                Assert.Equal(0, manager.ClearClickThroughAll());
            }
            finally
            {
                manager.CloseAll();
            }
        });
    }

    [Fact]
    public void ShowFeedback_AutoHidesOnTimerTick_AndStopsOnClose()
    {
        RunSta(() =>
        {
            PinManager manager = NewManager();
            PinWindow pin = manager.PinImage(SolidImage());

            // Any action that surfaces feedback (here: a zoom via the state mirror) makes
            // the overlay visible and arms the auto-hide timer.
            pin.ToggleClickThrough();
            Assert.True(pin.IsFeedbackVisible);
            Assert.True(pin.IsFeedbackTimerRunning);

            // Firing the tick immediately (no brittle sleep) hides the overlay and stops
            // the timer.
            pin.ForceFeedbackTimeoutForTest();
            Assert.False(pin.IsFeedbackVisible);
            Assert.False(pin.IsFeedbackTimerRunning);

            // Re-showing feedback re-arms the timer; closing must stop it.
            pin.ToggleClickThrough();
            Assert.True(pin.IsFeedbackTimerRunning);

            pin.Close();
            Assert.False(pin.IsFeedbackTimerRunning);

            manager.CloseAll();
        });
    }

    [Fact]
    public void CtrlSingleClick_DoesNotOverwriteClipboard()
    {
        RunSta(() =>
        {
            PinManager manager = NewManager();
            var input = new SyntheticPinDragInput { Modifiers = ModifierKeys.Control };
            manager.CreateDragInputForTest = () => input;
            BitmapSource? copied = null;
            PinWindow pin = manager.PinImage(SolidImage());
            pin.CopyRequested += (_, request) => copied = request.Image;

            // A single Ctrl+click never overwrites the clipboard, and it starts no drag.
            input.Down(pin);
            Assert.False(input.Captured);
            Assert.Null(copied);

            manager.CloseAll();
        });
    }

    [Fact]
    public void CtrlDoubleClick_CancelsPendingCopy_AndRequestsOcr()
    {
        RunSta(() =>
        {
            PinManager manager = NewManager();
            var input = new SyntheticPinDragInput { Modifiers = ModifierKeys.Control };
            manager.CreateDragInputForTest = () => input;
            bool copied = false;
            BitmapSource? ocrImage = null;
            PinWindow pin = manager.PinImage(SolidImage());
            pin.CopyRequested += (_, _) => copied = true;
            pin.OcrRequested += (_, image) => ocrImage = image;

            // The first press of a Ctrl+double-click copies nothing, and the second requests OCR
            // instead of copying the image — the two never race the clipboard.
            input.Down(pin);
            Assert.Null(ocrImage);
            input.DoubleClick(pin);
            Assert.False(copied);
            Assert.NotNull(ocrImage);

            manager.CloseAll();
        });
    }

    [Fact]
    public Task RenderedTableCtrlDoubleClick_CopiesExactSourceInsteadOfImageOrOcr()
    {
        return RunStaAsync(async () =>
        {
            const string source = "제품\t수량\r\n연필\t3\r\n";
            bool imageCopied = false;
            bool ocrRequested = false;
            string? copiedText = null;
            var manager = new PinManager(
                () => new PinSettings(),
                null,
                (_, _) =>
                {
                    imageCopied = true;
                    return Task.FromResult(true);
                },
                text =>
                {
                    copiedText = text;
                    return Task.FromResult(true);
                },
                NullLogger.Instance);
            manager.OcrRequested += (_, _) => ocrRequested = true;
            var input = new SyntheticPinDragInput { Modifiers = ModifierKeys.Control };
            manager.CreateDragInputForTest = () => input;
            PinWindow pin = manager.PinRenderedText(SolidImage(), source, isTable: true);

            input.Down(pin);
            Assert.Null(copiedText);
            input.DoubleClick(pin);

            Task<bool>? operation = manager.LastTextCopyOperationForTest;
            Assert.NotNull(operation);
            Assert.True(await operation!);
            Assert.False(imageCopied);
            Assert.False(ocrRequested);
            Assert.Equal(source, copiedText);
            Assert.Equal(source, pin.OriginalText);
            Assert.Equal(PinContentKind.Table, pin.ContentKind);
            Assert.Equal(64, pin.State.WidthDip, 3);
            Assert.Equal(48, pin.State.HeightDip, 3);

            ContextMenu menu = Assert.IsType<ContextMenu>(pin.ContextMenu);
            List<string> headers = menu.Items
                .OfType<MenuItem>()
                .Select(item => item.Header?.ToString() ?? string.Empty)
                .ToList();
            Assert.Contains("원문 텍스트 복사", headers);
            Assert.DoesNotContain("모든 텍스트 복사", headers);

            manager.CloseAll();
        });
    }

    [Fact]
    public void PinManager_ForwardsOcrRequestedFromPin()
    {
        RunSta(() =>
        {
            PinManager manager = NewManager();
            BitmapSource? bubbled = null;
            manager.OcrRequested += (_, image) => bubbled = image;

            PinWindow pin = manager.PinImage(SolidImage());

            pin.SimulateCtrlDoubleClickForTest();
            Assert.NotNull(bubbled);

            manager.CloseAll();
        });
    }

    [Fact]
    public void PinContextMenu_BeginsWithEditAndSaveCommandsAndDocumentedGestures()
    {
        RunSta(() =>
        {
            PinManager manager = NewManager();
            PinWindow pin = manager.PinImage(SolidImage());
            ContextMenu menu = Assert.IsType<ContextMenu>(pin.ContextMenu);

            MenuItem edit = Assert.IsType<MenuItem>(menu.Items[0]);
            Assert.Equal("편집", edit.Header);
            Assert.Equal("Ctrl+E", edit.InputGestureText);

            MenuItem saveAs = Assert.IsType<MenuItem>(menu.Items[1]);
            Assert.Equal("다른 이름으로 저장…", saveAs.Header);
            Assert.Equal("Ctrl+Shift+S", saveAs.InputGestureText);

            MenuItem quickSave = Assert.IsType<MenuItem>(menu.Items[2]);
            Assert.Equal("빠른 저장", quickSave.Header);
            Assert.Equal("Ctrl+S", quickSave.InputGestureText);

            // The shared theme contract separately verifies Icon.SaveAs and Icon.Save are
            // shipped geometries. Both save commands intentionally consume those
            // existing vector assets instead of adding bitmap artwork.
            manager.CloseAll();
        });
    }

    [Fact]
    public void SaveRequest_ForwardsTheOriginalFrozenSourceBitmap()
    {
        RunSta(() =>
        {
            PinManager manager = NewManager();
            BitmapSource source = SolidImage(37, 23);
            PinWindow pin = manager.PinImage(source);
            PinSaveRequestedEventArgs? request = null;
            pin.SaveRequested += (_, args) => request = args;

            pin.SimulateSaveRequestForTest(PinSaveMode.SaveAs);

            Assert.NotNull(request);
            Assert.Equal(PinSaveMode.SaveAs, request!.Mode);
            Assert.Same(source, request.Image);
            Assert.True(request.Image.IsFrozen);
            Assert.Equal(37, request.Image.PixelWidth);
            Assert.Equal(23, request.Image.PixelHeight);

            manager.CloseAll();
        });
    }

    [Fact]
    public Task PinContextMenu_SaveCommands_RouteThroughManagerToRealSaveService()
    {
        return RunStaAsync(async () =>
        {
            using var temp = new TempDirectory();
            var settings = new AppSettings();
            settings.Export.FileNamePattern = "pin-from-manager";
            AppPaths paths = AppPaths.CreateForRoot(temp.Path);
            var saveService = new PinImageSaveService(
                () => settings,
                () => paths,
                NullLogger<PinImageSaveService>.Instance);
            string saveAsPath = Path.Combine(temp.Path, "chosen-by-context-menu.png");
            Window? saveAsOwner = null;
            saveService.SaveAsPrompt = (owner, _) =>
            {
                saveAsOwner = owner;
                return saveAsPath;
            };

            var manager = new PinManager(
                () => settings.Pin,
                saveService,
                NullLogger.Instance);
            PinWindow pin = manager.PinImage(SolidImage(37, 23));
            ContextMenu menu = Assert.IsType<ContextMenu>(pin.ContextMenu);

            MenuItem saveAs = Assert.Single(menu.Items.OfType<MenuItem>(), item => item.InputGestureText == "Ctrl+Shift+S");
            saveAs.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Task<PinSaveResult>? saveAsOperation = manager.LastSaveOperationForTest;
            Assert.NotNull(saveAsOperation);
            PinSaveResult saveAsResult = await saveAsOperation;

            Assert.Equal(PinSaveStatus.Saved, saveAsResult.Status);
            Assert.Equal(saveAsPath, saveAsResult.Path);
            Assert.Same(pin, saveAsOwner);
            AssertPngDimensions(saveAsPath, 37, 23);

            MenuItem quickSave = Assert.Single(menu.Items.OfType<MenuItem>(), item => item.InputGestureText == "Ctrl+S");
            quickSave.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Task<PinSaveResult>? quickSaveOperation = manager.LastSaveOperationForTest;
            Assert.NotNull(quickSaveOperation);
            Assert.NotSame(saveAsOperation, quickSaveOperation);
            PinSaveResult quickSaveResult = await quickSaveOperation;

            Assert.Equal(PinSaveStatus.Saved, quickSaveResult.Status);
            Assert.NotNull(quickSaveResult.Path);
            Assert.NotEqual(saveAsPath, quickSaveResult.Path);
            AssertPngDimensions(quickSaveResult.Path!, 37, 23);
            Assert.Equal(
                2,
                Directory.EnumerateFiles(temp.Path, "*.png", SearchOption.AllDirectories).Count());

            manager.CloseAll();
        });
    }

    private static void AssertPngDimensions(string path, int width, int height)
    {
        using var stream = File.OpenRead(path);
        var decoder = new PngBitmapDecoder(
            stream,
            BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad);
        Assert.Equal(width, decoder.Frames[0].PixelWidth);
        Assert.Equal(height, decoder.Frames[0].PixelHeight);
    }

    private sealed class TempDirectory : IDisposable
    {
        internal TempDirectory()
        {
            Path = TestRecycleBin.CreateTempSubdirectory("mycapture-pin-manager-tests-").FullName;
            Directory.CreateDirectory(Path);
        }

        internal string Path { get; }

        public void Dispose()
        {
            try
            {
                TestRecycleBin.DeleteDirectory(Path, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup; a failing assertion must remain the primary failure.
            }
            catch (UnauthorizedAccessException)
            {
                // Best-effort cleanup on scanners briefly retaining a generated PNG.
            }
        }
    }
}
