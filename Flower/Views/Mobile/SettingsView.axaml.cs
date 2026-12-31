using System;
using System.ComponentModel;
using System.Linq;

using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Flower.Audio.Ffmpeg;
using Flower.Controls;
using Flower.Services;
using Flower.ViewModels;
using Flower.ViewModels.Mobile;

namespace Flower.Views.Mobile;

public partial class SettingsView : UserControl
{
    private IInputPane? _pane;

    public SettingsView()
    {
        InitializeComponent();

        // The decoder's own versions under the app's: which FFmpeg is playing
        // is the first thing to ask about a track that will not.
        VersionTextBlock.Text = DecoderVersion.Display is { } decoder
            ? $"Version {AppVersion.Display} · {decoder}"
            : $"Version {AppVersion.Display}";
        ReportIssueLink.NavigateUri = IssueLink.General(AppVersion.Full, IssueLink.Platform);
        PrivacyPolicyLink.NavigateUri = new Uri(CrashReportingNoticeViewModel.PrivacyPage);

        AttachedToVisualTree += (_, _) => Hook();
        DetachedFromVisualTree += (_, _) => Unhook();

        // Home's shelves, dragged into the order the page shows them in.
        _ = new HandleDragReorder(HomeShelfList,
            item => item is HomeShelfSettingRow row && Main is { } main ? main.HomeShelfSettings.IndexOf(row) : -1,
            (item, to) => Main?.MoveHomeShelf(((HomeShelfSettingRow)item).Shelf, to));
    }

    // With no server yet, adding one is what a listener is here for, so it
    // takes the hidden Server card's place at the top; once there is one, it is a rare
    // need and goes further down, after Album art.
    private MainViewModel? _placedFor;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_placedFor != null)
            _placedFor.PropertyChanged -= Main_PropertyChanged;
        _placedFor = Main;
        if (_placedFor != null)
            _placedFor.PropertyChanged += Main_PropertyChanged;
        PlaceAddServer();
    }

    private void Main_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.PairedServerAlias))
            PlaceAddServer();
    }

    private void PlaceAddServer()
    {
        if (AddServerCard.Parent is not Panel page)
            return;
        var after = string.IsNullOrEmpty(Main?.PairedServerAlias) ? ServerCard : AlbumArtCard;
        if (page.Children.IndexOf(AddServerCard) == page.Children.IndexOf(after) + 1)
            return;
        page.Children.Remove(AddServerCard);
        page.Children.Insert(page.Children.IndexOf(after) + 1, AddServerCard);
    }

    private MainViewModel? Main => (DataContext as MobileMainViewModel)?.Main;

    private void LicencesToggle_IsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (LicencesToggle.IsChecked == true && string.IsNullOrEmpty(LicencesTextBlock.Text))
            LicencesTextBlock.Text = OpenSourceNotices.Text;
    }

    // SoftKeyboard.AvoidOcclusion on the scroller ends the viewport above the
    // keyboard, but nothing then moves the box being typed into up into what
    // is left of it - the server address field sits near the bottom of a long
    // sheet, so it stays exactly where the keyboard now is. Scrolling it into
    // view is this half.
    private void Hook()
    {
        if (_pane != null)
            return;

        _pane = TopLevel.GetTopLevel(this)?.InputPane;
        if (_pane != null)
            _pane.StateChanged += OnInputPaneStateChanged;
    }

    private void Unhook()
    {
        if (_pane == null)
            return;

        _pane.StateChanged -= OnInputPaneStateChanged;
        _pane = null;
    }

    private void OnInputPaneStateChanged(object? sender, InputPaneStateEventArgs e)
    {
        if (e.NewState != InputPaneState.Open)
            return;

        // The scroller's own inset is applied from this same event, so the
        // viewport is still full height right now. Loaded priority runs after
        // the layout pass that shrinks it.
        Dispatcher.UIThread.Post(() =>
        {
            if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not Control focused)
                return;
            if (!focused.GetVisualAncestors().Contains(ContentScroller))
                return;

            // A rect taller than the box itself, so it lands clear of the
            // keyboard's edge rather than flush against it - the hint line
            // under the field is part of what is being read while typing.
            focused.BringIntoView(new(0, 0, focused.Bounds.Width, focused.Bounds.Height + 48));
        }, DispatcherPriority.Loaded);
    }

    // Copying is how a code reaches the device being paired - see the button's
    // own comment in the XAML.
    private void CopyPairingCodeButton_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ViewModels.Mobile.MobileMainViewModel vm || vm.Main.PairingCodes.Code is not { Length: > 0 } code)
            return;

        _ = TopLevel.GetTopLevel(this)?.Clipboard?.SetTextAsync(code);
    }

    private void CopyPairingInviteButton_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ViewModels.Mobile.MobileMainViewModel vm || vm.Main.PairingCodes.Invite is not { Length: > 0 } invite)
            return;

        _ = TopLevel.GetTopLevel(this)?.Clipboard?.SetTextAsync(invite);
    }
}
