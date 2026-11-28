using System.Threading;

namespace Flower.Services;

// A process-wide value that the code running now can replace for itself and
// whatever it starts (a Task.Run, a timer, a dispatcher post), and for
// nothing else. The test-only overrides are these, so that tests running side
// by side each see their own: a test sets ForThisFlow, a test run's floor
// sets Process.
public sealed class FlowOverride<T> where T : class
{
    private readonly AsyncLocal<T?> _flow = new();

    public T? Process { get; set; }

    public T? ForThisFlow
    {
        get => _flow.Value;
        set => _flow.Value = value;
    }

    // ForThisFlow's where one is set, the process's otherwise.
    public T? Value => _flow.Value ?? Process;
}
