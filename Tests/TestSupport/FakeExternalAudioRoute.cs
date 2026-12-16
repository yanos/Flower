using System;

using Flower.Audio;

namespace Flower.Tests.TestSupport
{
    // The AirPlay route as RoutedAudioSink sees it, moved by the test.
    internal sealed class FakeExternalAudioRoute : IExternalAudioRoute
    {
        public bool IsActive { get; private set; }

        public bool ChangedByUser { get; private set; }

        public event EventHandler? Changed;

        public void MoveTo(bool external, bool byUser)
        {
            IsActive = external;
            ChangedByUser = byUser;
            Changed?.Invoke(this, EventArgs.Empty);
        }

        public IQueuedAudioOutput CreateOutput(uint sampleRate) => new FakeQueuedAudioOutput();
    }
}
