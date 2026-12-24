using System;

using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;

namespace Flower.Controls;

/// <summary>
/// A tab in the phone's tab bar: a button that also tells a screen reader
/// whether it is the one showing, which only its highlight says otherwise.
/// Styled by the class <c>current</c>, which follows <see cref="IsCurrent"/>.
/// </summary>
public sealed class TabButton : Button
{
    public static readonly StyledProperty<bool> IsCurrentProperty =
        AvaloniaProperty.Register<TabButton, bool>(nameof(IsCurrent));

    public bool IsCurrent
    {
        get => GetValue(IsCurrentProperty);
        set => SetValue(IsCurrentProperty, value);
    }

    public static readonly StyledProperty<bool> IsUnderSheetProperty =
        AvaloniaProperty.Register<TabButton, bool>(nameof(IsUnderSheet));

    /// <summary>Now Playing is over every tab's screen, so none is showing.</summary>
    public bool IsUnderSheet
    {
        get => GetValue(IsUnderSheetProperty);
        set => SetValue(IsUnderSheetProperty, value);
    }

    private bool IsShowing => IsCurrent && !IsUnderSheet;

    private bool _wasShowing;

    protected override Type StyleKeyOverride => typeof(Button);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsCurrentProperty)
            Classes.Set("current", IsCurrent);
        else if (change.Property != IsUnderSheetProperty)
            return;

        if (IsShowing == _wasShowing)
            return;
        _wasShowing = IsShowing;
        ControlAutomationPeer.FromElement(this)?.RaisePropertyChangedEvent(
            SelectionItemPatternIdentifiers.IsSelectedProperty, !IsShowing, IsShowing);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(TabButton owner) : ButtonAutomationPeer(owner), ISelectionItemProvider
    {
        public bool IsSelected => owner.IsShowing;
        public ISelectionProvider? SelectionContainer => null;

        public void Select() => Invoke();
        public void AddToSelection() => Invoke();

        // One tab is always showing.
        public void RemoveFromSelection()
        {
        }
    }
}
