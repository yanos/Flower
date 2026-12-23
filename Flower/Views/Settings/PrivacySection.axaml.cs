using Avalonia.Controls;
using Avalonia.Interactivity;

using Flower.Services;
using Flower.ViewModels;

namespace Flower.Views.Settings;

public partial class PrivacySection : UserControl
{
    public PrivacySection() => InitializeComponent();

    private void OpenPrivacyPage_Click(object? sender, RoutedEventArgs e) =>
        PlatformShell.OpenUrl(CrashReportingNoticeViewModel.PrivacyPage);
}
