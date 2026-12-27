using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using MyCapture.App.Accessibility;
using MyCapture.Core.Pin;

namespace MyCapture.App.Pinning;

internal static partial class ClipboardRichTextRenderer
{
    /// <summary>
    /// The first part is ready for F2 immediately. Add the rest to the same text container between
    /// input events so the caret, partial selections and references to the first paragraphs survive.
    /// </summary>
    internal sealed class Selection
    {
        private const int Batch = 80;
        private readonly Builder _builder;
        private readonly int _count;
        private readonly double _width;
        private int _next;
        private int _left = PinDocumentLayout.MaxFittedCharacters;
        private DispatcherOperation? _pending;
        private ScrollBar? _bar;

        internal FlowDocument Document { get; }
        internal bool Complete => _next == _count;

        internal static Selection? Start(PinRichDocument source, double pageWidth)
        {
            // Nested blocks are grouped across boundaries. Combining marks need the document's own
            // paginator before the text box takes it. Keep the original one-pass layout in both cases.
            if (source.Blocks.Count <= 2 * Batch
                || ScreenReaderState.ReadSystemFlag()
                || source.Blocks.Any(static block => block.Quote != 0 || block.Indent != 0 || block.Background is not null
                    || block.Kind is not (PinRichBlockKind.Paragraph or PinRichBlockKind.Heading))
                || source.AllRuns().Any(static run => PinDocumentLayout.HasMarks(run.Text))) return null;
            return new Selection(source, pageWidth);
        }

        private Selection(PinRichDocument source, double pageWidth)
        {
            PinDocumentStyle style = StyleOf(source);
            _builder = new Builder(source, style);
            _count = source.Blocks.Count;
            _width = pageWidth - (2 * PinDocumentLayout.SidePadding);
            Document = style.CreateDocument();
            Append(Batch);
        }

        private void Append(int end)
        {
            List<Block> added = _builder.Blocks(_next, end, 0, 0, null);
            if (_left > 0) PinDocumentLayout.Fit(added, _width, ref _left);
            Document.Blocks.AddRange(added);
            if (_next == 0) PinDocumentStyle.Begin(Document.Blocks);
            _next = end;
        }

        internal void Attach(RichTextBox box)
        {
            box.Loaded += OnLoaded;
            box.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnScrolled));
            box.Unloaded += OnUnloaded;
            CommandManager.AddPreviewExecutedHandler(box, BeforeCommand);
        }

        private void BeforeCommand(object sender, ExecutedRoutedEventArgs args)
        {
            if (args.Command == ApplicationCommands.SelectAll || args.Command == EditingCommands.MoveToDocumentEnd
                || args.Command == EditingCommands.SelectToDocumentEnd || args.Command == ScrollBar.ScrollToEndCommand
                || args.Command == ScrollBar.ScrollToBottomCommand)
                Finish((RichTextBox)sender);
        }

        private void OnLoaded(object sender, RoutedEventArgs args)
        {
            var box = (RichTextBox)sender;
            if (box.Template?.FindName("PART_ContentHost", box) is ScrollViewer scroll
                && scroll.Template?.FindName("PART_VerticalScrollBar", scroll) is ScrollBar bar)
            {
                _bar = bar;
                bar.MouseEnter += OnScrollBar;
            }
            ReadAhead(box);
        }

        // A thumb drag or a track click seeks to a fraction of the entire document.
        private void OnScrollBar(object sender, MouseEventArgs args)
        {
            if (((ScrollBar)sender).TemplatedParent is ScrollViewer { TemplatedParent: RichTextBox box })
                Finish(box);
        }

        private void OnScrolled(object sender, ScrollChangedEventArgs args) => ReadAhead((RichTextBox)sender);

        private void OnUnloaded(object sender, RoutedEventArgs args)
        {
            _pending?.Abort();
            _pending = null;
            DetachBar();
        }

        private void DetachBar()
        {
            if (_bar is null) return;
            _bar.MouseEnter -= OnScrollBar;
            _bar = null;
        }

        private void ReadAhead(RichTextBox box)
        {
            if (Complete || !box.IsLoaded || _pending is not null || box.ViewportHeight <= 0
                || box.VerticalOffset + (2 * box.ViewportHeight) < box.ExtentHeight) return;
            _pending = box.Dispatcher.InvokeAsync(() =>
            {
                _pending = null;
                if (!box.IsLoaded) return;
                if (box.VerticalOffset > 0 && box.VerticalOffset + box.ViewportHeight >= box.ExtentHeight - 1)
                {
                    // ScrollToEnd may have reached the temporary end of the loaded part.
                    Finish(box);
                    box.ScrollToEnd();
                }
                else
                {
                    Extend(box, Math.Min(_next + Batch, _count));
                }
            }, DispatcherPriority.Background);
        }

        internal void Finish(RichTextBox box)
        {
            if (Complete) return;
            _pending?.Abort();
            _pending = null;
            Extend(box, _count);
        }

        private void Extend(RichTextBox box, int end)
        {
            using (box.DeclareChangeBlock()) Append(end);
            if (!Complete) return;
            box.Loaded -= OnLoaded;
            DetachBar();
            box.RemoveHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnScrolled));
            box.Unloaded -= OnUnloaded;
            CommandManager.RemovePreviewExecutedHandler(box, BeforeCommand);
        }
    }
}
