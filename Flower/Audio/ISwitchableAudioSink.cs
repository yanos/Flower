namespace Flower.Audio
{
    // A sink RoutedAudioSink can switch away from and back to.
    public interface ISwitchableAudioSink : IAudioSink
    {
        // Drops whatever was taken from the ring and not played, so a sink
        // switched back to after a while does not first play audio from when
        // it was left. Only called on a sink that is not playing.
        void DiscardBuffered();
    }
}
