using System;
using System.Linq;
using System.Windows.Input;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Flower.Platform;
using Flower.Services;

namespace Flower.Controls;

// Which edge a sheet arrives from. FromBottom is what every sheet with a
// ChevronDown dismiss or a bottom-anchored card is already telling the user it
// does; FromRight is a pushed screen, matching ScreenStackPanel's own forward
// navigation.
public enum SheetEntrance { FromRight, FromBottom }

// A mobile sheet that arrives by sliding in and leaves the same way, instead of
// appearing and vanishing outright the way a plain IsVisible binding does.
// Wraps the sheet's own view (see MobileMainView.axaml) and owns nothing about
// its content - the sheet stays an ordinary UserControl bound to the shared
// MobileMainViewModel, this just decides when it is on screen and where.
//
// IsOpen replaces the IsVisible binding rather than sitting alongside it: the
// closing animation has to outlive the ViewModel's own "this sheet is no
// longer showing" (ActiveSheet = None), so IsVisible is driven from here, at
// the end of the slide-out, and must not also be bound to the VM.
//
// Mobile has two shapes of sheet and they cannot animate the same way:
//
//   Full-bleed (Settings, Now Playing, Track Info) - opaque edge to edge, so
//   the whole control slides and nothing fades.
//
//   A card over a dimmed backdrop (track actions, add-to-playlist, the two
//   confirmations) - here sliding the whole control would sweep the dimming
//   up the screen with it, leaving the top half undimmed mid-animation. So the
//   card alone slides (marked with SlidingSheet.IsCard - see each of those
//   views) and the sheet's own opacity fades the backdrop in behind it. The
//   card also travels its own height rather than the screen's, or a short card
//   would spend most of the animation still below the bottom edge.
//
// Same manual AnimationClock tween as ScreenStackPanel's swipe easing and
// RubberBandScroll's spring-back, and for the same reason: an Avalonia
// Animation whose keyframes target a plain TranslateTransform routes through
// TransformAnimator, which expects a TransformOperations-shaped
// RenderTransform and throws InvalidCastException on real iOS hardware - see
// RubberBandScroll's own doc comment.
public sealed class SlidingSheet : ContentControl
{
    // Matches ScreenStackPanel.EasingDurationMs - a sheet and a pushed screen
    // are the same gesture as far as the user is concerned, so they should
    // take the same time to arrive.
    private const double EasingDurationMs = 280;

    public static readonly StyledProperty<bool> IsOpenProperty =
        AvaloniaProperty.Register<SlidingSheet, bool>(nameof(IsOpen));

    public bool IsOpen
    {
        get => GetValue(IsOpenProperty);
        set => SetValue(IsOpenProperty, value);
    }

    public static readonly StyledProperty<SheetEntrance> EntranceProperty =
        AvaloniaProperty.Register<SlidingSheet, SheetEntrance>(nameof(Entrance));

    public SheetEntrance Entrance
    {
        get => GetValue(EntranceProperty);
        set => SetValue(EntranceProperty, value);
    }

    // What a swipe back the way a full-bleed sheet came in runs - the same
    // command its arrow does (CloseSheetCommand). Settings arrives from the
    // right with a back arrow, a pushed screen as far as the user is
    // concerned, so it goes back to a rightward swipe the way every screen
    // underneath it does (ScreenStackPanel owns that identical gesture). Now
    // Playing rises from the bottom with a down arrow, an overlay, so it goes
    // down to a downward swipe. A card goes down the same way, running what its
    // own Cancel runs. Left unset, the sheet does not respond to the gesture
    // at all.
    public static readonly StyledProperty<ICommand?> DismissCommandProperty =
        AvaloniaProperty.Register<SlidingSheet, ICommand?>(nameof(DismissCommand));

    public ICommand? DismissCommand
    {
        get => GetValue(DismissCommandProperty);
        set => SetValue(DismissCommandProperty, value);
    }

    // Set on the one element inside a backdrop-and-card sheet that should
    // actually move (the card itself) - see the class comment. A sheet with no
    // such element slides whole.
    public static readonly AttachedProperty<bool> IsCardProperty =
        AvaloniaProperty.RegisterAttached<SlidingSheet, Control, bool>("IsCard");

    public static void SetIsCard(Control control, bool value) => control.SetValue(IsCardProperty, value);
    public static bool GetIsCard(Control control) => control.GetValue(IsCardProperty);

    public static readonly DirectProperty<SlidingSheet, bool> IsCoveringProperty =
        AvaloniaProperty.RegisterDirect<SlidingSheet, bool>(nameof(IsCovering), s => s.IsCovering);

    private bool _isCovering;

    /// <summary>
    /// Whether this is a full-bleed sheet open and at rest, hiding everything
    /// under it - not while it slides in or out, nor while a finger drags it
    /// aside. MobileMainView stops drawing what is under it for as long as
    /// this holds (see its UpdateCovered): nothing tells the compositor that
    /// an opaque sheet hides the screens beneath it, so they were drawn in
    /// full on every frame the sheet scrolled. A card never covers: the
    /// screen shows dimmed behind it.
    /// </summary>
    public bool IsCovering
    {
        get => _isCovering;
        private set => SetAndRaise(IsCoveringProperty, ref _isCovering, value);
    }

    // At rest over everything, if it is a sheet that can be.
    private void Settle() => IsCovering = IsOpen && FindCard() == null && GetOffset(_sheetTransform) == 0;

    private readonly TranslateTransform _sheetTransform = new();
    private Control? _card;
    private TranslateTransform? _cardTransform;
    private IDisposable? _easing;

    // Jumps whatever easing is in flight straight to its end (running its
    // completion, if any) - see Ease. Null when nothing is animating.
    private Action? _finishEasing;

    private Point? _swipeStart;
    private bool _capturedForSwipe;

    // The clock the easing runs on. AnimationClock.Current is the process-wide
    // per-frame clock; a test hands in one it steps by hand, so a sheet's animation
    // can be driven to completion without parking the dispatcher for the real
    // 280ms - see AnimationClock's own test constructor, and
    // MainViewModelHarness on what a test that parks it costs every test queued
    // behind it.
    internal AnimationClock? ClockOverride { get; set; }

    private AnimationClock Clock => ClockOverride ?? AnimationClock.Current;

    public SlidingSheet()
    {
        RenderTransform = _sheetTransform;
        IsVisible = false;

        // Tunnel, and handledEventsToo, for the same reason ScreenStackPanel's
        // are: a touch landing on a list, a button or a scroll viewer inside
        // the sheet is watched by that control's own gesture machinery too, and
        // a bubbling handler would only hear about the ones nobody else wanted.
        AddHandler(PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, OnPointerCaptureLost, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsOpenProperty)
        {
            if (change.GetNewValue<bool>())
                Open();
            else
                Close();
        }
    }

    private void Open()
    {
        // A close still in flight owns the same transform (and, for a card, the
        // same opacity) and would go on driving it out from under this one -
        // and finish by hiding a sheet the user has just asked for.
        StopEasing();
        IsCovering = false;

        // Visible before anything is measured or moved, so the first frame the
        // compositor draws already has the sheet parked off-screen (or, for a
        // card, fully transparent) rather than sitting finished for a frame.
        IsVisible = true;

        if (FindCard() is not { } card)
        {
            Opacity = 1;
            SetOffset(_sheetTransform, SlideDistance);
            // Parked synchronously above, but eased only once the layout this
            // IsVisible has just triggered has landed. A sheet that has been
            // hidden until now has never been arranged, so its first pass is
            // the most expensive frame it will ever have - Now Playing decodes
            // its album art in it - and layout outranks the clock's timer, so
            // an easing subscribed before that pass sees no tick at all until
            // it is over. The first tick it does see is already past the end of
            // a 280ms animation, which is the sheet appearing outright.
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsOpen)
                    return;
                var distance = SlideDistance;
                if (distance <= 0)
                {
                    // Nothing laid out to slide across (the sheet opened before
                    // its parent was ever arranged) - show it outright rather
                    // than animating from a distance that would leave it stuck
                    // off-screen.
                    StopEasing();
                    SetOffset(_sheetTransform, 0);
                    Settle();
                    return;
                }
                SetOffset(_sheetTransform, distance);
                Ease(p => SetOffset(_sheetTransform, distance * (1 - p)), Settle);
            }, DispatcherPriority.Loaded);
            return;
        }

        // A card travels its own height, which it does not have until it has
        // been arranged at least once - and it never has been, having been
        // hidden until this moment. Transparent until then, so the frame or two
        // spent waiting for that layout shows nothing rather than the finished
        // sheet.
        Opacity = 0;
        var transform = CardTransform(card);
        // DispatcherPriority.Loaded runs after the layout pass (Layout being
        // the higher priority), so the card has its real height by then.
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsOpen)
                return;
            var distance = card.Bounds.Height > 0 ? card.Bounds.Height : SlideDistance;
            if (distance <= 0)
            {
                StopEasing();
                transform.Y = 0;
                Opacity = 1;
                return;
            }
            transform.Y = distance;
            Ease(p =>
            {
                transform.Y = distance * (1 - p);
                Opacity = p;
            }, null);
        }, DispatcherPriority.Loaded);
    }

    private void Close()
    {
        // Same as Open: an entrance still easing must not keep driving the
        // transform this slide-out is about to take over.
        StopEasing();
        IsCovering = false;

        // Hidden only once it is fully off-screen, so the closing slide is
        // actually seen - IsVisible is this control's own state, not a
        // binding, precisely so it can lag the ViewModel by one animation.
        if (FindCard() is not { } card)
        {
            var distance = SlideDistance;
            if (distance <= 0)
            {
                StopEasing();
                SetOffset(_sheetTransform, 0);
                IsVisible = false;
                return;
            }
            var from = GetOffset(_sheetTransform);
            Ease(p => SetOffset(_sheetTransform, from + (distance - from) * p), () => IsVisible = false);
            return;
        }

        var transform = CardTransform(card);
        var cardDistance = card.Bounds.Height > 0 ? card.Bounds.Height : SlideDistance;
        if (cardDistance <= 0)
        {
            StopEasing();
            Hide();
            return;
        }
        var cardFrom = transform.Y;
        var fadeFrom = Opacity;
        Ease(p =>
        {
            transform.Y = cardFrom + (cardDistance - cardFrom) * p;
            Opacity = fadeFrom * (1 - p);
        }, Hide);
    }

    // Opacity back to what a full-bleed sheet expects to find, since a card
    // sheet's own close leaves it at 0 and a reopen would otherwise animate
    // something that is never painted. The card's offset is deliberately left
    // where the slide-out put it: it is off-screen, the sheet is hidden, and
    // Open parks it again from scratch anyway.
    private void Hide()
    {
        IsVisible = false;
        Opacity = 1;
    }

    // Looked up lazily and kept: the card lives inside the wrapped view, whose
    // own logical tree is built when that view is constructed, but this control
    // can be asked before that has happened - so a miss is not cached.
    private Control? FindCard() =>
        _card ??= this.GetLogicalDescendants().OfType<Control>().FirstOrDefault(GetIsCard);

    private TranslateTransform CardTransform(Control card)
    {
        if (_cardTransform == null)
        {
            _cardTransform = new TranslateTransform();
            card.RenderTransform = _cardTransform;
        }
        return _cardTransform;
    }

    // The sheet's own Bounds are zero until it has been arranged at least
    // once, and it is hidden (so unarranged) right up to the moment it opens -
    // hence the parent, which is arranged either way and is exactly as big,
    // this being a full-screen sheet.
    private double SlideDistance
    {
        get
        {
            var own = Entrance == SheetEntrance.FromRight ? Bounds.Width : Bounds.Height;
            if (own > 0)
                return own;
            if ((this.GetVisualParent() as Visual)?.Bounds is not { } parent)
                return 0;
            return Entrance == SheetEntrance.FromRight ? parent.Width : parent.Height;
        }
    }

    private void SetOffset(TranslateTransform transform, double offset)
    {
        if (Entrance == SheetEntrance.FromRight)
            transform.X = offset;
        else
            transform.Y = offset;
    }

    private double GetOffset(TranslateTransform transform) =>
        Entrance == SheetEntrance.FromRight ? transform.X : transform.Y;

    // apply() is handed eased progress, 0 at the start of the animation and 1
    // at its end - each caller maps that onto whatever it is moving (an offset,
    // an opacity, or both at once off the one clock subscription).
    private void Ease(Action<double> apply, Action? onFinished)
    {
        StopEasing();

        if (ReducedMotion.IsOn)
        {
            apply(1.0);
            onFinished?.Invoke();
            return;
        }

        var duration = TimeSpan.FromMilliseconds(EasingDurationMs);
        IDisposable? easing = null;

        // The last frame's work, named so a finger landing mid-slide can run it
        // early (see _finishEasing) instead of fighting the easing for the very
        // transform it is about to drag. Idempotent: whichever of the two paths
        // gets there first clears the field the other would have read.
        void Finish()
        {
            if (_finishEasing == null)
                return;
            _finishEasing = null;
            apply(1.0);
            easing!.Dispose();
            if (ReferenceEquals(_easing, easing))
                _easing = null;
            onFinished?.Invoke();
        }

        easing = Clock.Subscribe(elapsed =>
        {
            var t = Math.Min(1.0, elapsed.TotalMilliseconds / duration.TotalMilliseconds);
            apply(EaseOut(t));

            if (t >= 1.0)
                Finish();
        });
        _easing = easing;
        _finishEasing = Finish;
    }

    private void StopEasing()
    {
        _easing?.Dispose();
        _easing = null;
        _finishEasing = null;
    }

    // ── Swipe to dismiss ──────────────────────────────────────────────────
    //
    // A full-bleed sheet goes back to a swipe the way it came in - rightward
    // for one that arrived from the right, downward for one that rose from the
    // bottom - with the same thresholds and easing ScreenStackPanel gives the
    // screens underneath, written again here rather than shared because the two
    // move different things: that panel drags one of three live slots and
    // commits by navigating, this drags the sheet itself and commits by running
    // the command its own arrow runs.
    //
    // The commit deliberately does no animating of its own. Executing
    // DismissCommand puts ActiveSheet back to None, which lands on IsOpen and
    // calls Close() - and Close already starts its slide-out from wherever the
    // transform currently is, which is exactly where the finger let go.
    private const double EarlyCommitThreshold = 18.0;
    private const double DirectionRatio = 1.5;
    private const double SwipeThreshold = 60.0;

    // A card is dragged by itself, the dimming behind it fading as it goes -
    // from the card only, the backdrop being a button that closes it already,
    // and only while the list in it is at its top: further down, a finger
    // moving down is scrolling back up.
    private bool CanSwipeFrom(Visual? source)
    {
        if (!IsOpen || DismissCommand == null)
            return false;
        if (FindCard() is not { } card)
            return true;
        if (source == null || !ReferenceEquals(source, card) && !card.IsVisualAncestorOf(source))
            return false;
        return !source.GetSelfAndVisualAncestors()
            .TakeWhile(visual => !ReferenceEquals(visual, card))
            .OfType<ScrollViewer>()
            .Any(scroller => scroller.Offset.Y > 0);
    }

    private double DragDistance => FindCard() is { Bounds.Height: > 0 and var height } ? height : SlideDistance;

    // Where the drag has got to: the card's own offset, or the whole sheet's.
    private void DragTo(double offset)
    {
        if (FindCard() is not { } card)
        {
            SetOffset(_sheetTransform, offset);
            return;
        }
        CardTransform(card).Y = offset;
        Opacity = 1 - offset / Math.Max(1, DragDistance);
    }

    private double DraggedBy => FindCard() is { } card ? CardTransform(card).Y : GetOffset(_sheetTransform);

    // The finger's travel along the way the sheet leaves, and across it.
    private (double Along, double Across) Travel(Point start, Point current)
    {
        var dx = current.X - start.X;
        var dy = current.Y - start.Y;
        return Entrance == SheetEntrance.FromRight ? (dx, dy) : (dy, dx);
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // A sheet still sliding in has to be found settled, or the drag below
        // and the entrance would drive the same transform frame by frame.
        _finishEasing?.Invoke();

        _capturedForSwipe = false;
        _swipeStart = CanSwipeFrom(e.Source as Visual) && !StartedOnADraggableControl(e.Source as Visual)
            ? FingerPosition(e)
            : null;
    }

    // Now Playing's seek bar is dragged, on purpose, right across the middle of
    // the sheet - and a slider that has to be scrubbed without dismissing the
    // sheet is not an edge case there, it is the control the user reaches for
    // most, and a scrub wanders up and down as it goes. So a gesture that starts on any
    // range control (the seek bar, a scrollbar thumb) is that control's, and
    // this never looks at it again. So is one that starts on a row's drag
    // handle (.dragHandle): the Navigation Bar page's rows are dragged by it,
    // and a drag that wanders right must still be moving the row.
    private bool StartedOnADraggableControl(Visual? source)
    {
        for (var visual = source; visual != null && !ReferenceEquals(visual, this); visual = visual.GetVisualParent())
        {
            if (visual is RangeBase || visual is StyledElement { Classes: var classes } && classes.Contains("dragHandle"))
                return true;
        }

        return false;
    }

    // Where the finger is, measured against the window rather than against
    // this sheet - because this sheet is what the swipe moves. Measured against
    // itself, each step of travel read back as the finger having moved the
    // other way by as much, and the next move undid it: the sheet flickered
    // between positions under a finger moving steadily right. See
    // RubberBandScroll.FingerPosition, which had the same mistake.
    private static Point FingerPosition(PointerEventArgs e) => e.GetPosition(null);

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_swipeStart is not { } start)
            return;

        var (along, across) = Travel(start, FingerPosition(e));

        if (!_capturedForSwipe)
        {
            if (Math.Abs(along) < EarlyCommitThreshold && Math.Abs(across) < EarlyCommitThreshold)
                return;

            // Anything across the way out or ambiguous is the content's own
            // (Settings is one long scrolling list), and a drag the other way -
            // left, or up - is nothing at all: there is nowhere further in for
            // a sheet to go. Both abandon tracking without capturing, so
            // whatever is underneath keeps handling the pointer.
            if (along <= 0 || Math.Abs(along) <= Math.Abs(across) * DirectionRatio)
            {
                _swipeStart = null;
                return;
            }

            e.Pointer.Capture(this);
            _capturedForSwipe = true;
            // Dragged aside, it uncovers what is under it.
            IsCovering = false;
        }

        // Clamped so the drag only ever uncovers what is behind the sheet, never
        // pulls it past its own size, and never travels back past home.
        DragTo(Math.Clamp(along, 0, Math.Max(1, DragDistance)));
        e.Handled = true;
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var wasCaptured = _capturedForSwipe;
        if (wasCaptured)
            e.Pointer.Capture(null);
        _capturedForSwipe = false;

        if (_swipeStart is not { } start)
            return;
        _swipeStart = null;
        if (!wasCaptured)
            return;

        e.Handled = true;

        var (along, _) = Travel(start, FingerPosition(e));
        if (along > SwipeThreshold && DismissCommand is { } dismiss && dismiss.CanExecute(null))
        {
            dismiss.Execute(null);

            // Only if the command declined to actually close the sheet - it is
            // the ViewModel's decision, not this control's, and a sheet left
            // open must not be left parked halfway off the screen.
            if (!IsOpen)
                return;
        }

        SlideBackToRest();
    }

    private void OnPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        // Defensive, exactly as in ScreenStackPanel: something stealing the
        // capture mid-gesture must not leave the sheet stranded halfway.
        if (!_capturedForSwipe)
            return;

        _capturedForSwipe = false;
        _swipeStart = null;
        SlideBackToRest();
    }

    private void SlideBackToRest()
    {
        var from = DraggedBy;
        if (from == 0)
        {
            Settle();
            return;
        }

        Ease(p => DragTo(from * (1 - p)), Settle);
    }

    private static double EaseOut(double t) => 1 - Math.Pow(1 - t, 3);
}
