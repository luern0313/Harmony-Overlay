using Harmony.Core;

// Research decoder only: scores are repeated views of a rolling window, not
// independent likelihoods. Bounded leaky support does not multiply their odds.
internal sealed class KeyConfirmationSupport : IKeyConfirmationPolicy
{
    private static readonly double Retain = Math.Exp(-.5 / 2.0); // Existing 2 Hz key-estimate clock.
    private static readonly double Initial = .052 * (1 - Math.Pow(Retain, 3));
    private static readonly double Switch = .071 * (1 - Math.Pow(Retain, 4));
    private MusicalKey? _candidate;
    private double _support;

    public void Observe(MusicalKey? candidate, double advantage)
    {
        if (candidate is null || !double.IsFinite(advantage)) { Reset(); return; }
        if (candidate != _candidate) { _candidate = candidate; _support = 0; }
        _support = Retain * _support + (1 - Retain) * Math.Max(0, advantage);
    }

    public bool CanConfirm(bool switching) => _candidate.HasValue && _support >= (switching ? Switch : Initial) - 1e-12;

    public bool Confirm(MusicalKey? candidate, double contrast, bool switching)
    {
        Observe(candidate, contrast);
        return CanConfirm(switching);
    }

    public void Reset() { _candidate = null; _support = 0; }
}
