"""Three-view BTC readout and same-root seventh evidence from the observed PCM."""
import numpy as np
import torch

from harmony_cqt_plan import FixedCqtPlan, shared_transforms

SHIFTS = (0, -2, 2)
PITCH = dict(C=0, D=2, E=4, F=5, G=7, A=9, B=11)


def spelling(label):
    if label in ("N", "X"):
        return label, ""
    root, _, quality = label.partition(":")
    return (PITCH[root[0]] + root.count("#") - root.count("b")) % 12, quality or "maj"


def label_index(labels, shift):
    canonical = [spelling(labels[i]) for i in range(len(labels))]
    positions = {shape: i for i, shape in enumerate(canonical)}
    if len(positions) != len(canonical):
        raise ValueError("Unexpected duplicated enharmonic labels in BTC's vocabulary.")
    order = [positions[((r + shift) % 12, q)] if isinstance(r, int) else positions[(r, q)] for r, q in canonical]
    if sorted(order) != list(range(len(canonical))):
        raise ValueError("Pitch transposition must permute the complete vocabulary.")
    return order


_RATE = 22050
_SIZE = 4096
_WINDOW = np.hanning(_SIZE)


def _pitch_energy(samples):
    magnitude = np.abs(np.fft.rfft(samples * _WINDOW))
    indices = np.flatnonzero((magnitude[1:-1] > magnitude[:-2]) & (magnitude[1:-1] >= magnitude[2:])) + 1
    hz = indices * _RATE / _SIZE
    indices = indices[(hz >= 80) & (hz <= 1800)]
    if not indices.size:
        return np.zeros(12)
    indices = indices[magnitude[indices] >= max(1e-8, magnitude[indices].max() * .035)]
    left, peak, right = (np.log(magnitude[indices + i] + 1e-12) for i in (-1, 0, 1))
    correction = np.clip(.5 * (left - right) / (left - 2 * peak + right - 1e-12), -.5, .5)
    midi = 69 + 12 * np.log2((indices + correction) * _RATE / (_SIZE * 440))
    notes = np.zeros(128)
    nearest = np.rint(midi).astype(int)
    np.maximum.at(notes, nearest, magnitude[indices] * np.maximum(0, 1 - 2 * np.abs(nearest - midi)))
    # Subtract lower-note partials before folding octaves into the chord vocabulary.
    residual = np.maximum(0, notes[36:96] - .45 * notes[24:84] - .27 * notes[17:77] - .15 * notes[12:72])
    return residual.reshape(-1, 12).sum(axis=0)


def confirm_seventh(ranks, audio, read_sample):
    if len(ranks) < 2:
        return ranks
    label, _, quality = ranks[0]["Label"].partition(":")
    if not label or label[0] not in PITCH or quality not in ("", "maj") or ranks[1]["Label"] != label + ":7":
        return ranks
    first, second = (r["Score"] for r in ranks[:2])
    if second * 2 <= first or first + second < .5:
        return ranks
    root, _ = spelling(label)
    # Both windows lie entirely inside the six seconds already received.
    for center in (read_sample - 768, read_sample + 768):
        block = audio[center - _SIZE // 2:center + _SIZE // 2]
        if len(block) != _SIZE:
            return ranks
        tones = np.roll(_pitch_energy(block), -root)
        seventh = tones[10]
        outside = max(tones[[1, 2, 3, 5, 6, 8, 9, 11]])
        if seventh <= 0 or seventh < max(.5 * tones[4], .25 * tones[0], outside):
            return ranks
    # A twofold odds update. Preserve probability mass in unreturned labels as well.
    norm = 1 + second
    result = [dict(r, Score=r["Score"] * (2 if i == 1 else 1) / norm) for i, r in enumerate(ranks)]
    result[0], result[1] = result[1], result[0]
    return result


def _agreement(values):
    centered = values - values.mean(axis=1, keepdims=True)
    unit = centered / np.maximum(np.linalg.norm(centered, axis=1, keepdims=True), 1e-10)
    current = unit[-2:].mean(axis=0)
    return np.einsum("tf,f->t", unit, current) / max(np.linalg.norm(current), 1e-10)


def _context_weights(magnitude):
    # Compare recent spectral shapes with the received suffix. A brief change of
    # voicing still borrows evidence from matching frames within this same request.
    bins = magnitude[:, -32:].T
    semitones = bins[:, ::2] + .5 * bins[:, 1::2]
    semitones[:, 1:] += .5 * bins[:, 1:-1:2]
    octaves = semitones.reshape(len(bins), -1, 12)
    similarity = (.35 * _agreement(bins ** .65) +
                  .45 * _agreement((octaves[:, 1:5] ** .65).sum(axis=1)) +
                  .20 * _agreement((octaves[:, :2] ** .7).sum(axis=1)))
    age = np.arange(len(bins) - 1, -1, -1)
    weights = np.exp(5 * (similarity - 1) - np.log(2) * age / 8)
    return (weights / weights.sum()).astype(np.float32)


def _third_family(quality):
    if quality in ("maj", "maj6", "maj7", "7"):
        return 1
    if quality in ("min", "min6", "min7", "minmaj7"):
        return 2
    return 0


def _fundamental_evidence(samples):
    # A triad can be periodic at a missing subharmonic. Only test a fundamental
    # actually present among the spectral peaks, and veto distinct sounding pitches.
    size = len(samples)
    window = _WINDOW if size == _SIZE else _SHORT_WINDOW
    spectrum = np.abs(np.fft.rfft(samples * window))
    left = max(2, int(np.ceil(40 * size / _RATE)))
    right = min(size // 2 - 1, int(4500 * size / _RATE))
    band = spectrum[left:right + 1]
    peak = band.max()
    if peak < 1e-5:
        return None, False
    idx = np.flatnonzero((band > spectrum[left - 1:right]) &
                         (band >= spectrum[left + 1:right + 2]) & (band >= .03 * peak)) + left
    if not 1 <= len(idx) <= 24:
        return None, False
    # Verify that the localized peaks also account for the waveform's spectral energy.
    locations = np.unique(np.clip(idx[:, None] + np.arange(-2, 3), left, right))
    if np.square(spectrum[locations]).sum() < .95 * np.square(band).sum():
        return None, False
    a, b, c = (np.log(spectrum[idx + j] + 1e-12) for j in (-1, 0, 1))
    freq = (idx + np.clip(.5 * (a - c) / (a - 2 * b + c - 1e-12), -.5, .5)) * _RATE / size
    fundamental = freq[0]
    if fundamental > 1200 or spectrum[idx[0]] < .08 * peak:
        return None, False
    harmonic = np.maximum(1, np.rint(freq / fundamental))
    unexplained = np.abs(freq - harmonic * fundamental) > np.maximum(.55 * _RATE / size, .010 * freq)
    if spectrum[idx[unexplained]].sum() > .035 * spectrum[idx].sum():
        return None, True
    return 69 + 12 * np.log2(fundamental / 440), False


_SHORT_WINDOW = np.hanning(_SIZE // 2)


def _sustained_single(signal):
    pitches = []
    for offset in (0, _SIZE, 2 * _SIZE, 4 * _SIZE):
        end = len(signal) - offset
        pitch, _ = _fundamental_evidence(signal[end - _SIZE:end])
        if pitch is None:
            return False
        pitches.append(pitch)
    if max(pitches) - min(pitches) > .4:
        return False
    # A bass plus an equal-tempered triad can resemble the fourth, fifth and
    # sixth partials in a short spectrum. Independent tones drift out of phase
    # over longer lags. Require the whole waveform to repeat at both lags.
    period = _RATE / (440 * 2 ** ((np.mean(pitches) - 69) / 12))
    recent = signal[-2048:].astype(np.float64)
    recent -= recent.mean()
    energy = np.dot(recent, recent)
    if energy < 1e-10:
        return False
    for seconds in (.18, .43):
        lag = round(round(seconds * _RATE / period) * period)
        radius = max(2, round(period * .12))
        stop = len(signal) - lag
        earlier = signal[stop - len(recent) - radius:stop + radius].astype(np.float64)
        earlier -= earlier.mean()
        dot = np.correlate(earlier, recent, mode="valid")
        power = np.concatenate(([0.0], np.cumsum(earlier ** 2)))
        norm = np.sqrt(energy * np.maximum(1e-20, power[len(recent):] - power[:-len(recent)]))
        if (dot / norm).max() < .985:
            return False
    return True


def _has_third(signal, root, family):
    third = (root + (4 if family == 1 else 3)) % 12
    opposite = (root + (3 if family == 1 else 4)) % 12
    # Sequential notes of a melody can form a triad in a long window without
    # ever sounding together. Require overlapping voices in two short slices.
    half = _SIZE // 2
    polyphonic = sum(_fundamental_evidence(signal[len(signal) - (i + 1) * half:len(signal) - i * half])[1]
                     for i in range(3))
    if polyphonic < 2:
        return False
    for offsets in ((10240, 8192, 6144), (4096, 3072, 2048)):
        centers = (len(signal) - offset for offset in offsets)
        tones = sum(_pitch_energy(signal[c - _SIZE // 2:c + _SIZE // 2]) for c in centers) ** .75
        peak = tones.max()
        if peak <= 0 or min(tones[root], tones[third]) < .2 * peak or tones[third] < 2 * tones[opposite]:
            return False
    return True


class PitchViewDecoder:
    def __init__(self, model, read_frame):
        self.model = model
        bins = model.feature_config["bins_per_octave"]
        if bins % 12:
            raise ValueError("This comparison requires whole semitone frequency steps.")
        self.offsets = [s * bins // 12 for s in SHIFTS]
        self.map = torch.tensor([label_index(model.labels, s) for s in SHIFTS], device=model.device)
        self.read = read_frame
        self._roots = np.array([spelling(model.labels[i])[0] if model.labels[i] not in ("N", "X") else -1
                                for i in range(len(model.labels))])

    def prepared(self, sr, center):
        return [center, *(FixedCqtPlan(sr, **self.model.feature_config, tuning=-bend) for bend in self.offsets[1:])]

    def candidates(self, signal, plans, count=8, *, with_display=False):
        if count == 0:
            return ([], None) if with_display else []
        magnitudes = [np.abs(x) for x in shared_transforms(signal, plans)]
        result = self._votes(magnitudes, 2 if count == 1 else count, diagnostic=False, with_display=with_display)
        ranks = result[0] if with_display else result
        read_sample = self.read * self.model.feature_config["hop_length"]
        ranks = confirm_seventh(ranks, signal, read_sample)[:count]
        if with_display:
            return ranks, self._display(ranks[0]["Label"], signal, *result[1:])
        return ranks

    def combine(self, magnitudes):
        return self._votes(magnitudes, 8, diagnostic=True)

    def _votes(self, magnitudes, count, *, diagnostic, with_display=False):
        model = self.model
        features = np.stack([(np.log(m.T + 1e-6) - model.mean) / model.std for m in magnitudes])
        with torch.inference_mode():
            block = torch.as_tensor(features, dtype=torch.float32, device=model.device)
            hidden, _ = model.model.self_attn_layers(block)
            p = model.model.output_layer.output_projection(hidden).softmax(-1)
            at = self.read
            if not 1 <= at < p.shape[1] - 1:
                raise ValueError("Readout has no observed neighbours.")
            center = .20 * p[:, at - 1] + .60 * p[:, at] + .20 * p[:, at + 1]
            rebased = torch.gather(center, 1, self.map)
            best = self._top(rebased.mean(0), count)
            if with_display:
                recent = p[:, -32:]
                aligned = torch.gather(recent, 2, self.map[:, None, :].expand_as(recent)).mean(0)
                weights = torch.as_tensor(_context_weights(magnitudes[0]), device=p.device)
                pooled = weights @ aligned
                return best, pooled.cpu().numpy(), rebased.mean(0).cpu().numpy(), aligned[-5:-1].cpu().numpy()
            if not diagnostic:
                return best
            if not torch.isfinite(rebased).all() or not torch.allclose(rebased.sum(1), torch.ones(3, device=p.device), atol=2e-6):
                raise ValueError("Pitch mapping lost probability mass.")
            return best, [model.labels[i] for i in rebased.argmax(1).tolist()], self._top(rebased[0], count)

    def _display(self, original, signal, pooled, centered, nearby):
        if original == "X":
            return None
        if original != "N" and _sustained_single(signal):
            return dict(Label="N", Decisive=True)
        if original == "N":
            # No chord is a separate hypothesis. Several voicings can support the
            # same root; require a credible root and an audible, unambiguous third.
            scores = .5 * (pooled + centered)
            known = self._roots >= 0
            roots = np.bincount(self._roots[known], weights=scores[known], minlength=12)
            root = int(roots.argmax())
            if roots[root] < max(.09, .4 * roots.sum()):
                return None
            agrees = sum(np.bincount(self._roots[known], weights=row[known], minlength=12).argmax() == root for row in nearby)
            if agrees < 3:
                return None
            best = int(np.where(self._roots == root, scores, -1).argmax())
            if scores[best] <= .5 * roots[root]:
                # A common root with conflicting thirds or extensions is not a single voiced label.
                return None
            name = self.model.labels[best]
            family = _third_family(spelling(name)[1])
            if family and _has_third(signal, root, family):
                return dict(Label=name, Decisive=False)
            return None
        best = int(pooled.argmax())
        name = self.model.labels[best]
        if name in ("N", "X"):
            return None
        previous, old_quality = spelling(original)
        root, quality = spelling(name)
        if root == previous and _third_family(quality) == _third_family(old_quality):
            return None
        second = np.partition(pooled, -2)[-2]
        return dict(Label=name, Decisive=bool(pooled[best] >= .58 and pooled[best] - second >= .25))

    def _top(self, p, count):
        values, ids = p.topk(count)
        return [dict(Label=self.model.labels[i], Score=v) for i, v in zip(ids.tolist(), values.tolist())]
