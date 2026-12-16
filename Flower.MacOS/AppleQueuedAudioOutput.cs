using System;
using System.Runtime.InteropServices;

using AudioToolbox;

using AVFoundation;

using CoreMedia;

using Flower.Audio;

using Foundation;

namespace Flower.MacOS;

// AVSampleBufferAudioRenderer under an AVSampleBufferRenderSynchronizer: the
// one audio API whose output follows the AirPlay route picked in Flower's
// route button, because the button routes the app's own AVFoundation output
// and not CoreAudio's default device (docs/AIRPLAY-BLUETOOTH-PLAN.md).
// QueuedOutputSink drives it.
internal sealed class AppleQueuedAudioOutput : IQueuedAudioOutput
{
    private readonly AVSampleBufferAudioRenderer _renderer = new();
    private readonly AVSampleBufferRenderSynchronizer _clock = new();
    private readonly CMAudioFormatDescription _format;
    private readonly int _sampleRate;
    private readonly NSObject _flushObserver;

    public AppleQueuedAudioOutput(uint sampleRate)
    {
        _sampleRate = (int)sampleRate;
        _format = CreatePackedS24Format(sampleRate);
        _clock.Add(_renderer);
        _flushObserver = AVSampleBufferAudioRenderer.Notifications.ObserveAudioRendererWasFlushedAutomatically(
            _renderer, (_, _) => FlushedAutomatically?.Invoke(this, EventArgs.Empty));
    }

    public event EventHandler? FlushedAutomatically;

    public bool IsReadyForMoreData => _renderer.ReadyForMoreMediaData;

    public long PlayedFrames => (long)(_clock.CurrentTime.Seconds * _sampleRate);

    public void Enqueue(ReadOnlySpan<byte> frames, int frameCount, long presentationFrame)
    {
        using var block = CMBlockBuffer.FromMemoryBlock(frames.ToArray(), 0, CMBlockBufferFlags.AssureMemoryNow, out var blockError);
        if (block == null)
            throw new InvalidOperationException($"CMBlockBuffer failed: {blockError}");

        using var sample = CMSampleBuffer.CreateReadyWithPacketDescriptions(
            block, _format, frameCount, new CMTime(presentationFrame, _sampleRate), null, out var sampleError);
        if (sample == null)
            throw new InvalidOperationException($"CMSampleBuffer failed: {sampleError}");

        _renderer.Enqueue(sample);
    }

    public void Play() => _clock.Rate = 1;

    public void Pause() => _clock.Rate = 0;

    public void Reset()
    {
        _clock.SetRate(0, CMTime.Zero);
        _renderer.Flush();
    }

    public void Dispose()
    {
        _flushObserver.Dispose();
        Reset();
        _renderer.Dispose();
        _clock.Dispose();
        _format.Dispose();
    }

    // Packed little-endian 24-bit stereo, as the bridge's output stage writes
    // it. The binding has no CMAudioFormatDescription factory, hence the call.
    internal static CMAudioFormatDescription CreatePackedS24Format(uint sampleRate)
    {
        var description = new AudioStreamBasicDescription
        {
            SampleRate = sampleRate,
            Format = AudioFormatType.LinearPCM,
            FormatFlags = AudioFormatFlags.IsSignedInteger | AudioFormatFlags.IsPacked,
            BytesPerPacket = 6,
            FramesPerPacket = 1,
            BytesPerFrame = 6,
            ChannelsPerFrame = 2,
            BitsPerChannel = 24,
        };

        var status = CMAudioFormatDescriptionCreate(IntPtr.Zero, ref description, 0, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, out var handle);
        if (status != 0 || handle == IntPtr.Zero)
            throw new InvalidOperationException($"CMAudioFormatDescriptionCreate failed: {status}");

        return ObjCRuntime.Runtime.GetINativeObject<CMAudioFormatDescription>(handle, owns: true)!;
    }

    [DllImport("/System/Library/Frameworks/CoreMedia.framework/CoreMedia")]
    private static extern int CMAudioFormatDescriptionCreate(
        IntPtr allocator, ref AudioStreamBasicDescription description, nuint layoutSize, IntPtr layout,
        nuint cookieSize, IntPtr cookie, IntPtr extensions, out IntPtr formatDescription);
}
