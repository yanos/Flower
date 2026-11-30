using System;
using System.IO;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

using Flower.Services;
using Flower.Tests.TestSupport;
using Flower.Views;

using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace Flower.Tests.Views;

// The keys while covers are offered: which control has the focus, and what
// takes it away, lives in the view alone.
public sealed class ArtworkViewerTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("flower-artwork-viewer").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    // The host's own button had the focus, and is disabled while it searches.
    [AvaloniaFact]
    public void The_arrow_keys_step_after_the_search_button_had_the_focus()
    {
        var search = new Button { Content = "Find online" };
        var (window, viewer) = Open(search, () =>
        {
            search.Focus();
            search.IsEnabled = false;
            Dispatcher.UIThread.RunJobs();
            search.IsEnabled = true;
        });
        var steps = Steps(viewer);

        Press(window, PhysicalKey.ArrowRight);
        Press(window, PhysicalKey.ArrowLeft);

        Assert.Equal("><", steps());
    }

    [AvaloniaFact]
    public void The_arrow_keys_step_after_an_arrow_was_clicked()
    {
        var (window, viewer) = Open(new Button(), () => { });
        var steps = Steps(viewer);
        viewer.FindControl<Button>("NextButton")!.Focus();

        Press(window, PhysicalKey.ArrowRight);
        Press(window, PhysicalKey.ArrowLeft);

        Assert.Equal("><", steps());
    }

    // The button that was clicked is disabled while the cover is written.
    [AvaloniaFact]
    public void The_arrow_keys_step_after_the_focused_button_was_disabled()
    {
        var (window, viewer) = Open(new Button(), () => { });
        var steps = Steps(viewer);
        viewer.FindControl<Button>("UseButton")!.Focus();
        viewer.SetBusy(true, "Using this cover");
        Dispatcher.UIThread.RunJobs();
        viewer.SetBusy(false);

        Press(window, PhysicalKey.ArrowRight);

        Assert.Equal(">", steps());
    }

    // A click on the picture or the black around it, on nothing focusable.
    [AvaloniaFact]
    public void The_arrow_keys_step_after_the_picture_was_clicked()
    {
        var (window, viewer) = Open(new Button(), () => { });
        var steps = Steps(viewer);
        window.MouseDown(new(400, 250), MouseButton.Left);
        window.MouseUp(new(400, 250), MouseButton.Left);

        Press(window, PhysicalKey.ArrowRight);

        Assert.Equal(">", steps());
    }

    [AvaloniaFact]
    public void The_arrow_keys_step_after_the_host_took_the_focus_back()
    {
        var box = new TextBox();
        var (window, viewer) = Open(box, () => { });
        var steps = Steps(viewer);
        box.Focus();

        Press(window, PhysicalKey.ArrowRight);

        Assert.Equal(">", steps());
    }

    [AvaloniaFact]
    public void A_closed_viewer_leaves_the_keys_alone()
    {
        var (window, viewer) = Open(new Button(), () => { });
        var steps = Steps(viewer);
        viewer.Close();

        Press(window, PhysicalKey.ArrowRight);

        Assert.Equal("", steps());
    }

    [AvaloniaFact]
    public async Task Stepping_past_either_end_goes_round_to_the_other()
    {
        using var large = Cover("large.png", 60);
        using var small = Cover("small.png", 30);
        var (window, viewer) = Open(new Button(), () => { });
        await OnlineCoverPicker.ChooseAsync(viewer, new OnlineCoverArt(NullLogger.Instance),
            [new("Large", "", large.Url), new("Small", "", small.Url)],
            (_, _) => Task.CompletedTask, () => "", TestContext.Current.CancellationToken);
        await Shows(viewer, "Large");

        Press(window, PhysicalKey.ArrowLeft);
        await Shows(viewer, "Small");
        Press(window, PhysicalKey.ArrowRight);
        await Shows(viewer, "Large");
    }

    private static Task Shows(ArtworkViewer viewer, string album) =>
        UiWait.Until(() => viewer.FindControl<TextBlock>("Caption")!.Text == album, $"{album} is shown");

    private LocalFileServer Cover(string name, int pixels)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, SyntheticPng.Build(pixels, pixels));
        return new LocalFileServer(path);
    }

    private static (Window, ArtworkViewer) Open(Control host, Action before)
    {
        var window = new Window { Width = 800, Height = 600, Content = host };
        window.Styles.Add(new FluentTheme());
        window.Show();
        Dispatcher.UIThread.RunJobs();
        before();
        var viewer = new ArtworkViewer { OffersChoice = true };
        viewer.Open(window);
        viewer.SetCount(3);
        Dispatcher.UIThread.RunJobs();
        return (window, viewer);
    }

    private static Func<string> Steps(ArtworkViewer viewer)
    {
        var steps = "";
        viewer.PreviousRequested += (_, _) => steps += "<";
        viewer.NextRequested += (_, _) => steps += ">";
        return () => steps;
    }

    private static void Press(Window window, PhysicalKey key)
    {
        window.KeyPressQwerty(key, RawInputModifiers.None);
        window.KeyReleaseQwerty(key, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }
}
