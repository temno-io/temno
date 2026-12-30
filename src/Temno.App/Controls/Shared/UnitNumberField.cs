using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Temno.App.Theme;
using Temno.Core.Ui;
using Windows.System;
using Windows.UI.Core;

namespace Temno.App.Controls.Shared;

/// <summary>
/// A numeric field that shows its unit inline (<c>48 pt</c>, <c>500 ms</c>, <c>100%</c>) and can be
/// dragged to change. Mac <c>ScrubbableNumberField</c>; see <c>docs/DESIGN.md</c> §3.
/// </summary>
/// <remarks>
/// <para>
/// Replaces the spinner <see cref="NumberBox"/> (192 app-wide, 47 in the Inspector). All four input
/// routes — typing, dragging, the wheel and the arrow keys — funnel through <see cref="Commit"/>, so
/// clamping, snapping and change notification cannot diverge between them.
/// </para>
/// <para>
/// Every value decision lives in <see cref="UnitFieldSpec"/> (Temno.Core, WinUI-free and unit
/// tested). This class is the shell: pointer capture, focus, and rendering.
/// </para>
/// </remarks>
public sealed partial class UnitNumberField : UserControl
{
    /// <summary>Drag must exceed this before it counts, so a click can still focus the field.</summary>
    private const double DragThresholdPixels = 3;

    /// <summary>
    /// Text inset. The top inset puts the 13 px value on the same baseline as the row's 12 px label,
    /// which <c>EditorRow</c> centres in the 32 px row; the old 2 px inset left every value about
    /// 4 px above its label.
    /// </summary>
    private static readonly Thickness TextPadding = new(
        AppTheme.Spacing.Sm, AppTheme.Spacing.Sm, AppTheme.Spacing.Sm, AppTheme.Spacing.Sm);

    private readonly TextBox _text = new()
    {
        BorderThickness = new Thickness(AppTheme.BorderWidth.Thin),
        FontSize = AppTheme.FontSize.EditorValue,
        TextAlignment = TextAlignment.Left,
        Padding = TextPadding,
        MinWidth = 0,
        Background = AppTheme.Background.RaisedBrush,
    };

    /// <summary>
    /// The unit while editing, drawn inside the field's right edge. Unfocused, the unit is part of the
    /// text (<c>48 pt</c>); it used to move outside the box on focus, narrowing the field and shifting
    /// every row edge by the unit's width.
    /// </summary>
    private readonly TextBlock _unit = new()
    {
        FontSize = AppTheme.FontSize.Sm,
        Foreground = AppTheme.Text.TertiaryBrush,
        VerticalAlignment = VerticalAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Right,
        IsHitTestVisible = false,
        Margin = new Thickness(AppTheme.Spacing.None, AppTheme.Spacing.None, AppTheme.Spacing.Sm, AppTheme.Spacing.None),
    };

    private readonly Grid _root;

    /// <summary>
    /// Transparent hit-target sitting over the text box while the field is not being edited.
    /// Without it the <see cref="TextBox"/> consumes the pointer for caret placement and text
    /// selection, and the drag gesture never reaches this control at all — which is exactly what
    /// happened on the first run of this package: the scrub math was correct and unreachable.
    /// </summary>
    private readonly Border _scrubSurface = new()
    {
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
    };

    private bool _pointerDown;
    private bool _dragging;
    private bool _keepScrubSurfaceOnFocus;
    private double _dragStartX;
    private double _dragStartValue;
    private bool _doubleClickGuardActive;
    private bool _absorbingSecondClick;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _doubleClickGuardTimer;
    private bool _syncingText;
    private bool _liveTyping;
    private bool _typedWhileFocused;
    private double _focusStartValue;
    private bool _focusStartMixed;
    private string _lastSyncedText = "";
    private readonly Action _flashCommit;

    public UnitNumberField()
    {
        _root = new Grid();
        _root.Children.Add(_text);
        _root.Children.Add(_scrubSurface);   // above the text box while not editing
        _root.Children.Add(_unit);           // above both, inside the field's right edge
        _text.Loaded += (_, _) => HideClearButton();

        _text.LostFocus += (_, _) =>
        {
            IsCommittingFromLostFocus = true;
            try
            {
                CommitFromText();
            }
            finally
            {
                IsCommittingFromLostFocus = false;
                _typedWhileFocused = false;
                _keepScrubSurfaceOnFocus = false;
                CancelDoubleClickGuard(collapseScrubSurface: false);
            }
            _scrubSurface.Visibility = Visibility.Visible;   // scrubbing available again
        };
        _text.AddHandler(KeyDownEvent, new KeyEventHandler(OnTextKeyDown), handledEventsToo: true);
        _text.AddHandler(DoubleTappedEvent, new DoubleTappedEventHandler(OnTextDoubleTapped), handledEventsToo: true);
        _text.TextChanged += OnTextChanged;
        _text.GotFocus += (_, _) =>
        {
            _focusStartValue = Value;
            _focusStartMixed = IsMixed;
            _typedWhileFocused = false;
            var keepSurface = _keepScrubSurfaceOnFocus;
            _keepScrubSurfaceOnFocus = false;
            if (!_pointerDown && !keepSurface && !_doubleClickGuardActive)
                _scrubSurface.Visibility = Visibility.Collapsed;
            HideClearButton();
            ShowEditableText();
        };

        _scrubSurface.PointerPressed += OnPointerPressed;
        _scrubSurface.PointerMoved += OnPointerMoved;
        _scrubSurface.PointerReleased += OnPointerReleased;
        _scrubSurface.PointerCaptureLost += OnPointerCaptureLost;
        _scrubSurface.PointerEntered += (_, _) => SetScrubCursor(true);
        _scrubSurface.PointerExited += (_, _) => SetScrubCursor(false);
        _root.PointerWheelChanged += OnPointerWheel;
        Unloaded += (_, _) => CancelDoubleClickGuard(collapseScrubSurface: false);

        RegisterPropertyChangedCallback(AutomationProperties.AutomationIdProperty, (_, _) => SyncAutomation());
        RegisterPropertyChangedCallback(AutomationProperties.NameProperty, (_, _) => SyncAutomation());
        RegisterPropertyChangedCallback(ToolTipService.ToolTipProperty, (_, _) => SyncAutomation());
        Loaded += (_, _) => SyncAutomation();

        Content = _root;
        IsTabStop = false;
        _flashCommit = Motion.AttachFieldChrome(_text, _root);
        Sync();
    }

    /// <summary>Raised after any committed change, whatever the input route.</summary>
    public event EventHandler<double>? ValueChanged;
    public event RoutedEventHandler? CommitRequested;

    /// <summary>
    /// Raised once when a scrub drag ends (pointer release or capture loss after a drag).
    /// A drag raises <see cref="ValueChanged"/> on every tick but neither <c>LostFocus</c> nor
    /// <see cref="CommitRequested"/>, so without this the Inspector's live edit would stay open
    /// until focus happened to move — the Adjust tab's drags never reached the clip at all.
    /// A press that never becomes a drag is a click-to-type and does not raise this.
    /// </summary>
    public event EventHandler? ScrubCompleted;

    /// <summary>Raised when Escape cancels a live typed edit and restores the pre-focus value.</summary>
    public event EventHandler? EditCanceled;

    public static readonly DependencyProperty SpecProperty = DependencyProperty.Register(
        nameof(Spec), typeof(UnitFieldSpec), typeof(UnitNumberField),
        new PropertyMetadata(new UnitFieldSpec(), (d, _) => ((UnitNumberField)d).Sync()));

    /// <summary>Unit, range, step, drag sensitivity and default. Never null.</summary>
    public UnitFieldSpec Spec
    {
        get => (UnitFieldSpec)GetValue(SpecProperty) ?? new UnitFieldSpec();
        set => SetValue(SpecProperty, value ?? new UnitFieldSpec());
    }

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(UnitNumberField),
        new PropertyMetadata(0d, (d, _) => ((UnitNumberField)d).Sync()));

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public static readonly DependencyProperty IsMixedProperty = DependencyProperty.Register(
        nameof(IsMixed), typeof(bool), typeof(UnitNumberField),
        new PropertyMetadata(false, (d, _) => ((UnitNumberField)d).Sync()));

    /// <summary>
    /// Mac <c>ScrubbableNumberField</c> when <c>value == nil</c>: the field paints
    /// <see cref="MixedValue.Marker"/>, scrubbing is off, and a typed commit clears the mixed state
    /// so the new number stamps the whole selection.
    /// </summary>
    public bool IsMixed
    {
        get => (bool)GetValue(IsMixedProperty);
        set => SetValue(IsMixedProperty, value);
    }

    /// <summary>True when the value differs from the spec's default — drive an <see cref="EditorRow"/> reset with this.</summary>
    public bool DiffersFromDefault => !IsMixed && Spec.DiffersFromDefault(Value);

    /// <summary>True while <see cref="ValueChanged"/> is firing specifically due to focus loss.</summary>
    internal bool IsCommittingFromLostFocus { get; private set; }

    /// <summary>True while <see cref="ValueChanged"/> is firing live during typing inside the text box.</summary>
    internal bool IsLiveTyping => _liveTyping;

    /// <summary>
    /// The field holds typing that has not been committed. Only then are the undo keys the
    /// text box's own; a committed field's text is exactly what <see cref="Sync"/> writes on focus.
    /// </summary>
    public bool HasPendingText
    {
        get
        {
            if (_text.FocusState == FocusState.Unfocused) return false;
            var text = _text.Text;
            // A mixed field opens empty for typing, so empty is its committed text.
            if (IsMixed && text.Length == 0) return false;
            return !string.Equals(text, _lastSyncedText, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Flushes any uncommitted typing immediately so playhead seeks or adjacent button clicks
    /// commit at the frame where the user typed instead of losing or mis-framing the edit.
    /// </summary>
    public bool CommitPendingEdit()
    {
        var text = _text.Text;
        if (IsMixed && text.Length == 0) return false;
        if (string.Equals(text, _lastSyncedText, StringComparison.Ordinal)) return false;
        CommitFromText();
        return true;
    }

    /// <summary>Restores the spec default through the same commit path as every other route.</summary>
    public void ResetToDefault() => Commit(Spec.Default);

    /// <summary>
    /// The single write path. Everything else — typing, dragging, wheel, arrows, reset — calls this.
    /// </summary>
    private void Commit(double raw)
    {
        var clamped = Spec.Clamp(raw);
        var wasMixed = IsMixed;
        if (wasMixed) IsMixed = false;
        var changed = wasMixed || Math.Abs(clamped - Value) > double.Epsilon;
        Value = clamped;          // Sync() runs via the property callback
        if (changed)
        {
            ValueChanged?.Invoke(this, clamped);
            _flashCommit();
        }
        else Sync();              // repaint a rejected edit back to the good value
    }

    private bool CommitFromText()
    {
        // Avoid spurious commits (and auto-keyframes) when a fractional interpolated value was
        // focused and blurred without the user editing the text.
        if (string.Equals(_text.Text, _lastSyncedText, StringComparison.Ordinal))
        {
            Sync();
            return true;
        }
        if (Spec.TryParse(_text.Text, out var parsed))
        {
            var beforeFocus = _focusStartValue;
            Commit(parsed);
            if (_typedWhileFocused && Math.Abs(Value - beforeFocus) > double.Epsilon)
                _flashCommit();
            return true;
        }
        RevertFocusEdit();        // unparseable: revert to pre-focus value rather than commit a valid prefix
        return false;
    }

    private void OnTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingText)
            return;
        if (_text.FocusState == FocusState.Unfocused)
        {
            // UIA ValuePattern.SetValue updates Text without focusing the box first.
            if (string.Equals(_text.Text, _lastSyncedText, StringComparison.Ordinal))
                return;
            if (CommitFromText())
                CommitRequested?.Invoke(this, new RoutedEventArgs());
            return;
        }
        // WinUI dispatches TextChanged asynchronously after Sync()/ShowEditableText() resets _syncingText.
        // Ignore that synthetic event so it never drops the double-click guard or marks the field typed.
        if (!_typedWhileFocused && string.Equals(_text.Text, _lastSyncedText, StringComparison.Ordinal))
            return;
        CancelDoubleClickGuard(collapseScrubSurface: true);
        _typedWhileFocused = true;
        if (!Spec.TryParse(_text.Text, out var parsed))
            return;
        var clamped = Spec.Clamp(parsed);
        var wasMixed = IsMixed;
        var changed = wasMixed || Math.Abs(clamped - Value) > double.Epsilon;
        if (!changed)
            return;

        _liveTyping = true;
        try
        {
            if (wasMixed) IsMixed = false;
            Value = clamped;
            ValueChanged?.Invoke(this, clamped);
        }
        finally
        {
            _liveTyping = false;
        }
    }

    private void RevertFocusEdit()
    {
        var reverted = _typedWhileFocused
            || IsMixed != _focusStartMixed
            || Math.Abs(Value - _focusStartValue) > double.Epsilon;
        _typedWhileFocused = false;
        if (reverted)
        {
            IsMixed = _focusStartMixed;
            Value = _focusStartValue;
            Sync();
            if (!IsMixed)
                ValueChanged?.Invoke(this, Value);
            EditCanceled?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            Sync();
        }
    }

    private void Sync()
    {
        if (_syncingText) return;
        var spec = Spec;
        if (_liveTyping)
        {
            SyncAutomation();
            return;
        }
        _syncingText = true;
        if (IsMixed && _text.FocusState == FocusState.Unfocused)
        {
            _text.Text = MixedValue.Marker;
            _lastSyncedText = _text.Text;
            ShowUnit("");
            _text.Foreground = AppTheme.Text.TertiaryBrush;
            SyncAutomation();
            _syncingText = false;
            return;
        }

        _text.ClearValue(Control.ForegroundProperty);
        _text.Text = _text.FocusState != FocusState.Unfocused
            ? spec.FormatEditable(Value)
            : spec.Format(Value);
        _lastSyncedText = _text.Text;
        // The suffix lives inside the field's own text when unfocused, so the separate unit label
        // only shows while editing — otherwise the unit would appear twice.
        ShowUnit(_text.FocusState != FocusState.Unfocused ? spec.Unit : "");
        SyncAutomation();
        _syncingText = false;
    }

    private void SyncAutomation()
    {
        var id = AutomationProperties.GetAutomationId(this);
        if (!string.IsNullOrEmpty(id))
            AutomationProperties.SetAutomationId(_text, id);
        var explicitName = AutomationProperties.GetName(this);
        var fallback = IsMixed && _text.FocusState == FocusState.Unfocused
            ? MixedValue.Marker
            : Spec.Format(Value);
        AutomationProperties.SetName(_text, !string.IsNullOrEmpty(explicitName) ? explicitName : fallback);
        var tip = ToolTipService.GetToolTip(this);
        ToolTipService.SetToolTip(_text, tip);
        ToolTipService.SetToolTip(_scrubSurface, tip);
    }

    /// <summary>Shows <paramref name="unit"/> inside the field and keeps typed text clear of it.</summary>
    private void ShowUnit(string unit)
    {
        _unit.Text = unit;
        if (string.IsNullOrEmpty(unit))
        {
            _unit.Visibility = Visibility.Collapsed;
            _text.Padding = TextPadding;
            return;
        }
        _unit.Visibility = Visibility.Visible;
        _unit.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        _text.Padding = new Thickness(
            TextPadding.Left, TextPadding.Top,
            TextPadding.Right + _unit.DesiredSize.Width + AppTheme.Spacing.Xs, TextPadding.Bottom);
    }

    /// <summary>
    /// A number field has no use for TextBox's clear button: focus already selects the whole value,
    /// and the button sat between the number and its unit. WinUI exposes no switch, so the template
    /// part is zero-width and invisible.
    /// </summary>
    private void HideClearButton()
    {
        if (FindNamed(_text, "DeleteButton") is not FrameworkElement clear) return;
        // Zero width removes its column; zero opacity hides the glyph, which XAML does not clip.
        clear.Width = 0;
        clear.MinWidth = 0;
        clear.Opacity = 0;
        clear.IsHitTestVisible = false;
    }

    private static FrameworkElement? FindNamed(DependencyObject root, string name)
    {
        if (root is FrameworkElement element && element.Name == name)
            return element;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            if (FindNamed(VisualTreeHelper.GetChild(root, i), name) is { } found)
                return found;
        }
        return null;
    }

    private void ShowEditableText()
    {
        _syncingText = true;
        _text.ClearValue(Control.ForegroundProperty);
        _text.Text = IsMixed ? "" : Spec.FormatEditable(Value);
        _lastSyncedText = _text.Text;
        ShowUnit(Spec.Unit);
        _text.SelectAll();
        _syncingText = false;
    }

    private static bool ShiftHeld()
        => InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(CoreVirtualKeyStates.Down);

    private void OnTextKeyDown(object sender, KeyRoutedEventArgs e)
    {
        CancelDoubleClickGuard(collapseScrubSurface: true);
        switch (e.Key)
        {
            case VirtualKey.Enter:
                if (CommitFromText())
                {
                    _focusStartValue = Value;
                    _focusStartMixed = IsMixed;
                    _typedWhileFocused = false;
                    CommitRequested?.Invoke(this, new RoutedEventArgs());
                }
                e.Handled = true;
                break;
            case VirtualKey.Escape:
                RevertFocusEdit();
                e.Handled = true;
                break;
            case VirtualKey.Up:
                if (IsMixed) { e.Handled = true; break; }
                Commit(Spec.Nudge(Value, 1, ShiftHeld()));
                e.Handled = true;
                break;
            case VirtualKey.Down:
                if (IsMixed) { e.Handled = true; break; }
                Commit(Spec.Nudge(Value, -1, ShiftHeld()));
                e.Handled = true;
                break;
        }
    }

    private void OnPointerWheel(object sender, PointerRoutedEventArgs e)
    {
        // Only while focused, so scrolling a panel does not silently rewrite values under the cursor.
        if (_text.FocusState == FocusState.Unfocused || IsMixed) return;
        var delta = e.GetCurrentPoint(_root).Properties.MouseWheelDelta;
        if (delta == 0) return;
        Commit(Spec.Nudge(Value, Math.Sign(delta), ShiftHeld()));
        e.Handled = true;
    }

    private void EnterEditMode(FocusState focusState, bool fromClick = false)
    {
        if (fromClick)
        {
            // Keep _scrubSurface over _text across the double-click interval so Click 2 of a
            // double-click on an unfocused field never collapses TextBox's SelectAll() to a caret.
            // Keyboard typing goes straight to the focused _text and cancels this guard immediately.
            _keepScrubSurfaceOnFocus = false;
            _doubleClickGuardActive = true;
            _absorbingSecondClick = false;
            StartDoubleClickGuardTimer();
            if (_text.FocusState == FocusState.Unfocused)
                _text.Focus(focusState);
            else
            {
                HideClearButton();
                ShowEditableText();
            }
            SetScrubCursor(false);
            return;
        }

        CancelDoubleClickGuard(collapseScrubSurface: true);
        _keepScrubSurfaceOnFocus = false;
        if (_text.FocusState == FocusState.Unfocused)
        {
            _text.Focus(focusState);
        }
        else
        {
            HideClearButton();
            ShowEditableText();
        }
    }

    private void StartDoubleClickGuardTimer()
    {
        if (_doubleClickGuardTimer is null)
        {
            _doubleClickGuardTimer = DispatcherQueue.CreateTimer();
            _doubleClickGuardTimer.Interval = TimeSpan.FromMilliseconds(450);
            _doubleClickGuardTimer.IsRepeating = false;
            _doubleClickGuardTimer.Tick += (_, _) =>
            {
                if (_absorbingSecondClick)
                    return;
                _doubleClickGuardActive = false;
                if (_text.FocusState != FocusState.Unfocused)
                    _scrubSurface.Visibility = Visibility.Collapsed;
            };
        }
        _doubleClickGuardTimer.Stop();
        _doubleClickGuardTimer.Start();
    }

    private void CancelDoubleClickGuard(bool collapseScrubSurface)
    {
        _doubleClickGuardTimer?.Stop();
        _doubleClickGuardActive = false;
        _absorbingSecondClick = false;
        if (collapseScrubSurface && _scrubSurface.Visibility == Visibility.Visible)
            _scrubSurface.Visibility = Visibility.Collapsed;
    }

    private void FinishAbsorbedSecondClick()
    {
        _absorbingSecondClick = false;
        _doubleClickGuardActive = false;
        _doubleClickGuardTimer?.Stop();
        _scrubSurface.Visibility = Visibility.Collapsed;
        if (_text.FocusState != FocusState.Unfocused)
            _text.SelectAll();
    }

    private void OnTextDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_text.FocusState != FocusState.Unfocused)
                _text.SelectAll();
        });
    }

    private void FocusAfterScrub()
    {
        // A scrub owns keyboard Undo too; keep the scrub surface ready for another drag.
        // WinUI delivers GotFocus asynchronously, so GotFocus clears _keepScrubSurfaceOnFocus.
        if (_text.FocusState != FocusState.Unfocused)
            return;
        _keepScrubSurfaceOnFocus = true;
        if (!_text.Focus(FocusState.Programmatic))
            _keepScrubSurfaceOnFocus = false;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(_root);
        if (!point.Properties.IsLeftButtonPressed) return;
        if (_doubleClickGuardActive)
        {
            _doubleClickGuardTimer?.Stop();
            _doubleClickGuardActive = false;
            e.Handled = true;
            if (_scrubSurface.CapturePointer(e.Pointer))
                _absorbingSecondClick = true;
            else
                FinishAbsorbedSecondClick();
            return;
        }
        _pointerDown = true;
        _dragging = false;
        _dragStartX = point.Position.X;
        _dragStartValue = Value;
        e.Handled = true;
        if (!_scrubSurface.CapturePointer(e.Pointer))
        {
            _pointerDown = false;
            EnterEditMode(FocusState.Pointer, fromClick: true);
        }
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_pointerDown || IsMixed) return;
        var dx = e.GetCurrentPoint(_root).Position.X - _dragStartX;
        if (!_dragging && Math.Abs(dx) < DragThresholdPixels) return;
        _dragging = true;
        Commit(Spec.Scrub(_dragStartValue, dx, ShiftHeld()));
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_absorbingSecondClick)
        {
            _scrubSurface.ReleasePointerCapture(e.Pointer);
            e.Handled = true;
            FinishAbsorbedSecondClick();
            return;
        }
        if (!_pointerDown) return;
        var wasDragging = _dragging;
        EndDrag();
        _scrubSurface.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
        if (wasDragging)
        {
            FocusAfterScrub();
            return;
        }
        // A press that never became a drag is a click: step aside and let the user type.
        EnterEditMode(FocusState.Pointer, fromClick: true);
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_absorbingSecondClick)
        {
            FinishAbsorbedSecondClick();
            return;
        }
        if (!_pointerDown) return;
        var wasDragging = _dragging;
        EndDrag();
        if (wasDragging)
        {
            FocusAfterScrub();
            return;
        }
        // Synthetic or rapid clicks can drop capture before PointerReleased; still focus for typing.
        EnterEditMode(FocusState.Programmatic, fromClick: true);
    }

    private void EndDrag()
    {
        var wasDragging = _dragging;
        _pointerDown = false;
        _dragging = false;
        if (wasDragging)
            ScrubCompleted?.Invoke(this, EventArgs.Empty);
    }

    private void SetScrubCursor(bool scrub)
        => ProtectedCursor = InputSystemCursor.Create(
            scrub && !_doubleClickGuardActive && !_absorbingSecondClick
                ? InputSystemCursorShape.SizeWestEast
                : InputSystemCursorShape.Arrow);
}
