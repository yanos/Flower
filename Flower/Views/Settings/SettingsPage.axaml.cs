using System;
using System.Collections.Generic;
using System.ComponentModel;

using Avalonia.Controls;

using Flower.ViewModels;

namespace Flower.Views.Settings;

public partial class SettingsPage : UserControl
{
    // Under this the list of sections gives way to a picker, and a row's
    // control goes below its words.
    private const double NarrowWidth = 760;

    private readonly Dictionary<SettingsSection, Control> _sections = [];
    private SettingsPageViewModel? _page;

    public SettingsPage()
    {
        InitializeComponent();
        SizeChanged += (_, e) => Classes.Set("narrow", e.NewSize.Width < NarrowWidth);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_page != null)
            _page.PropertyChanged -= OnPagePropertyChanged;
        _page = DataContext as SettingsPageViewModel;
        if (_page != null)
            _page.PropertyChanged += OnPagePropertyChanged;
        ShowSection();
    }

    private void OnPagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SettingsPageViewModel.Section) or nameof(SettingsPageViewModel.Current))
            ShowSection();
    }

    private void ShowSection()
    {
        if (_page is not { Current: { } settings } page)
        {
            SectionHost.Content = null;
            return;
        }

        if (!_sections.TryGetValue(page.Section, out var view))
            _sections[page.Section] = view = Create(page.Section);
        view.DataContext = settings;
        if (ReferenceEquals(SectionHost.Content, view))
            return;

        SectionHost.Content = view;
        Scroller.Offset = default;
    }

    private static Control Create(SettingsSection section) => section switch
    {
        SettingsSection.General => new GeneralSection(),
        SettingsSection.Appearance => new AppearanceSection(),
        SettingsSection.Home => new HomeSection(),
        SettingsSection.Library => new LibrarySection(),
        SettingsSection.SemanticAudio => new SemanticAudioSection(),
        SettingsSection.Privacy => new PrivacySection(),
        SettingsSection.ServerGeneral => new ServerGeneralSection(),
        SettingsSection.ServerNetwork => new ServerNetworkSection(),
        SettingsSection.ServerLibrary => new ServerLibrarySection(),
        SettingsSection.ServerSemanticAudio => new ServerSemanticAudioSection(),
        _ => throw new ArgumentOutOfRangeException(nameof(section)),
    };
}
