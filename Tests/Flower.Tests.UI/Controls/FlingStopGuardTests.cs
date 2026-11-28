using System;
using System.Reflection;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

using Flower.Controls;

using Xunit;

namespace Flower.Tests.Controls;

// Touching a list to stop a flick must not tap the row under the finger (see
// FlingStopGuard). The glide itself is raised by hand - headless input has no
// touch, so no real recognizer ever starts one - but the press and release go
// through the real input pipeline to a real Button, since whether a click
// happens is decided there and nowhere else.
public class FlingStopGuardTests
{
    private sealed class Harness
    {
        public Window Window { get; }
        public Button Row { get; }
        public int Clicks { get; private set; }
        // Somewhere else on the screen - the tab bar, under the list.
        public Button Tab { get; }
        public int TabClicks { get; private set; }
        // What the glide scrolls: the row's list.
        public Border List { get; private set; }
        private readonly Grid _screen;
        private static readonly Point Centre = new(200, 50);
        private static readonly Point OnTab = new(200, 150);

        public Harness()
        {
            Row = NewButton("A song");
            Row.Click += (_, _) => Clicks++;
            List = new Border { Child = Row };
            Tab = NewButton("Albums");
            Tab.Click += (_, _) => TabClicks++;
            Grid.SetRow(Tab, 1);

            _screen = new Grid { RowDefinitions = new RowDefinitions("100,100"), Children = { List, Tab } };
            var root = new Border { Child = _screen };
            FlingStopGuard.SetIsEnabled(root, true);

            Window = new Window { Width = 400, Height = 200, Content = root };
            Window.Styles.Add(new FluentTheme());
            Window.Show();
            Window.UpdateLayout();
            // Hit testing reads bounds the render pass computes.
            Window.CaptureRenderedFrame();
            Dispatcher.UIThread.RunJobs();
        }

        private static Button NewButton(string text) => new()
        {
            Content = text,
            // As the rows in the app have it. Without a brush of its own
            // this one is not hit-testable here, and no tap reaches it.
            Background = Brushes.Transparent,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch,
        };

        // Its constructor is internal - only the recognizer is meant to raise it.
        public void StartGlide(int id) => List.RaiseEvent((ScrollGestureInertiaStartingEventArgs)Activator.CreateInstance(
            typeof(ScrollGestureInertiaStartingEventArgs), BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null, args: [id, new Vector(0, 2000)], culture: null)!);

        public int LongPresses { get; private set; }

        public void Tap() => TapAt(Centre);

        public void TapTab() => TapAt(OnTab);

        private void TapAt(Point point)
        {
            Window.MouseMove(point);
            Window.MouseDown(point, MouseButton.Left);
            Window.MouseUp(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void A_touch_that_stops_a_glide_does_not_click()
    {
        var h = new Harness();
        h.StartGlide(7);

        h.Tap();

        Assert.Equal(0, h.Clicks);
    }

    [AvaloniaFact]
    public void A_tap_off_the_gliding_list_still_clicks()
    {
        // The list glides on under the tab bar; the tab is tapped.
        var h = new Harness();
        h.StartGlide(7);

        h.TapTab();

        Assert.Equal(1, h.TabClicks);
    }
}
