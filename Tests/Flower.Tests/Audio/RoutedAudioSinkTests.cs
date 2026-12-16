using System;
using System.Collections.Generic;

using Flower.Audio;
using Flower.Tests.TestSupport;

using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace Flower.Tests.Audio
{
    // RoutedAudioSink keeps playback on miniaudio and moves it to the
    // renderer while the app is routed to AirPlay. What the rest of the app
    // must see is one sink: a switch is not a pause, and a receiver dropping
    // out is an output lost, like headphones pulled.
    public class RoutedAudioSinkTests
    {
        private readonly FakeSwitchableSink _local = new() { Format = PcmFormat.Default with { SampleRate = 44100 } };
        private readonly FakeSwitchableSink _external = new();
        private readonly FakeExternalAudioRoute _route = new();
        private readonly List<string> _events = [];
        private readonly RoutedAudioSink _sink;
        private PcmFormat? _externalMadeAt;

        public RoutedAudioSinkTests()
        {
            _sink = new RoutedAudioSink(
                _local,
                _route,
                format =>
                {
                    _externalMadeAt = format;
                    return _external;
                },
                NullLogger<RoutedAudioSink>.Instance,
                post: action => action());

            _sink.Playing += (_, _) => _events.Add("Playing");
            _sink.Paused += (_, _) => _events.Add("Paused");
            _sink.Stopped += (_, _) => _events.Add("Stopped");
            _sink.OutputDeviceLost += (_, _) => _events.Add("OutputDeviceLost");
        }

        private void StartPlaying()
        {
            _sink.Start(new GaplessRingBuffer(4096));
            _sink.Resume();
            _events.Clear();
        }

        [Fact]
        public void The_external_sink_renders_at_the_rate_the_local_device_settled()
        {
            _sink.Volume = 40;

            _sink.Start(new GaplessRingBuffer(4096));

            Assert.Equal(44100u, _externalMadeAt?.SampleRate);
            Assert.True(_external.Started);
            Assert.Equal(40, _external.Volume);
        }

        [Fact]
        public void Picking_AirPlay_while_playing_carries_on_there_without_a_pause()
        {
            StartPlaying();
            _local.BufferedFrames = 100;
            _external.BufferedFrames = 70000;

            _route.MoveTo(external: true, byUser: true);

            Assert.False(_local.IsPlaying);
            Assert.Equal(1, _local.DiscardCount);
            Assert.True(_external.IsPlaying);
            Assert.True(_sink.IsPlaying);
            Assert.Equal(70000, _sink.BufferedFrames);
            Assert.Empty(_events);
        }

        [Fact]
        public void Picking_the_Mac_again_carries_on_locally()
        {
            StartPlaying();
            _route.MoveTo(external: true, byUser: true);

            _route.MoveTo(external: false, byUser: true);

            Assert.True(_local.IsPlaying);
            Assert.False(_external.IsPlaying);
            Assert.Equal(1, _external.DiscardCount);
            Assert.Empty(_events);
        }

        [Fact]
        public void A_receiver_dropping_out_is_an_output_lost_and_the_Mac_stays_quiet()
        {
            StartPlaying();
            _route.MoveTo(external: true, byUser: true);

            _route.MoveTo(external: false, byUser: false);

            Assert.False(_local.IsPlaying);
            Assert.True(_sink.IsPlaying);
            Assert.Equal(["OutputDeviceLost"], _events);

            // What GaplessAudioManager does about it.
            _sink.Pause();

            Assert.False(_sink.IsPlaying);
            Assert.Equal(["OutputDeviceLost", "Paused"], _events);
        }

        [Fact]
        public void A_route_change_while_paused_plays_nothing_until_resumed_there()
        {
            _sink.Start(new GaplessRingBuffer(4096));

            _route.MoveTo(external: true, byUser: true);
            Assert.False(_external.IsPlaying);
            Assert.False(_local.IsPlaying);

            _sink.Resume();

            Assert.True(_external.IsPlaying);
            Assert.False(_local.IsPlaying);
            Assert.Equal(["Playing"], _events);
        }

        [Fact]
        public void A_local_device_lost_while_on_AirPlay_does_not_reach_the_player()
        {
            StartPlaying();
            _route.MoveTo(external: true, byUser: true);

            _local.RaiseOutputDeviceLost();

            Assert.Empty(_events);
        }
    }
}
