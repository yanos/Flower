using System;
using System.Linq;

using Flower.Audio;
using Flower.Tests.TestSupport;

using Xunit;

namespace Flower.Tests.Audio
{
    // QueuedOutputPump feeds AVSampleBufferAudioRenderer on an AirPlay route.
    // The output stage runs before the queue, so every control lags by what is
    // queued, and an AirPlay route takes minutes if offered: the pump's job is
    // to keep that short, and to keep what is queued in step with the clock
    // across seeks, route changes and running dry.
    public class QueuedOutputPumpTests
    {
        private const uint Rate = 48000;
        private const long Lookahead = 72000;
        private const long StartAfter = 9600;

        private readonly FakeBridgeRenderer _bridge = new();
        private readonly FakeQueuedAudioOutput _output = new();
        private readonly QueuedOutputPump _pump;

        public QueuedOutputPumpTests() =>
            _pump = new QueuedOutputPump(_bridge, _output, Rate, TimeSpan.FromSeconds(1.5), TimeSpan.FromMilliseconds(200));

        private long QueuedInOutput => _output.Queued.Sum(b => (long)b.Count);

        [Fact]
        public void Queues_no_more_than_the_lookahead_however_much_the_output_would_take()
        {
            _bridge.AvailableFrames = 10 * (int)Rate;
            _pump.Play();

            _pump.Tick();

            Assert.InRange(QueuedInOutput, Lookahead, Lookahead + 1024);
            Assert.Equal(QueuedInOutput, _pump.QueuedFrames);
        }

        [Fact]
        public void Tops_up_as_the_clock_plays_what_is_queued()
        {
            _bridge.AvailableFrames = 10 * (int)Rate;
            _pump.Play();
            _pump.Tick();
            var first = QueuedInOutput;

            _output.PlayedFrames = 48000;
            _pump.Tick();

            Assert.InRange(QueuedInOutput - first, 48000 - 1024, 48000 + 1024);
            Assert.Equal(QueuedInOutput - 48000, _pump.QueuedFrames);
        }

        [Fact]
        public void Starts_the_clock_once_enough_is_queued()
        {
            _bridge.AvailableFrames = (int)StartAfter / 2;
            _pump.Play();
            _bridge.IsPrimed = false;
            _pump.Tick();
            Assert.False(_output.ClockRunning);

            _bridge.IsPrimed = true;
            _bridge.AvailableFrames = (int)StartAfter;
            _pump.Tick();

            Assert.True(_output.ClockRunning);
        }

        [Fact]
        public void Starts_the_clock_on_the_end_of_a_queue_shorter_than_the_start()
        {
            _bridge.AvailableFrames = 2000;
            _pump.Play();

            _pump.Tick();

            Assert.True(_output.ClockRunning);
            Assert.Equal(2000, QueuedInOutput);
        }

        [Fact]
        public void Queues_nothing_from_a_bridge_still_priming()
        {
            _bridge.IsPrimed = false;
            _bridge.AvailableFrames = 4096;
            _pump.Play();

            _pump.Tick();

            Assert.Empty(_output.Queued);
            Assert.Equal(0, _bridge.RenderedFrames);
        }

        [Fact]
        public void A_seek_empties_the_output_and_starts_its_clock_again()
        {
            _bridge.AvailableFrames = 4 * (int)Rate;
            _pump.Play();
            _pump.Tick();
            _output.PlayedFrames = 30000;

            _bridge.RequestFlush();
            _pump.Tick();
            Assert.Empty(_output.Queued);
            Assert.Equal(0, _pump.QueuedFrames);

            _bridge.AvailableFrames = 20000;
            _pump.Tick();

            Assert.Equal(0, _output.Queued[0].Frame);
            Assert.True(_output.ClockRunning);
        }

        [Fact]
        public void A_route_change_refills_the_output_from_a_fresh_clock()
        {
            _bridge.AvailableFrames = 4 * (int)Rate;
            _pump.Play();
            _pump.Tick();
            _output.PlayedFrames = 30000;

            _output.FlushOnItsOwn();
            _pump.Tick();

            Assert.Equal(0, _output.Queued[0].Frame);
            Assert.InRange(QueuedInOutput, Lookahead, Lookahead + 1024);
        }

        [Fact]
        public void Audio_after_running_dry_starts_a_fresh_clock_rather_than_arriving_late()
        {
            _bridge.AvailableFrames = 20000;
            _pump.Play();
            _pump.Tick();
            _output.PlayedFrames = 25000;

            _bridge.AvailableFrames = 20000;
            _pump.Tick();

            Assert.Equal(0, _output.Queued[0].Frame);
            Assert.Equal(1, _output.ResetCount);
        }

        [Fact]
        public void A_pause_keeps_what_is_queued_and_a_resume_carries_on_from_it()
        {
            _bridge.AvailableFrames = 4 * (int)Rate;
            _pump.Play();
            _pump.Tick();
            _output.PlayedFrames = 10000;
            var queued = QueuedInOutput;

            _pump.Pause();
            Assert.False(_output.ClockRunning);
            Assert.False(_pump.Tick());

            _pump.Play();
            _pump.Tick();

            Assert.True(_output.ClockRunning);
            Assert.Equal(0, _output.ResetCount);
            Assert.Equal(queued + 10000, QueuedInOutput, tolerance: 1024);
        }
    }
}
