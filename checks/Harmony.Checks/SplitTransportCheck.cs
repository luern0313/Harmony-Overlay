using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Harmony.Runtime;

internal static class SplitTransportCheck
{
    private static readonly float[] Ring = [-.25f, .5f, .75f, 1f];
    private static PcmWindow WrappedWindow() => PcmWindow.FromRing(Ring, 2, Ring.Length);

    public static async Task RunAsync(string python)
    {
        string folder = Directory.CreateTempSubdirectory("harmony-split-check-").FullName;
        string script = Path.Combine(folder, "stub.py"), release = Path.Combine(folder, "release");
        string launches = Path.Combine(folder, "launches"), exitIdle = Path.Combine(folder, "exit-idle");
        string invalidScript = Path.Combine(folder, "invalid.py");
        try
        {
            File.WriteAllText(script, """
                import json, struct, sys, time
                from pathlib import Path
                def packet(i):
                    header = sys.stdin.buffer.read(20)
                    rate, frames, epoch, cursor = struct.unpack('<IIiq', header)
                    assert (rate, frames, epoch, cursor) == (8000, 4, 1, i)
                    assert sys.stdin.buffer.read(frames * 4) == struct.pack('<4f', .75, 1, -.25, .5)
                    print(json.dumps('chord-' + str(i)), flush=True)
                boots = Path('launches')
                run = int(boots.read_text()) + 1 if boots.exists() else 1
                boots.write_text(str(run))
                print(json.dumps('stub-split'), flush=True)
                if run == 1:
                    packet(1)
                    while not Path('release').exists():
                        time.sleep(.01)
                    print(json.dumps('rhythm'), flush=True)
                    packet(2)
                    raise SystemExit(17)  # Exit without the rhythm reply.
                if run == 2:
                    packet(3)
                    time.sleep(60)  # Request timeout, rather than EOF.
                if run == 3:
                    packet(4)
                    print(json.dumps('recovered'), flush=True)
                    while not Path('exit-idle').exists():
                        time.sleep(.01)
                    raise SystemExit(18)
                if run == 4:
                    packet(5)
                    print(json.dumps('recovered-again'), flush=True)
                    packet(6)
                    time.sleep(60)
                """);
            static string? Decode(string text) => JsonSerializer.Deserialize<string>(text);
            var timeout = TimeSpan.FromSeconds(8);
            var diagnostics = new ConcurrentQueue<string>();
            var pool = new TrackingPool();
            using var worker = new LocalPcmWorker<string>(Path.GetFullPath(python), script, "stub-split", TimeSpan.FromSeconds(2),
                Decode, [], decodeTail: Decode, diagnostic: diagnostics.Enqueue, packetPool: pool);
            async Task WaitFor(Func<bool> predicate)
            {
                var watch = Stopwatch.StartNew();
                while (!predicate() && watch.Elapsed < timeout) await Task.Delay(20);
                if (!predicate()) throw new Exception("Worker lifecycle timed out.");
            }
            async Task<string?> Submit(int cursor, string expectedEarly)
            {
                var part = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                var tail = worker.TryStart(WrappedWindow(), 8000, 1, cursor, part) ??
                    throw new Exception("Worker did not accept fresh audio.");
                if (await part.Task.WaitAsync(timeout) != expectedEarly) throw new Exception("Early result was lost.");
                string? result = await tail.WaitAsync(timeout);
                if (pool.Outstanding != 0) throw new Exception("A completed request did not release its PCM packet.");
                return result;
            }
            await WaitFor(() => worker.IsReady);
            var early = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var job = worker.TryStart(WrappedWindow(), 8000, 1, 1, early) ?? throw new Exception("Split worker not ready.");
            if (await early.Task.WaitAsync(timeout) != "chord-1" || job.IsCompleted ||
                worker.TryStart(WrappedWindow(), 8000, 1, 2, new()) is not null || pool.Rented != 1)
                throw new Exception("Only the first result should complete while the second is blocked.");
            File.WriteAllText(release, "");
            if (await job.WaitAsync(timeout) != "rhythm" || pool.Outstanding != 0)
                throw new Exception("Lost second response or its PCM packet.");
            if (await Submit(2, "chord-2") is not null || worker.IsReady)
                throw new Exception("Exit after the first response must settle the tail and back off.");
            await WaitFor(() => worker.IsReady);
            if (await Submit(3, "chord-3") is not null || worker.IsReady)
                throw new Exception("A hung tail must time out and back off.");
            await WaitFor(() => worker.IsReady);
            if (await Submit(4, "chord-4") != "recovered") throw new Exception("Transport did not recover from timeout.");
            File.WriteAllText(exitIdle, "");
            await WaitFor(() => !worker.IsReady);
            await WaitFor(() => worker.IsReady);
            if (await Submit(5, "chord-5") != "recovered-again" ||
                !diagnostics.Any(x => x.Contains("timed out after 2s; retry in 2s")) ||
                !diagnostics.Any(x => x.Contains("exited while idle (exit code 18); retry in 1s")))
                throw new Exception("Idle exit must recover, and a good request must reset the backoff.");
            var closing = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = worker.TryStart(WrappedWindow(), 8000, 1, 6, closing) ?? throw new Exception("Worker not ready to close.");
            if (await closing.Task.WaitAsync(timeout) != "chord-6" || pending.IsCompleted)
                throw new Exception("Expected a split tail in flight before disposal.");
            worker.Dispose();
            if (await pending.WaitAsync(timeout) is not null || pool.Rented != 6 || pool.Outstanding != 0)
                throw new Exception("Disposal must settle the request and release every accepted PCM packet.");
            File.WriteAllText(invalidScript, """
                import json
                print(json.dumps({'ConfigurationError': 'invalid combination'}), flush=True)
                raise SystemExit(1)
                """);
            var invalidReports = new ConcurrentQueue<string>();
            using var rejected = new LocalPcmWorker<string>(Path.GetFullPath(python), invalidScript, "stub-split",
                TimeSpan.FromSeconds(2), Decode, [], diagnostic: invalidReports.Enqueue, packetPool: pool);
            await WaitFor(() => rejected.ConfigurationError is not null);
            await Task.Delay(1100);
            if (rejected.IsReady || rejected.TryStart(WrappedWindow(), 8000, 1, 7) is not null || pool.Rented != 6)
                throw new Exception("A rejected configuration must not accept or allocate audio.");
            await Task.Delay(150);
            if (rejected.ConfigurationError != "invalid combination" ||
                invalidReports.Count(line => line.Contains("started (pid ")) != 1 ||
                !invalidReports.Any(line => line.Contains("configuration rejected: invalid combination")))
                throw new Exception("A locally rejected configuration must not retry and must surface the reason.");
            File.WriteAllText(invalidScript, """
                import json, sys
                from pathlib import Path
                marker = Path("startup-attempt")
                if not marker.exists():
                    marker.touch()
                    print(json.dumps({"StartupError": "temporary resource shortage"}), flush=True)
                    raise SystemExit(1)
                print(json.dumps("stub-split"), flush=True)
                sys.stdin.buffer.read(1)
                """);
            var transientReports = new ConcurrentQueue<string>();
            using var recovering = new LocalPcmWorker<string>(Path.GetFullPath(python), invalidScript, "stub-split",
                TimeSpan.FromSeconds(2), Decode, [], diagnostic: transientReports.Enqueue);
            await WaitFor(() => recovering.IsReady);
            if (recovering.ConfigurationError is not null || transientReports.Count(line => line.Contains("started (pid ")) != 2 ||
                !transientReports.Any(line => line.Contains("temporary resource shortage; retry in 1s")))
                throw new Exception("Temporary initialization failures must report their reason and recover.");
            Console.WriteLine("Worker transport | split PCM, timeouts, configuration rejection and transient startup recovery passed");
        }
        finally
        {
            File.Delete(release);
            File.Delete(launches);
            File.Delete(exitIdle);
            File.Delete(invalidScript);
            File.Delete(Path.Combine(folder, "startup-attempt"));
            File.Delete(script);
            Directory.Delete(folder);
        }
    }

    private sealed class TrackingPool : ArrayPool<byte>
    {
        private readonly ConcurrentDictionary<byte[], byte> _outstanding = new();
        private int _rented;
        public int Rented => Volatile.Read(ref _rented);
        public int Outstanding => _outstanding.Count;

        public override byte[] Rent(int minimumLength)
        {
            var packet = new byte[minimumLength + 32];
            Array.Fill(packet, (byte)255);
            if (!_outstanding.TryAdd(packet, 0)) throw new InvalidOperationException("Packet already rented.");
            Interlocked.Increment(ref _rented);
            return packet;
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            if (!_outstanding.TryRemove(array, out _)) throw new InvalidOperationException("PCM packet returned more than once.");
        }
    }
}
