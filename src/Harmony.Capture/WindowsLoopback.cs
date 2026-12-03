using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.Versioning;
using Harmony.Core;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Harmony.Capture;

[SupportedOSPlatform("windows")]
internal sealed class WindowsLoopback : IAudioSource
{
    private static readonly Guid FloatSubformat = new("00000003-0000-0010-8000-00aa00389b71");
    public string Name => "Windows 默认播放设备";

    public async Task RunAsync(Action<AudioBlock> receive, CancellationToken cancellationToken)
    {
        using var devices = new MMDeviceEnumerator();
        while (!cancellationToken.IsCancellationRequested)
        {
            using var endpoint = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            await using var recorder = new WasapiRecorderBuilder().WithLoopbackCapture()
                .WithDevice(endpoint).WithBufferLength(50).Build();
            var stopped = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var format = recorder.WaveFormat;
            int rate = format.SampleRate, channels = format.Channels, stride = format.BlockAlign;
            int bytes = format.BitsPerSample / 8;
            bool isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat ||
                           format is WaveFormatExtensible ext && ext.SubFormat == FloatSubformat;
            if (!(isFloat ? bytes == 4 : bytes is 2 or 3 or 4) || stride < channels * bytes)
                throw new InvalidOperationException($"不支持的输出音频格式：{format}");
            bool first = true;
            ulong previousQpc = 0, nextDeviceFrame = 0;
            int previousCount = 0;
            recorder.DataAvailable += (buffer, flags, deviceFrame, qpc) =>
            {
                int count = buffer.Length / stride;
                if (count == 0 || cancellationToken.IsCancellationRequested) return;
                var mono = new float[count];
                for (int i = 0, offset = 0; i < count; i++, offset += stride)
                {
                    float left = ReadSample(buffer.Slice(offset, bytes), isFloat);
                    mono[i] = channels < 2 ? left : (left + ReadSample(buffer.Slice(offset + bytes, bytes), isFloat)) * .5f;
                }
                bool gap = first || ((uint)flags & 1u) != 0; // AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY
                long now = Stopwatch.GetTimestamp();
                long? audioEnd = null;
                int? missing = null;
                ulong packetQpc = qpc > 0 && ((uint)flags & 4u) == 0 ? (ulong)qpc : 0;
                ulong position = (ulong)deviceFrame;
                if (packetQpc != 0)
                {
                    // WASAPI timestamps the first sample in 100 ns QPC units.
                    long end = (long)(packetQpc * (Stopwatch.Frequency / 10_000_000d) +
                                      count * (Stopwatch.Frequency / (double)rate));
                    double age = Stopwatch.GetElapsedTime(end, now).TotalSeconds;
                    // The capture callback already owns every sample in this packet.
                    if (age is >= -.10 and <= .75) audioEnd = Math.Min(end, now);
                    if (!first && gap && audioEnd.HasValue && previousQpc != 0 && packetQpc >= previousQpc && position >= nextDeviceFrame)
                    {
                        ulong skippedFrames = position - nextDeviceFrame;
                        double fromQpc = (packetQpc - previousQpc) * (rate / 10_000_000d) - previousCount;
                        // A discontinuity can invalidate the reported frame position. Verify it against the packet clock.
                        if (skippedFrames <= int.MaxValue && Math.Abs(skippedFrames - fromQpc) <= rate / 1000d)
                            missing = (int)skippedFrames;
                    }
                }
                first = false;
                previousQpc = audioEnd.HasValue ? packetQpc : 0;
                nextDeviceFrame = position + (ulong)count;
                previousCount = count;
                receive(new(mono, rate, now, gap, audioEnd, missing));
            };
            recorder.RecordingStopped += (_, args) => stopped.TrySetResult(args.Exception);
            recorder.StartRecording();
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    Task elapsed = Task.Delay(650, cancellationToken);
                    if (await Task.WhenAny(stopped.Task, elapsed) == stopped.Task)
                    {
                        using var current = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                        if (current.ID != endpoint.ID) break;
                        if (await stopped.Task is { } error) throw error;
                        if (!cancellationToken.IsCancellationRequested)
                            throw new InvalidOperationException("Windows 播放设备停止了音频采集。");
                        break;
                    }
                    await elapsed;
                    using var next = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                    if (next.ID != endpoint.ID) break;
                }
            }
            finally
            {
                recorder.StopRecording();
            }
        }
    }

    private static float ReadSample(ReadOnlySpan<byte> sample, bool isFloat)
    {
        if (isFloat) return BinaryPrimitives.ReadSingleLittleEndian(sample);
        return sample.Length switch
        {
            2 => BinaryPrimitives.ReadInt16LittleEndian(sample) / 32768f,
            3 => ((sample[0] << 8) | (sample[1] << 16) | (sample[2] << 24)) / 2147483648f,
            4 => BinaryPrimitives.ReadInt32LittleEndian(sample) / 2147483648f,
            _ => 0
        };
    }
}
