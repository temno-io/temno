using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Temno.Media.Audio;
using Temno.Media.Playback;

namespace Temno.App.Audio;

/// <summary>The device clock drives timeline playback. Silent and native video use the monotonic clock.</summary>
internal sealed class TimelineAudioPlayback : ITimeSource, IDisposable
{
    // A new shared stream can discard its first packet while the endpoint starts.
    // Only silence is queued in those periods. The timeline stays on its requested frame.
    private const int LeadMilliseconds = 60;
    private const int BufferMilliseconds = 480;
    private readonly Stopwatch _wall = Stopwatch.StartNew();
    private double _offset, _last, _lastAdvance;
    private WasapiOut? _output;
    private PreviewAudioStream? _stream;
    private Task _stopping = Task.CompletedTask;

    public double? StartSeconds { get; private set; }
    public long MissingFrames => _stream?.MissingFrames ?? 0;
    public bool IsReady => _output is not null;
    public event Action<string>? DeviceError;

    public double ElapsedSeconds
    {
        get
        {
            var now = _wall.Elapsed.TotalSeconds;
            if (_output is { } output)
            {
                try
                {
                    var elapsed = output.GetPosition() / (double)output.OutputWaveFormat.AverageBytesPerSecond;
                    if (elapsed > _last)
                    {
                        _last = elapsed;
                        _lastAdvance = now;
                    }
                    // End of stream and a disconnected device must never strand the playhead.
                    if (output.PlaybackState == PlaybackState.Playing && now - _lastAdvance < .25)
                        return _offset + _last;
                }
                catch (Exception ex) when (ex is COMException or InvalidOperationException)
                {
                    DeviceError?.Invoke(ex.Message);
                }
                Detach(now);
            }
            return _offset + now;
        }
    }

    public async Task PlayAsync(PreviewAudioStream stream, bool scrub, Task pictureReady, CancellationToken token)
    {
        Clear();
        await _stopping.WaitAsync(token).ConfigureAwait(true);
        var (device, period) = await Task.Run(() =>
        {
            using var enumerator = new MMDeviceEnumerator();
            using var endpoint = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
            using var client = endpoint.AudioClient;
            var quantum = TimeSpan.FromTicks(client.DefaultDevicePeriod);
            var result = new WasapiOut(endpoint, AudioClientShareMode.Shared, useEventSync: true, latency: BufferMilliseconds);
            try
            {
                result.Init(new Provider(stream, scrub));
                return (result, quantum);
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }, token).ConfigureAwait(true);
        // Open the endpoint while the video decoder seeks, but never advance
        // its clock or supply a sample for a cancelled start.
        try
        {
            await pictureReady.WaitAsync(token).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
        }
        catch
        {
            device.Dispose();
            throw;
        }

        _stream = stream;
        _last = 0;
        _lastAdvance = _wall.Elapsed.TotalSeconds;
        _offset += _lastAdvance;
        _output = device;
        device.PlaybackStopped += OnStopped;
        try
        {
            device.Play();
            if (scrub) return;
            // Allow a shared-engine mix period and an endpoint period after the silent lead-in.
            // Keep the device origin even if a busy dispatcher resumes after that packet.
            var leadSeconds = LeadMilliseconds / 1000d + 2 * period.TotalSeconds;
            StartSeconds = _offset + leadSeconds;
            while (true)
            {
                var elapsed = ElapsedSeconds - _offset;
                if (_output != device) throw new InvalidOperationException("The audio output stopped during startup.");
                if (elapsed >= leadSeconds) break;
                await Task.Delay(2, token).ConfigureAwait(true);
                token.ThrowIfCancellationRequested();
            }
        }
        catch
        {
            if (_output == device) Clear();
            throw;
        }
    }

    private void OnStopped(object? sender, StoppedEventArgs args)
    {
        if (args.Exception is not null && ReferenceEquals(sender, _output))
            DeviceError?.Invoke(args.Exception.Message);
    }

    private void Detach(double now)
    {
        if (_output is not { } output) return;
        _output = null;
        StartSeconds = null;
        _offset += _last - now;
        output.PlaybackStopped -= OnStopped;
        _stopping = Task.Run(() =>
        {
            try { output.Dispose(); }
            catch (Exception ex) { Debug.WriteLine(ex); }
        });
    }

    public void Clear()
    {
        Detach(_wall.Elapsed.TotalSeconds);
        _stream = null;
    }

    public void Dispose() => Clear();

    private sealed class Provider(PreviewAudioStream stream, bool scrub) : IWaveProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(
            PreviewAudioBuffer.SampleRate, PreviewAudioBuffer.Channels);

        private const int SamplesPerMs = PreviewAudioBuffer.SampleRate * PreviewAudioBuffer.Channels / 1000;
        private int _lead = scrub ? 0 : LeadMilliseconds * SamplesPerMs;
        // WasapiOut may stop on a zero-length read while audio is still queued in shared mode.
        private int _tail = BufferMilliseconds * SamplesPerMs;

        public int Read(byte[] buffer, int offset, int count)
        {
            var samples = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(offset, count));
            var silence = Math.Min(samples.Length, _lead);
            samples[..silence].Clear();
            _lead -= silence;
            var written = silence + stream.Read(samples[silence..]);
            var padding = Math.Min(samples.Length - written, _tail);
            samples.Slice(written, padding).Clear();
            _tail -= padding;
            return (written + padding) * sizeof(float);
        }
    }
}
