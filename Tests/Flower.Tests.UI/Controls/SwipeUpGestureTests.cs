using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;

using Flower.Controls;

using Xunit;

namespace Flower.Tests.Controls;

// The mini player opens Now Playing to a swipe up, and is itself mostly
// buttons - so what matters is that a swipe is never also a press.
public class SwipeUpGestureTests
{
    [AvaloniaTheory]
    [InlineData(0, 0, 0, 1)]    // a tap
    [InlineData(2, -8, 0, 1)]   // a tap that wandered
    [InlineData(0, -80, 1, 0)]  // up
    [InlineData(0, 80, 0, 0)]   // down
    [InlineData(80, -20, 0, 1)] // sideways, let go still on the button
    public void Only_a_swipe_up_counts_and_it_does_not_press_the_button(double dx, double dy, int swipes, int clicks)
    {
        var swiped = 0;
        var clicked = 0;
        var button = new Button
        {
            Template = new FuncControlTemplate<Button>((_, _) => new Border { Background = Brushes.Gray }),
        };
        button.Click += (_, _) => clicked++;
        var host = new Border { Height = 56, Width = 300, Child = button };
        _ = new SwipeUpGesture(host, () => swiped++);
        var window = new Window { Width = 400, Height = 400, Content = host };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var start = new Point(200, 200);
            window.MouseDown(start, MouseButton.Left);
            for (var i = 1; i <= 4; i++)
                window.MouseMove(start + new Vector(dx * i / 4, dy * i / 4), RawInputModifiers.LeftMouseButton);
            window.MouseUp(start + new Vector(dx, dy), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(swipes, swiped);
            Assert.Equal(clicks, clicked);
        }
        finally
        {
            window.Close();
        }
    }
}
