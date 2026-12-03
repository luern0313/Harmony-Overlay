"""Fixed BTC CQT plan for the pinned librosa 0.11.0 implementation.

Keep the original CQT sample positions, padding and scale on every window.
Only dependencies on configuration are prepared once; no audio is cached.
"""
import librosa
import numpy as np
from librosa.core import constantq as cq


class FixedCqtPlan:
    def __init__(self, sr: int, *, n_bins: int, bins_per_octave: int, hop_length: int, tuning: int = 0):
        if librosa.__version__ != "0.11.0" or (sr, n_bins, bins_per_octave, hop_length) != (22050, 144, 24, 2048):
            raise ValueError("The fixed CQT plan needs the verified BTC/librosa configuration.")
        if tuning not in (0, -4, 4):
            raise ValueError("Only the verified BTC center and its fixed two-semitone views are supported.")
        # Match the fixed defaults of librosa.cqt (equal temperament, C1, Hann, complex64),
        # with the requested whole-bin offset applied to the reference frequency.
        # Librosa's sparse basis is built once per octave and scaled once, since vqt
        # ordinarily mutates its freshly-allocated basis to compensate for decimation.
        self.dtype = np.dtype(np.complex64)
        octaves = n_bins // bins_per_octave
        fmin = librosa.note_to_hz("C1") * 2.0 ** (tuning / bins_per_octave)
        freqs = librosa.interval_frequencies(n_bins, fmin=fmin, intervals="equal",
                                             bins_per_octave=bins_per_octave, sort=True)
        alpha = cq.filters._relative_bandwidth(freqs=freqs)
        lengths, cutoff = cq.filters.wavelet_lengths(freqs=freqs, sr=sr, window="hann", filter_scale=1,
                                                      gamma=0, alpha=alpha)
        start_count = getattr(cq, "__early_downsample_count")(sr / 2, cutoff, hop_length, octaves)
        self.downsample = 2 ** start_count
        first_rate = sr / self.downsample if start_count else sr
        if start_count:
            lengths, _ = cq.filters.wavelet_lengths(freqs=freqs, sr=first_rate, window="hann", filter_scale=1,
                                                     gamma=0, alpha=alpha)
        self.scale = np.sqrt(lengths)[:, None]
        self.bins = n_bins
        precompute = getattr(cq, "__vqt_filter_fft")
        self.response = getattr(cq, "__cqt_response")
        self.stack = getattr(cq, "__trim_stack")
        stages = []
        rate, hop = first_rate, hop_length // self.downsample
        for end in range(n_bins, 0, -bins_per_octave):
            sl = slice(end - bins_per_octave, end)
            basis, fft, _ = precompute(rate, freqs[sl], 1, 1, .01,
                                       window="hann", gamma=0, dtype=self.dtype, alpha=alpha[sl])
            basis = basis.copy()
            basis[:] *= np.sqrt(first_rate / rate)
            stages.append((basis, fft, hop))
            if hop % 2 == 0:
                rate /= 2.0
                hop //= 2
        self.stages = tuple(stages)

    @property
    def basis_bytes(self):
        return self.scale.nbytes + sum(m.data.nbytes + m.indices.nbytes + m.indptr.nbytes for m, _, _ in self.stages)

    @staticmethod
    def decimate(y, factor):
        return cq.audio.resample(y, orig_sr=factor, target_sr=1, res_type="soxr_hq", scale=True)

    @staticmethod
    def validate_input(y: np.ndarray):
        if y.ndim != 1 or y.dtype != np.float32 or len(y) != 22050 * 6:
            raise ValueError("The fixed CQT plan expects a six-second mono float32 BTC window.")

    def transform(self, y: np.ndarray) -> np.ndarray:
        self.validate_input(y)
        if self.downsample > 1:
            y = self.decimate(y, self.downsample)
        octaves = []
        for i, (basis, fft, hop) in enumerate(self.stages):
            octaves.append(self.response(y, fft, hop, basis, "constant", dtype=self.dtype))
            if i + 1 < len(self.stages) and hop % 2 == 0:
                y = self.decimate(y, 2)
        result = self.stack(octaves, self.bins, self.dtype)
        result /= self.scale
        return result


def shared_transforms(y: np.ndarray, plans):
    """Three fixed tunings on one window; use each matching FFT and resample only once."""
    FixedCqtPlan.validate_input(y)
    streams, spectra = {(): y}, {}

    def stream(path):
        if path not in streams:
            streams[path] = FixedCqtPlan.decimate(stream(path[:-1]), path[-1])
        return streams[path]

    views = []
    for plan in plans:
        # A direct 4:1 filter and two successive 2:1 filters are not interchangeable.
        path = (plan.downsample,) if plan.downsample > 1 else ()
        octaves = []
        for basis, fft, hop in plan.stages:
            stamp = (path, fft, hop, plan.dtype)
            if stamp not in spectra:
                spectra[stamp] = cq.stft(stream(path), n_fft=fft, hop_length=hop,
                                          window="ones", pad_mode="constant", dtype=plan.dtype)
            octaves.append(basis.dot(spectra[stamp]))
            if hop % 2 == 0:
                path = (*path, 2)
        result = plan.stack(octaves, plan.bins, plan.dtype)
        result /= plan.scale
        views.append(result)
    return views
