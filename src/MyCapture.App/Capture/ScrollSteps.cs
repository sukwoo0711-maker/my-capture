using System.Threading;
using System.Windows.Media.Imaging;
using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;

namespace MyCapture.App.Capture;

/// <summary>The captured window went away, was replaced, or takes no input.</summary>
internal sealed class ScrollTargetLostException : Exception { }

/// <summary>
/// Scrolls one window step by step and adds what comes into view to the picture. How far a notch of the
/// wheel moves this window is measured, so that the picture sees every row twice: by then an image that
/// loads late is there, and a button floating over the page has left the place it covered.
/// </summary>
/// <param name="frames">The picture.</param>
/// <param name="region">The captured part of the screen.</param>
/// <param name="point">Where the user pointed.</param>
/// <param name="likelyRows">How far one notch may move the view, until it is known.</param>
/// <param name="stillness">Tells when the view stands still, or null for a fixed wait.</param>
/// <param name="turn">Turns the wheel down at a point, or up for a negative number of notches.</param>
/// <param name="takePointer">From now on turns the real wheel, or returns false.</param>
/// <param name="hidePointer">Hides the pointer from the window, and tells how long the window needs to notice.</param>
/// <param name="reaches">Whether the wheel would still reach the captured window at a point.</param>
/// <param name="read">Reads the view.</param>
/// <param name="delay">Waits.</param>
/// <param name="clock">Measures delays and screen reads on the same timeline.</param>
internal sealed class ScrollSteps(
    ScrollFrameBridge frames, RectD region, PointD point, double likelyRows, ScrollStillness? stillness,
    Func<PointD, int, CancellationToken, Task> turn, Func<bool> takePointer, Func<TimeSpan> hidePointer, Func<PointD, bool> reaches,
    Func<CancellationToken, Task<BitmapSource>> read,
    Func<TimeSpan, CancellationToken, Task> delay, TimeProvider clock)
{
    private const int FirstNotches = 3;
    private const int MostNotches = 12;
    private const int BesidePixels = 24;
    private const int LeastBeside = 8;
    private const int MostTurnsAtEnd = 5;
    private const int StepsUntilLonger = 3;
    private const int JumpsBeforeBackoff = 4;
    private const int MostReads = 8;
    private const int MostHides = 3;
    private const int MostLooks = 12;
    private const int LooksAtFirst = 5;
    private static readonly TimeSpan FixedDelay = TimeSpan.FromMilliseconds(160);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(220);
    private static readonly TimeSpan LookInterval = TimeSpan.FromMilliseconds(25);
    private static readonly TimeSpan FirstLook = TimeSpan.FromMilliseconds(12);
    private static readonly TimeSpan QuickLook = TimeSpan.FromMilliseconds(6);
    private static readonly TimeSpan MinimumPause = TimeSpan.FromMilliseconds(5);
    // A page that is starting something heavy, such as a running example, does not scroll for more than half a second.
    private static readonly TimeSpan FirstAnswer = TimeSpan.FromMilliseconds(1200);
    private static readonly TimeSpan LongestAnswer = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan LongestMovement = TimeSpan.FromMilliseconds(1000);
    private static readonly TimeSpan LoadDelay = TimeSpan.FromMilliseconds(200);

    private readonly Dictionary<double, (int Count, int First)> _frequency = [];
    private int _measurementCount;
    private double _totalRowsPerNotch;
    private PointD _point = point;
    private PointD? _pagePoint;
    private TimeSpan _slowestAnswer;
    private long? _lastRead;
    private int _confirmedJumps;
    // A step shows what floats over the page only where the page comes by above it, so the first one is short.
    private int _notches = Math.Clamp((int)(region.Height * 0.25 / likelyRows), 1, FirstNotches);
    private int _mostNotches = MostNotches;
    private int _turned;
    private PointD _turnedAt;
    private int _unanswered;
    // The wheel moves the page here, and what changes while the page stands still is what it loads.
    private bool _isAtEnd;
    private int _stepsSinceTooFar;
    private bool _wasShort;
    private bool _isPainted = true;
    // The user moved the pointer again during each of the waits for it.
    private bool _keepsMoving;
    // How often a view had to be read again until the page had painted it.
    private int _latePaint;
    // The most that a step has shown so far of what came into view, or -1.
    private int _mostDetail;
    // How often to look for the next image when one seems to be missing.
    private int _looks = MostLooks;
    private int _looksToLearn = 3;

    /// <summary>How far one notch moves this window, or 0 before anything has moved.</summary>
    // A step at the end of the page, or one read while the page still moved, is shorter than the rest.
    internal double RowsPerNotch { get; private set; }

    /// <summary>Whether the capture follows a box inside the window instead of the page.</summary>
    internal bool FollowsBox { get; private set; }

    /// <summary>Reads the view that the picture begins with.</summary>
    internal Task<ScrollAppendResult> BeginAsync(CancellationToken cancellation) => ReadAsync(0, null, cancellation);

    internal int Taken { get; private set; }

    internal async Task WaitForFirstImagesAsync(CancellationToken cancellation)
    {
        int empty = frames.EmptyBoxes, looks = LooksAtFirst;
        if (empty == 0) return;
        // The page may still be loading the images of this view, one after another. Other boxes stay empty.
        _looksToLearn = 0;
        for (int look = 0; look < looks; look++)
        {
            await delay(LoadDelay, cancellation);
            await ReadAsync(0, null, cancellation, replaceFirst: true);
            // The last one may have faded in.
            if (empty == 0) break;
            if (frames.EmptyBoxes < empty) (empty, look, looks) = (frames.EmptyBoxes, -1, MostLooks);
        }
    }

    /// <summary>Takes one step. <see cref="ScrollAppendKind.NoNewContent"/> is the end of the page.</summary>
    internal async Task<ScrollAppendKind> NextAsync(CancellationToken cancellation)
    {
        ScrollAppendKind kind = await StepAsync(cancellation);
        // Many pages load an image only once it comes into view. What the next step takes out of view never comes
        // back, and after the last one nothing does.
        if (kind is ScrollAppendKind.Appended)
        {
            // A later image refresh can be interrupted, but these rows already belong to the picture.
            Taken++;
            await WaitForImagesAsync(frames.HeaderRows + RowsPerNotch * _notches, cancellation);
        }
        else if (kind is ScrollAppendKind.NoNewContent) await WaitForImagesAsync(region.Height, cancellation);
        return kind;
    }

    private async Task<ScrollAppendKind> StepAsync(CancellationToken cancellation)
    {
        int behind = 0, ignored = 0;
        for ((_unanswered, _isAtEnd) = (0, false); ;)
        {
            ScrollAppendResult result = await TurnAsync(_point, _notches, Accept, cancellation);
            bool isCatchingUp = behind > 0;
            behind -= _notches;
            if (result.Kind == ScrollAppendKind.InnerBoxMoved)
            {
                // Where the wheel has moved the page until now, it goes on to something else after the end.
                if (_point == _pagePoint && result.Movement.IsBesidePage) return ScrollAppendKind.NoNewContent;
                if (result.Movement.Rows == 0)
                {
                    // Either a low box has moved by more than it shows, or the page has loaded more at its end.
                    // Turned back, the wheel then takes the page up.
                    int turned = _turned;
                    await TurnBackAsync(cancellation);
                    if (await HasGoneUpAsync(cancellation))
                    {
                        (behind, _isAtEnd) = (turned, true);
                        continue;
                    }
                }

                result = await TurnBesideAsync(result.Movement, cancellation);
                if (result.Kind is ScrollAppendKind.NoNewContent or ScrollAppendKind.InnerBoxMoved) return ScrollAppendKind.NoNewContent;
            }

            if (isCatchingUp && result.Kind is ScrollAppendKind.NoNewContent or ScrollAppendKind.WentBack) continue;
            if (result.Kind == ScrollAppendKind.NoNewContent && _measurementCount == 0 && _notches > 1 && stillness is { Moved: true })
            {
                // Something small may have moved by more than it shows.
                behind = _turned;
                await TurnBackAsync(cancellation);
                _notches = _mostNotches = 1;
            }
            else if (result.Kind == ScrollAppendKind.NoNewContent)
            {
                if (_measurementCount == 0) ignored += _turned;
                if (_measurementCount == 0 && _unanswered == 0 && takePointer()) continue;
                // Whatever is under the pointer may take the wheel for itself, and a page may only now load
                // more of itself. The end of the page is where a second turn moves nothing either.
                PointD other = AnotherPoint();
                if (++_unanswered >= (result.IsLoading ? MostTurnsAtEnd : 2) || !reaches(other)) return result.Kind;
                _point = other;
            }
            else if (result.Kind is ScrollAppendKind.NoOverlap or ScrollAppendKind.WentBack)
            {
                // Too far to share any rows, or something changed all over the page. Repeating content then
                // even looks as if it had gone back. Goes back and takes half the distance, which can take
                // several turns when the way back was longer than the way there.
                if (_notches == 1) return ScrollAppendKind.NoOverlap;
                // A window that was busy answers all at once.
                (_turned, ignored) = (_turned + ignored, 0);
                behind = _turned;
                await TurnBackAsync(cancellation);
                _notches = _mostNotches = _notches / 2;
                _stepsSinceTooFar = 0;
            }
            else
            {
                if (result.Kind == ScrollAppendKind.Appended) Learn(result);
                return result.Kind;
            }
        }
    }

    // Pointing at something that fills most of the window means that thing, even if a panel below it stays.
    // If the page stands still, but all that is around the pointer has changed, a box there has moved by more
    // than it shows.
    private bool Accept(ScrollMovement movement) => FollowsBox || (movement.Rows == 0 ? _isAtEnd || !IsOver(movement, _point, BesidePixels)
        : (movement.IsPage && !movement.MayBeBox) || (_measurementCount == 0 && movement.Bottom - movement.Top >= region.Height * 0.6));

    private void Learn(ScrollAppendResult step)
    {
        FollowsBox |= _measurementCount == 0 && !step.Movement.IsPage;
        _pagePoint = _point;
        if (_turned <= 0) return;
        double rows = (double)step.AppendedRows / _turned;
        _wasShort = _measurementCount > 0 && rows < RowsPerNotch * 0.9;
        // Preserve the original tie break (first seen), without regrouping all prior
        // measurements for every lookup on a long page.
        double rounded = Math.Round(rows, 1);
        if (!_frequency.TryGetValue(rounded, out var bin)) bin = (0, _measurementCount);
        bin.Count++;
        _frequency[rounded] = bin;
        if (!_frequency.TryGetValue(RowsPerNotch, out var best) || bin.Count > best.Count ||
            (bin.Count == best.Count && bin.First < best.First))
            RowsPerNotch = rounded;
        _measurementCount++;
        _totalRowsPerNotch += rows;
        // A step read before the page stood still is too short, and the next one makes up for it.
        double most = Math.Max(RowsPerNotch, _measurementCount == 1 ? likelyRows : _totalRowsPerNotch / _measurementCount);
        // At most half the page at a time shows each part of it twice, and so what only floats over it.
        // A small view would crawl, so there it may be a little more.
        double half = frames.PageRows * 0.5 / most;
        // A large chat window would otherwise cover some rows both before and after a step.
        int open = (int)Math.Max(frames.OpenRows / most, half / 2);
        if (++_stepsSinceTooFar % StepsUntilLonger == 0) _mostNotches = Math.Min(_mostNotches * 2, MostNotches);
        _notches = Math.Clamp(Math.Min((int)(half < 3 ? half + 0.6 : half), open), 1, Math.Min(_notches * 2, _mostNotches));
    }

    private PointD AnotherPoint()
    {
        if (_measurementCount == 0) return At(region.Width / 2, region.Height / 2);
        if (_wasShort) return _point;
        // The margin beside the page belongs to nothing but the page. What has come up over the page and keeps
        // the wheel to itself is rather at the bottom.
        int margin = frames.PageLeft - BesidePixels;
        return At(margin > 0 ? margin : _point.X - region.Left, frames.HeaderRows + BesidePixels);
    }

    /// <summary>
    /// The wheel moved only a box under the pointer. Beside that box it moves the page, and the box along
    /// with it.
    /// </summary>
    private async Task<ScrollAppendResult> TurnBesideAsync(ScrollMovement box, CancellationToken cancellation)
    {
        var end = new ScrollAppendResult(ScrollAppendKind.NoNewContent, 0, 0);
        bool hasMoved = true, isEverywhere = false, isSwallowed = false;
        PointD? idle = null;
        foreach ((PointD other, bool isOutside) in PlacesBeside(box))
        {
            if (!reaches(other)) continue;
            if (hasMoved) await TurnBackAsync(cancellation);
            bool isSure = isOutside || isSwallowed;
            ScrollAppendResult result = await TurnAsync(other, _notches, movement => Carries(movement, box, isSure), cancellation);
            hasMoved = result.Kind == ScrollAppendKind.InnerBoxMoved;
            if (result.Kind == ScrollAppendKind.Appended) _point = other;
            if (result.Kind is not (ScrollAppendKind.InnerBoxMoved or ScrollAppendKind.NoNewContent)) return result;
            isEverywhere |= hasMoved && !IsOver(result.Movement, other) && IsAround(result.Movement, box);
            if (hasMoved) continue;
            idle ??= other;
            if (!isOutside || isSwallowed || _measurementCount == 0) continue;
            if (await GoesUpAsync(other, cancellation)) return end;
            isSwallowed = true;
        }

        if (hasMoved) await TurnBackAsync(cancellation);
        // At the end of the page only boxes still move.
        bool mayBePage = isEverywhere || (box.IsPage && (idle is not null || !_wasShort));
        if (_measurementCount > 0 && (!mayBePage || (idle is { } place && !isSwallowed && await GoesUpAsync(place, cancellation)))) return end;
        // Nothing but this moves.
        FollowsBox = _measurementCount == 0;
        return await TurnAsync(_point, _notches, movement => FollowsBox || movement.Rows != 0, cancellation);
    }

    // Where the wheel no longer moves the page down, it still moves it up, unless something there, such as a
    // banner, keeps the wheel to itself. The page may stay there, as the capture has come to its end.
    private async Task<bool> GoesUpAsync(PointD at, CancellationToken cancellation)
    {
        ScrollAppendResult result = await TurnAsync(at, -_notches, _ => false, cancellation);
        if (result.Kind is ScrollAppendKind.WentBack or ScrollAppendKind.NoOverlap) return true;
        if (result.Kind == ScrollAppendKind.InnerBoxMoved) await TurnBackAsync(cancellation);
        return false;
    }

    private async Task<bool> HasGoneUpAsync(CancellationToken cancellation) =>
        (await ReadAsync(0, _ => false, cancellation)).Kind is ScrollAppendKind.WentBack or ScrollAppendKind.NoOverlap;

    // Places beside a box, and whether they are outside of it for certain. It ends where something stays, but its
    // lines may end well before.
    private List<(PointD At, bool IsOutside)> PlacesBeside(ScrollMovement box)
    {
        double x = _point.X - region.Left, y = _point.Y - region.Top;
        var places = new List<(PointD, bool)>();
        if (box.Left > BesidePixels) places.Add((At(box.Left - BesidePixels, y), false));
        if (box.Right + BesidePixels < region.Width) places.Add((At(box.Right + BesidePixels, y), false));
        // The page takes the box up with it, so it does not come under the pointer again.
        AddBelow(box.StaysBelow, box.StaysBelow < region.Height);
        AddAbove(box.StaysAbove, box.StaysAbove > 0);
        // What only may be a box is rather the page, which moves from there as well.
        return box.IsPage ? [.. places.OrderByDescending(place => place.Item2)] : places;

        void AddBelow(int end, bool isOutside)
        {
            double room = region.Height - end;
            if (room >= LeastBeside) places.Add((At(x, end + Math.Min(BesidePixels, room / 2)), isOutside));
            else if (end != box.Bottom) AddBelow(box.Bottom, false);
        }

        void AddAbove(int start, bool isOutside)
        {
            double room = start - frames.HeaderRows;
            if (room >= LeastBeside) places.Add((At(x, start - Math.Min(BesidePixels, room / 2)), isOutside));
            else if (start != box.Top) AddAbove(box.Top, false);
        }
    }

    // Another pane beside the box would leave it where it is. If something around it stays again, the wheel may
    // have turned the same box over an empty part of it.
    private bool Carries(ScrollMovement page, ScrollMovement box, bool isOutside) => page.Rows == 0
        ? Math.Min(page.Right, box.Right) <= Math.Max(page.Left, box.Left) || page.Bottom <= box.Top || page.Top >= box.Bottom
        : page.IsPage && (isOutside || !page.MayBeBox) && IsAround(page, box);

    private static bool IsAround(ScrollMovement page, ScrollMovement box)
    {
        // A box across the whole window may be wider than the page, and out of view by now.
        int shared = Math.Min(page.Right, box.Right) - Math.Max(page.Left, box.Left);
        return shared * 2 >= Math.Min(page.Right - page.Left, box.Right - box.Left)
            && page.Top <= box.Top + BesidePixels && page.Bottom >= box.Bottom - BesidePixels;
    }

    private PointD At(double x, double y) => new(Math.Floor(region.Left + x), Math.Floor(region.Top + y));

    private async Task<ScrollAppendResult> TurnAsync(PointD at, int notches, Func<ScrollMovement, bool> accept,
        CancellationToken cancellation)
    {
        if (stillness is not null)
        {
            bool recent = _measurementCount > 0 && _lastRead is long readAt && clock.GetElapsedTime(readAt) <= LookInterval;
            _lastRead = null;
            await stillness.StartAsync(cancellation, recent && frames.MatchesLastView(stillness));
        }
        await turn(at, notches, cancellation);
        (_turned, _turnedAt) = (notches, at);
        _mostDetail = -1;
        int expected = (int)Math.Round(RowsPerNotch * notches);
        bool moved = false;
        for (int again = 0; ; again++)
        {
            bool isUnpainted = false;
            bool AcceptPainted(ScrollMovement movement)
            {
                if (!accept(movement)) return false;
                if (movement.Rows == 0) return true;
                isUnpainted = IsUnpainted(movement, again);
                return !isUnpainted;
            }

            ScrollAppendResult? confirmed = null;
            if (again == 0)
            {
                moved = await WaitUntilStillAsync(cancellation, async () =>
                {
                    confirmed = await TryReadAsync(expected, AcceptPainted, cancellation, false, stillness);
                    return confirmed.HasValue;
                });
            }
            ScrollAppendResult result = confirmed ?? await ReadAsync(expected, AcceptPainted, cancellation);
            if (result.IsBlank && _measurementCount > 0) (_mostDetail, isUnpainted) = (0, again < Patience);
            // The page answered late, or it was read while something on it still moved.
            bool isUnsettled = again == 0 && (result.Kind is ScrollAppendKind.NoOverlap or ScrollAppendKind.WentBack
                || ((moved || result.Kind == ScrollAppendKind.InnerBoxMoved) && result.Kind != ScrollAppendKind.Appended && result.Movement.Rows == 0));
            if (!isUnpainted && !isUnsettled)
            {
                // A page that stays empty for a while does not cost that time on every step.
                if (result.Kind == ScrollAppendKind.Appended) _isPainted = !result.Movement.IsEmpty;
                return result;
            }

            await delay(RetryDelay, cancellation);
        }
    }

    // Gives the images above a row of the view time to load.
    private async Task WaitForImagesAsync(double end, CancellationToken cancellation)
    {
        int missing = frames.CountMissing((int)end);
        if (missing == 0)
        {
            // What is still to come can only be told once something has come late.
            if (_looksToLearn > 0 && frames.MayLearnFromImage)
            {
                _looksToLearn--;
                await LookAgainAsync(cancellation);
            }

            return;
        }

        for (int look = 0; missing > 0 && look < _looks; look++)
        {
            await LookAgainAsync(cancellation);
            int left = frames.CountMissing((int)end);
            if (left < missing) (missing, look) = (left, -1);
        }

        // Some never come, and others only look like one.
        _looks = Math.Clamp(missing > 0 ? _looks / 2 : _looks * 2, 1, MostLooks);
        // Many fade in.
        if (missing == 0) await LookAgainAsync(cancellation);
    }

    private async Task LookAgainAsync(CancellationToken cancellation)
    {
        await delay(LoadDelay, cancellation);
        await ReadAsync(0, movement => movement.Rows == 0, cancellation);
    }

    private bool IsOver(ScrollMovement movement, PointD at, int near = 0) =>
        at.X - region.Left >= movement.Left - near && at.X - region.Left < movement.Right + near
        && at.Y - region.Top >= movement.Top - near && at.Y - region.Top < movement.Bottom + near;

    // How often a view that may not be painted yet is read again.
    private int Patience => _latePaint > 0 ? Math.Clamp(_latePaint * 2, 2, MostReads) : _measurementCount < StepsUntilLonger ? MostReads / 2 : 1;

    // A slow computer scrolls a page first and paints what came into view later.
    private bool IsUnpainted(ScrollMovement movement, int again)
    {
        if (_mostDetail >= 0 && movement.Detail * 16L > _mostDetail * 17L) _latePaint = Math.Max(_latePaint, again);
        _mostDetail = Math.Max(_mostDetail, movement.Detail);
        if (again >= Patience) return false;
        if (movement.IsEmpty) return _isPainted;
        // The next step shows it again, except for the rows that a long one takes out of view.
        return movement.EndsEmpty && (_latePaint > 0 || (again == 0 && movement.Rows * 2 > frames.PageRows));
    }

    private async Task TurnBackAsync(CancellationToken cancellation)
    {
        if (_turned == 0) return;
        if (stillness is not null) await stillness.StartAsync(cancellation);
        await turn(_turnedAt, -_turned, cancellation);
        _turned = 0;
        await WaitUntilStillAsync(cancellation);
    }

    private async Task<ScrollAppendResult> ReadAsync(int expected, Func<ScrollMovement, bool>? accept, CancellationToken cancellation,
        bool replaceFirst = false) =>
        await TryReadAsync(expected, accept, cancellation, replaceFirst, null)
            ?? throw new InvalidOperationException("An unconditional scroll read cannot be deferred.");

    private async Task<ScrollAppendResult?> TryReadAsync(int expected, Func<ScrollMovement, bool>? accept, CancellationToken cancellation,
        bool replaceFirst, ScrollStillness? confirm)
    {
        cancellation.ThrowIfCancellationRequested();
        // The user may be moving the pointer about. A hand that does not stop is not waited for on every view.
        int waits = _keepsMoving ? 0 : MostHides;
        TimeSpan needed = hidePointer();
        for (; needed > TimeSpan.Zero && waits > 0; waits--, needed = hidePointer()) await delay(needed, cancellation);
        _keepsMoving = needed > TimeSpan.Zero;
        cancellation.ThrowIfCancellationRequested();
        _lastRead = clock.GetTimestamp();
        BitmapSource shot = await read(cancellation);
        cancellation.ThrowIfCancellationRequested();
        return await frames.TryAppendAsync(shot, expected, accept, cancellation, replaceFirst, confirm);
    }

    // Returns false when nothing at all has moved.
    private async Task<bool> WaitUntilStillAsync(CancellationToken cancellation, Func<Task<bool>>? confirm = null)
    {
        int still = 0;
        // A window that is slow to answer the first time gets longer the second time, and one that has been
        // slow may be so again.
        TimeSpan waited = TimeSpan.Zero, limit = _measurementCount == 0 ? FirstAnswer * (_unanswered + 1)
            : _slowestAnswer * 2 > LongestAnswer ? _slowestAnswer * 2 : LongestAnswer;
        // The second unanswered turn can end the capture. A scroll starting at the deadline
        // may first become visible on the next repaint. Allow one sampling interval for that
        // repaint, without another wheel turn or a delay on steps that move immediately.
        if (_measurementCount > 0 && _unanswered == 1 && _turned > 0 && confirm is not null)
            limit += LookInterval;
        long start = clock.GetTimestamp();
        long lastMovement = start;
        int looks = 0;
        int previousJumps = _confirmedJumps;
        _confirmedJumps = 0;
        for (bool moved = false; stillness is { Available: true } && waited < limit;)
        {
            // After several verified single jumps, compare the first post-wheel sample to
            // the entire view one interval later than usual. This saves a desktop copy on
            // every subsequent jump. Any discrepancy restores the ordinary two checks.
            bool singleJump = moved && looks == 1 && previousJumps >= JumpsBeforeBackoff &&
                _latePaint == 0 && stillness.CanConfirmWithFrame && confirm is not null;
            // Count the screen read in the sampling cadence. Even a slow read must yield to input.
            // Leave the response deadline in place and take fewer desktop copies while nothing moves.
            TimeSpan interval;
            if (moved)
                interval = LookInterval * (singleJump ? 3 : still + 1) - clock.GetElapsedTime(lastMovement);
            else if (looks > 0)
                interval = LookInterval * (1 << Math.Min(looks - 1, 3));
            else
                interval = stillness.CanConfirmWithFrame && _slowestAnswer <= LookInterval * 2 ? QuickLook : FirstLook;
            if (interval < MinimumPause) interval = MinimumPause;
            if (interval > limit - waited) interval = limit - waited;
            if (interval < TimeSpan.FromMilliseconds(1)) interval = TimeSpan.FromMilliseconds(1);
            await delay(interval, cancellation);
            cancellation.ThrowIfCancellationRequested();
            // The full view can be the last check after an immediate jump, or at the
            // response deadline. A mismatch resumes sampling before anything is stitched.
            if (confirm is not null && stillness.CanConfirmWithFrame &&
                (singleJump || still == 1 || (!moved && clock.GetElapsedTime(start) >= limit)))
            {
                if (await confirm())
                {
                    stillness.ConfirmStill();
                    if (moved && looks <= 2) _confirmedJumps = previousJumps + 1;
                    return moved;
                }
                confirm = null;
                still = 0;
            }
            long reading = clock.GetTimestamp();
            still = await stillness.LookAsync(cancellation) ? still + 1 : 0;
            // A stalled driver may not have sampled anything until it returned. Give a
            // slow copy a full settling period rather than crediting the stall as quiet time.
            if (still == 0) lastMovement = clock.GetElapsedTime(reading) > LookInterval ? clock.GetTimestamp() : reading;
            waited = clock.GetElapsedTime(start);
            if (still == 2) return true;
            looks++;
            if (moved || !stillness.Moved) continue;
            (moved, limit) = (true, waited + LongestMovement);
            if (waited > _slowestAnswer) _slowestAnswer = waited;
        }

        if (stillness is { Available: true }) return stillness.Moved;
        if (waited < FixedDelay) await delay(FixedDelay - waited, cancellation);
        return true;
    }
}
