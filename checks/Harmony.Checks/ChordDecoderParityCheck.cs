using System.Text.Json;
using System.Text.Json.Nodes;
using Harmony.Core;
using Harmony.Runtime;

internal static class ChordDecoderParityCheck
{
    private sealed record ReplayMismatch(string Track, double Window, double Time, string Expected, string Replayed);
    private sealed record Reply(double Consumed, ChordEvidence? Evidence);

    private static Reply ParseReply(JsonElement packet)
    {
        var reading = LocalChordModel.DecodeReply(packet.GetRawText());
        ChordEvidence? evidence = packet.GetProperty("Sequence").ValueKind != JsonValueKind.Null && reading.Chord is { } value
            ? value with { Sequence = packet.GetProperty("Sequence").GetInt64() } : null;
        return new Reply(packet.GetProperty("Consumed").GetDouble(), evidence);
    }

    private static Chord? Displayed(JsonElement frame)
    {
        int root = frame.GetProperty("Root").GetInt32();
        if (root < 0) return null;
        string label = frame.GetProperty("Label").GetString()!;
        foreach (var quality in Enum.GetValues<ChordQuality>())
        {
            var chord = new Chord(root, quality);
            if (chord.Label == label) return chord;
        }
        throw new InvalidDataException($"Trace label cannot be read as the application's own chord: {label}");
    }

    public static void Run(string[] args)
    {
        if (args.Length is < 3 or > 5)
            throw new ArgumentException("Supply manifest, reply trace, parity report and optional projection [additional replies].");
        using var manifest = JsonDocument.Parse(File.ReadAllText(args[0]));
        using var trace = JsonDocument.Parse(File.ReadAllText(args[1]));
        using var additions = args.Length == 5 ? JsonDocument.Parse(File.ReadAllText(args[4])) : null;
        var root = manifest.RootElement;
        if (args.Length > 3 && (root.GetProperty("role").GetString() != "development" ||
            root.GetProperty("version").GetString() is not ("harmony-suite-v1" or "harmony-modulation-v2")))
            throw new ArgumentException("The parity check must use the source chord development set.");
        var known = root.GetProperty("tracks").EnumerateArray().ToDictionary(t => t.GetProperty("id").GetString()!);
        var records = trace.RootElement.EnumerateArray().ToDictionary(t => t.GetProperty("Id").GetString()!);
        if (!known.Keys.ToHashSet().SetEquals(records.Keys)) throw new InvalidDataException("Incomplete chord rank capture.");
        var extras = additions?.RootElement.EnumerateArray().ToDictionary(t => t.GetProperty("Id").GetString()!);
        if (extras is not null && !known.Keys.ToHashSet().SetEquals(extras.Keys))
            throw new InvalidDataException("The additional requests must cover the same recordings exactly.");
        var mismatch = new List<ReplayMismatch>();
        var replacements = new List<(string Id, int Region, int Frame, Chord? Chord)>();
        int scored = 0, modeled = 0, missing = 0, warm = 0;
        foreach (var (id, item) in known)
        {
            var record = records[id];
            string sha = item.TryGetProperty("nativeSha256", out var native) ? native.GetString()! : item.GetProperty("audioSha256").GetString()!;
            if (record.GetProperty("AudioSha256").GetString() != sha) throw new InvalidDataException($"Input changed: {id}");
            var actual = record.GetProperty("Regions").EnumerateArray().ToArray();
            var frozen = item.GetProperty("windows").EnumerateArray().ToArray();
            var extraRegions = extras?[id].GetProperty("Regions").EnumerateArray().ToArray();
            if (actual.Length != frozen.Length || (extraRegions is not null && extraRegions.Length != frozen.Length))
                throw new InvalidDataException("Region count changed.");
            for (int ordinal = 0; ordinal < actual.Length; ordinal++)
            {
                var region = actual[ordinal];
                var window = frozen[ordinal];
                double start = region.GetProperty("Start").GetDouble(), end = region.GetProperty("End").GetDouble();
                if (start != window.GetProperty("start").GetDouble() || end != window.GetProperty("end").GetDouble() ||
                    region.GetProperty("Preroll").GetDouble() != (window.TryGetProperty("preroll", out var pre) ? pre.GetDouble() : 6))
                    throw new InvalidDataException("Region boundaries changed.");
                var replies = region.GetProperty("ChordTimings").EnumerateArray().Select(ParseReply).ToArray();
                if (replies.Length == 0 || replies.Zip(replies.Skip(1)).Any(p => p.First.Consumed > p.Second.Consumed))
                    throw new InvalidDataException("Expected ordered consumed rank packets.");
                var projectedReplies = replies;
                if (extraRegions is not null)
                {
                    var extra = extraRegions[ordinal];
                    if (extra.GetProperty("Start").GetDouble() != start || extra.GetProperty("End").GetDouble() != end)
                        throw new InvalidDataException("Additional reply window changed.");
                    var added = extra.TryGetProperty("Extra", out var inserted)
                        ? inserted.EnumerateArray().Select(ParseReply).ToArray() : [];
                    if (added.Any(x => x.Evidence is null || !double.IsFinite(x.Consumed) || x.Consumed < start + 2 || x.Consumed >= end))
                        throw new InvalidDataException("Additional packets must be meaningful and inside the scored window.");
                    if (extra.TryGetProperty("Replace", out var counterfactual))
                    {
                        if (added.Length != 0)
                            throw new InvalidDataException("Do not mix additional requests with alternate answers.");
                        var replacementsBySequence = counterfactual.EnumerateArray().Select(ParseReply).ToDictionary(
                            x => x.Evidence?.Sequence ?? throw new InvalidDataException("An alternate answer lacks chord evidence."));
                        projectedReplies = replies.Select(x =>
                        {
                            if (x.Evidence is not { } current || !replacementsBySequence.Remove(current.Sequence, out var replacement))
                                return x;
                            if (x.Consumed != replacement.Consumed)
                                throw new InvalidDataException("An alternate answer cannot move its original reply time.");
                            return replacement;
                        }).ToArray();
                        if (replacementsBySequence.Count != 0)
                            throw new InvalidDataException("An alternate answer must replace an actual logged sequence.");
                    }
                    else projectedReplies = replies.Concat(added).OrderBy(x => x.Consumed).ToArray();
                    var sequenceIds = projectedReplies.Where(x => x.Evidence.HasValue).Select(x => x.Evidence!.Value.Sequence).ToArray();
                    if (sequenceIds.Distinct().Count() != sequenceIds.Length ||
                        projectedReplies.Zip(projectedReplies.Skip(1)).Any(pair => pair.First.Consumed == pair.Second.Consumed))
                        throw new InvalidDataException("Each experiment packet needs its own clock and sequence.");
                }

                var decoder = new ModelChordStability();
                var projectionDecoder = args.Length >= 4 ? new ModelChordStability(protectUncertainRoots: args.Length == 4) : null;
                Chord? previous = null, previousProjected = null;
                int cursor = -1, projectionCursor = -1;
                var frames = region.GetProperty("Frames").EnumerateArray().ToArray();
                var times = frames.Select(f => f.GetProperty("Time").GetDouble()).ToArray();
                if (frames.Length < (end - start) * 10 || times.Any(t => !double.IsFinite(t)) || times.Zip(times.Skip(1)).Any(p => p.First >= p.Second))
                    throw new InvalidDataException("Displayed frames are missing or unordered.");
                for (int index = 0; index < frames.Length; index++)
                {
                    var frame = frames[index];
                    double t = frame.GetProperty("Time").GetDouble();
                    if (t < start || t >= end) continue;
                    while (cursor + 1 < replies.Length && replies[cursor + 1].Consumed <= t) cursor++;
                    while (projectionCursor + 1 < projectedReplies.Length && projectedReplies[projectionCursor + 1].Consumed <= t)
                        projectionCursor++;
                    Chord? shown = Displayed(frame);
                    bool hasModel = frame.GetProperty("Modeled").GetBoolean();
                    var prediction = cursor >= 0 ? replies[cursor].Evidence : null;
                    Chord? next = shown;
                    Chord? projected = shown;
                    if (hasModel && prediction.HasValue)
                    {
                        next = decoder.Choose(prediction.Value, previous);
                    }
                    else decoder.Reset();
                    var projectionEvidence = projectionCursor >= 0 ? projectedReplies[projectionCursor].Evidence : null;
                    if (projectionDecoder is not null && hasModel && projectionEvidence.HasValue)
                        projected = projectionDecoder.Choose(projectionEvidence.Value, previousProjected);
                    else projectionDecoder?.Reset();
                    if (t < start + 2)
                    {
                        // The original replay scored from sound already heard
                        // during pre-roll. Seed with displayed past values only.
                        warm++;
                        previous = shown;
                        previousProjected = shown;
                        continue;
                    }
                    scored++;
                    if (hasModel) modeled++;
                    if (hasModel && prediction is null) missing++;
                    if (next != shown)
                        mismatch.Add(new(id, start, t, shown?.Label ?? "N", next?.Label ?? "N"));
                    previous = next;
                    previousProjected = projected;
                    if (projectionDecoder is not null && projected != shown) replacements.Add((id, ordinal, index, projected));
                }
            }
        }
        var result = new { ExactOnScoredFrames = missing == 0 && mismatch.Count == 0, ScoredFrames = scored, ModeledFrames = modeled,
            SeedFrames = warm, MissingModeledReply = missing, Mismatches = mismatch.Count, Examples = mismatch.Take(20).ToArray(),
            ChangedProjectionFrames = replacements.Count };
        File.WriteAllText(args[2], JsonSerializer.Serialize(result));
        Console.WriteLine(JsonSerializer.Serialize(result));
        if (args.Length >= 4)
        {
            if (!result.ExactOnScoredFrames) throw new InvalidDataException("No projection without full replay parity.");
            var projection = JsonNode.Parse(File.ReadAllText(args[1]))!.AsArray();
            var index = projection.ToDictionary(row => row!["Id"]!.GetValue<string>(), row => row!);
            foreach (var item in replacements)
            {
                var frame = index[item.Id]["Regions"]![item.Region]!["Frames"]![item.Frame]!.AsObject();
                frame["Root"] = item.Chord?.Root ?? -1;
                frame["Label"] = item.Chord?.Label ?? "N";
                frame.Remove("ChordTimingSequence");
            }
            File.WriteAllText(args[3], projection.ToJsonString());
        }
    }
}
