using System.Text.Json;
using Harmony.Core;

internal static class KeyBaselineParityCheck
{
    private sealed class Identity : IKeyScoreProjection
    {
        public int Calls { get; private set; }
        public KeyAssessment Apply(IReadOnlyCollection<KeyEvidenceFrame> frames, KeyEvidenceProfile profile,
            KeyAssessment baseline, double[]? independent)
        {
            Calls++;
            return baseline;
        }
    }

    private readonly record struct View(MusicalKey? Confirmed, MusicalKey? Candidate, MusicalKey? Alternate, int? Estimate)
    {
        public int? Signature => Confirmed?.Signature ?? Estimate;
        public View(RollingKey key) : this(key.Confirmed, key.Candidate, key.Alternate, key.Signature) {}
    }

    internal static void RunControls()
    {
        var identity = new Identity();
        var stock = new RollingKey();
        var trial = new RollingKey { ScoreProjection = identity };
        double[] pitches = [1,.02,.4,.02,.76,.55,.01,.93,.01,.4,.01,.25];
        var cue = Enumerable.Range(0,24).Select(i => i*.001).ToArray();
        for (int i=0; i<250; i++)
        {
            var chord = new Chord(i%3==0 ? 7 : 0, ChordQuality.Major);
            ChordCandidate[]? model = i<160 ? [new(chord, .8)] : null;
            foreach (var key in new[]{stock,trial})
                key.Push(pitches, pitches, chord, independent: i>=200 ? cue : null,
                    modelEvidence: model is not null, modelChords: model);
            if (new View(stock)!=new View(trial)) throw new Exception("Identity affected key control");
        }
        if (identity.Calls==0) throw new Exception("Control did not evaluate the projection");
    }

    internal static void Run(string[] traces)
    {
        if (traces.Length == 0) throw new ArgumentException("Provide frozen key input traces.");
        foreach (string trace in traces)
        {
            int inputs = 0, frames = 0, assessments = 0, distinctBaselines = 0;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(trace));
            foreach (var track in doc.RootElement.EnumerateArray())
            foreach (var region in track.GetProperty("Regions").EnumerateArray())
            {
                var identity = new Identity();
                var production = new RollingKey();
                var experiment = new RollingKey { ScoreProjection = identity };
                KeyEvidenceRanking? stockRank = null, experimentRank = null;
                production.ObserveRanking = r => stockRank = r;
                experiment.ObserveRanking = r => experimentRank = r;
                var acoustic = new RollingKey { Baseline = KeyBaseline.AcousticOnly };
                var legacy = new RollingKey { Baseline = KeyBaseline.AcousticOnly, ScoreProjection = new Identity() };
                RollingKey[] estimators = [production, experiment, acoustic, legacy];
                var views = new List<View> { default };
                foreach (var row in region.GetProperty("KeyInputs").EnumerateArray())
                {
                    var input = row.GetProperty("Input").Deserialize<KeyInputEvidence>();
                    foreach (var key in estimators)
                    {
                        if (input is null) key.Reset();
                        else key.Push(input.Chroma, input.Bass, input.Chord, independent: input.Independent,
                            modelEvidence: input.ModelEvidence, modelChords: input.ModelChords);
                    }
                    View current = new(production), old = new(acoustic);
                    if (current != new View(experiment) || old != new View(legacy))
                        throw new InvalidDataException($"Identity changed key state at input {inputs} in {trace}");
                    if (stockRank?.Top != experimentRank?.Top || (stockRank is null) != (experimentRank is null) ||
                        stockRank is not null && !stockRank.Terms.SequenceEqual(experimentRank!.Terms))
                        throw new InvalidDataException($"Identity changed key scores at input {inputs} in {trace}");
                    if (old != current) distinctBaselines++;
                    views.Add(current);
                    inputs++;
                }
                assessments += identity.Calls;
                foreach (var f in region.GetProperty("Frames").EnumerateArray())
                {
                    var v = views[f.GetProperty("KeyInputsThrough").GetInt32()];
                    if (v.Confirmed?.Tonic != Number(f,"KeyTonic") || v.Confirmed?.Minor != Flag(f,"KeyMinor") ||
                        v.Candidate?.Tonic != Number(f,"CandidateTonic") || v.Candidate?.Minor != Flag(f,"CandidateMinor") ||
                        v.Signature != Number(f,"Signature"))
                        throw new InvalidDataException($"Production changed an archived frame in {trace} at {f.GetProperty("Time")}");
                    frames++;
                }
            }
            if (frames==0 || assessments==0) throw new InvalidDataException("Empty key regression");
            Console.WriteLine(JsonSerializer.Serialize(new { Trace=trace, Inputs=inputs, Frames=frames, Assessments=assessments,
                DistinctBaselineInputs=distinctBaselines, IdentityMismatches=0, ArchivedMismatches=0 }));
        }
    }

    private static int? Number(JsonElement f, string name) => f.GetProperty(name).Deserialize<int?>();
    private static bool? Flag(JsonElement f, string name) => f.GetProperty(name).Deserialize<bool?>();
}
