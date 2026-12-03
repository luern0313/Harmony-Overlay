using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Harmony.Runtime;

// A resident interpreter owns one request at a time. Never queue obsolete audio.
internal sealed class LocalPcmWorker<T> : IDisposable where T : class
{
    private const int HeaderBytes = 20;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _token;
    private readonly ProcessStartInfo _options;
    private readonly Func<string, T?> _decode;
    private readonly Func<string, T?>? _decodeTail;
    private readonly string _protocol;
    private readonly TimeSpan _requestTimeout;
    private readonly Action<string>? _diagnostic;
    private readonly ArrayPool<byte> _packetPool;
    private Process? _process;
    private string? _configurationError;
    private long _retryAt;
    private int _consecutiveFailures;
    private bool _booting, _ready, _busy, _disposed;

    public LocalPcmWorker(string python, string script, string protocol, TimeSpan requestTimeout,
        Func<string, T?> decode, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment = null,
        Func<string, T?>? decodeTail = null, Action<string>? diagnostic = null, ArrayPool<byte>? packetPool = null)
    {
        _token = _stop.Token;
        _protocol = protocol;
        _requestTimeout = requestTimeout;
        _decode = decode;
        _decodeTail = decodeTail;
        _diagnostic = diagnostic;
        _packetPool = packetPool ?? ArrayPool<byte>.Shared;
        _options = new ProcessStartInfo(python)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(script)!
        };
        _options.ArgumentList.Add("-u");
        _options.ArgumentList.Add(script);
        foreach (string arg in arguments) _options.ArgumentList.Add(arg);
        _options.Environment["PYTHONUTF8"] = "1";
        if (environment is not null)
            foreach (var (name, value) in environment) _options.Environment[name] = value;
        lock (_gate) StartBootLocked();
    }

    public bool IsReady
    {
        get { lock (_gate) return ReadyProcessLocked() is not null; }
    }

    internal string? ConfigurationError
    {
        get { lock (_gate) return _configurationError; }
    }

    public Task<T?>? TryStart(PcmWindow samples, int rate, int epoch, long cursor, TaskCompletionSource<T?>? early = null)
    {
        if ((_decodeTail is null) != (early is null)) throw new ArgumentException("Worker and request disagree on the response format.");
        lock (_gate)
        {
            if (_busy || ReadyProcessLocked() is not { } process) return null;
            int packetLength = checked(HeaderBytes + samples.Length * sizeof(float));
            byte[] packet = _packetPool.Rent(packetLength);
            try
            {
                BinaryPrimitives.WriteInt32LittleEndian(packet, rate);
                BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(4), samples.Length);
                BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(8), epoch);
                BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(12), cursor);
                var first = MemoryMarshal.AsBytes(samples.First);
                first.CopyTo(packet.AsSpan(HeaderBytes));
                MemoryMarshal.AsBytes(samples.Second).CopyTo(packet.AsSpan(HeaderBytes + first.Length));
                _busy = true;
                return Task.Run(() => RequestAsync(process, packet, packetLength, early));
            }
            catch
            {
                _busy = false;
                _packetPool.Return(packet);
                throw;
            }
        }
    }

    private Process? ReadyProcessLocked()
    {
        if (_disposed || _booting || _configurationError is not null) return null;
        if (_ready && _process is { } process)
        {
            // An in-flight read owns its process until its tasks have been resolved.
            if (_busy || !process.HasExited) return process;
            ScheduleRetryLocked($"process exited while idle (exit code {process.ExitCode})");
        }
        if (!_busy && Stopwatch.GetTimestamp() >= _retryAt) StartBootLocked();
        return null;
    }

    private void StartBootLocked()
    {
        _booting = true;
        _ = Task.Run(BootAsync);
    }

    private async Task BootAsync()
    {
        try
        {
            Process process;
            lock (_gate)
            {
                if (_disposed) return;
                _process = process = Process.Start(_options) ?? throw new IOException("Model worker did not start.");
                Report($"started (pid {process.Id})");
                process.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data is { } line && line.StartsWith("Rhythm ", StringComparison.Ordinal))
                        Report(line);
                }; // Drain third-party output, keeping our rhythm diagnostics.
                process.BeginErrorReadLine();
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_token);
            timeout.CancelAfter(TimeSpan.FromSeconds(75));
            string? line = await process.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            if (line is null) throw new IOException("Unexpected model handshake.");
            using var response = JsonDocument.Parse(line);
            var answer = response.RootElement;
            lock (_gate)
            {
                if (_disposed) return;
                if (answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("ConfigurationError", out var error) &&
                    error.ValueKind == JsonValueKind.String && error.GetString() is { Length: > 0 } message)
                {
                    _configurationError = message;
                    StopProcessLocked();
                    Report($"configuration rejected: {message}");
                    return;
                }
                if (answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("StartupError", out var transient) &&
                    transient.ValueKind == JsonValueKind.String)
                    throw new IOException(transient.GetString());
                if (answer.ValueKind != JsonValueKind.String || answer.GetString() != _protocol)
                    throw new IOException("Unexpected model handshake.");
                _ready = true;
                Report($"ready (pid {process.Id})");
            }
        }
        catch (Exception error)
        {
            lock (_gate)
                if (!_disposed)
                    ScheduleRetryLocked(error is OperationCanceledException ? "startup timed out" : $"startup failed: {error.Message}");
        }
        finally
        {
            lock (_gate) _booting = false;
        }
    }

    private async Task<T?> RequestAsync(Process process, byte[] packet, int packetLength,
        TaskCompletionSource<T?>? early)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_token);
            timeout.CancelAfter(_requestTimeout);
            await process.StandardInput.BaseStream.WriteAsync(packet.AsMemory(0, packetLength), timeout.Token).ConfigureAwait(false);
            await process.StandardInput.BaseStream.FlushAsync(timeout.Token).ConfigureAwait(false);
            string? line = await process.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            if (line is null) throw new EndOfStreamException("Model worker exited.");
            var reading = _decode(line);
            if (early is not null)
            {
                early.TrySetResult(reading);
                line = await process.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false);
                if (line is null) throw new EndOfStreamException("Model worker exited before its second response.");
                reading = _decodeTail!(line);
            }
            lock (_gate) _consecutiveFailures = 0;
            return reading;
        }
        catch (Exception error)
        {
            lock (_gate)
                if (!_disposed)
                    ScheduleRetryLocked(error is OperationCanceledException
                        ? $"request timed out after {_requestTimeout.TotalSeconds:g}s" : $"request failed: {error.Message}");
            return null;
        }
        finally
        {
            early?.TrySetResult(null);
            _packetPool.Return(packet);
            lock (_gate) _busy = false;
        }
    }

    private void ScheduleRetryLocked(string reason)
    {
        StopProcessLocked();
        _consecutiveFailures = Math.Min(_consecutiveFailures + 1, 6);
        int delay = Math.Min(30, 1 << (_consecutiveFailures - 1));
        _retryAt = Stopwatch.GetTimestamp() + delay * Stopwatch.Frequency;
        Report($"{reason}; retry in {delay}s");
    }

    private void StopProcessLocked()
    {
        _ready = false;
        if (_process is not { } process) return;
        _process = null;
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        process.Dispose();
    }

    private void Report(string message)
    {
        string line = $"{_protocol}: {message}";
        Trace.WriteLine(line);
        _diagnostic?.Invoke(line);
    }

    public void Dispose()
    {
        lock (_gate) { if (_disposed) return; _disposed = true; }
        _stop.Cancel();
        lock (_gate) StopProcessLocked();
        _stop.Dispose();
    }
}

internal static class ModelWorkerLog
{
    private static readonly object Gate = new();

    public static void Write(string message)
    {
        lock (Gate)
        {
            try
            {
                string data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrEmpty(data)) return;
                string directory = Path.Combine(data, "HarmonyOverlay");
                Directory.CreateDirectory(directory);
                string log = Path.Combine(directory, "model-worker.log");
                if (new FileInfo(log) is { Exists: true, Length: >= 64 * 1024 })
                    File.Move(log, Path.Combine(directory, "model-worker.previous.log"), overwrite: true);
                File.AppendAllText(log, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Trace.WriteLine($"Model diagnostics unavailable: {error.Message}");
            }
        }
    }
}
