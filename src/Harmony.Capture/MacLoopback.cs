using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Harmony.Core;

namespace Harmony.Capture;

[SupportedOSPlatform("macos15.0")]
internal sealed class MacLoopback : IAudioSource
{
    public string Name => "macOS 系统播放音频";

    public async Task RunAsync(Action<AudioBlock> receive, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool first = true;
        var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        Native.OnSamples callback = (samples, count, rate, discontinuity) =>
        {
            if (count <= 0 || rate <= 0 || cancellationToken.IsCancellationRequested) return;
            try
            {
                var copy = new float[count];
                Marshal.Copy(samples, copy, 0, count);
                receive(new(copy, rate, Stopwatch.GetTimestamp(), first || discontinuity != 0));
                first = false;
            }
            catch (Exception error) { failed.TrySetResult(error); }
        };
        int status;
        nint handle;
        try { status = Native.Start(callback, out handle); }
        catch (DllNotFoundException error)
        {
            throw new InvalidOperationException("缺少 Mac 音频桥接库，请使用打包后的 .app。", error);
        }
        if (status != 0 || handle == 0)
            throw new InvalidOperationException($"无法启动 Mac 系统音频采集（{status}）。请检查「屏幕与系统音频录制」权限后重试。");
        try
        {
            if (await Task.WhenAny(failed.Task, Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken)) == failed.Task)
                throw await failed.Task;
        }
        finally
        {
            Native.Stop(handle);
            GC.KeepAlive(callback);
        }
    }

    private static class Native
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void OnSamples(nint samples, int count, int rate, int discontinuity);

        [DllImport("libHarmonyAudio.dylib", EntryPoint = "harmony_audio_start", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Start(OnSamples onSamples, out nint handle);

        [DllImport("libHarmonyAudio.dylib", EntryPoint = "harmony_audio_stop", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Stop(nint handle);
    }
}
