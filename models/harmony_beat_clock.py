"""Fit a causal periodic clock to neural rhythm evidence; infer bars on that same grid."""
from dataclasses import dataclass
import math

import numpy as np
from scipy.signal import find_peaks


WINDOW = 7.0
BAR_WINDOW = 14.0
AGREEMENT_HALF_LIFE = 2.2
PERIODS = np.arange(.27, 1.201, .008)
SLOTS = np.arange(-27, 5)
FRAME = .02
KERNEL = np.exp(-.5 * (FRAME * np.arange(-4, 5) / .048) ** 2)


@dataclass(frozen=True)
class Clock:
    period: float
    anchor: float
    confidence: float


def peaks(neural):
    envelope = neural.max(axis=1)
    idx = find_peaks(envelope, height=.35, distance=5)[0]
    return idx, envelope[idx]


def support(indexes, scores, length):
    out = np.zeros(length, dtype=np.float64)
    for offset, weight in zip(range(-4, 5), KERNEL):
        target = indexes + offset
        valid = (target >= 0) & (target < length)
        np.maximum.at(out, target[valid], scores[valid] * weight)
    return out


def grid_for(indexes, strengths, origin, end, length, prior=None, *, half_life=AGREEMENT_HALF_LIFE):
    """Use a decaying F score: both extra events and unsupported grid slots cost evidence."""
    if len(indexes) < 4 or length < 25:
        return None
    evidence = support(indexes, strengths, length)
    actual = origin + FRAME * indexes
    anchors = actual[actual >= end - 1.8]
    if not len(anchors):
        return None
    # Grid slots beyond the proposed anchor also count when they are in the observed past.
    slots = anchors[:, None, None] + PERIODS[None, :, None] * SLOTS
    u = (slots - origin) / FRAME
    valid = (u >= 0) & (u <= length - 1)
    where = np.clip(u, 0, length - 1)
    floor = where.astype(np.int32)
    fraction = where - floor
    likelihood = evidence[floor] * (1 - fraction) + evidence[np.minimum(floor + 1, length - 1)] * fraction
    weight = np.exp2((slots - end) / half_life) * valid
    observed = float(np.sum(strengths * np.exp2((actual - end) / half_life)))
    agreement = 2 * (likelihood * weight).sum(axis=2) / (weight.sum(axis=2) + observed)
    supported = valid & (likelihood >= .34)
    last_supported = np.where(supported, slots, -np.inf).max(axis=2)
    eligible = (supported.sum(axis=2) >= 4) & (agreement >= .55) & (end - last_supported <= 1.35 * PERIODS + .08)
    rank = agreement.copy()
    if prior is not None and end - prior.anchor <= 2.5:
        # Resolve near ties in favor of continuity; it never manufactures missing evidence.
        cycles = (anchors - prior.anchor) / prior.period
        phase_error = np.abs(cycles - np.round(cycles))
        tempo_error = np.abs(np.log2(PERIODS / prior.period))
        rank += .035 * np.exp(-10 * tempo_error)[None, :] * np.exp(-10 * phase_error)[:, None]
    if not eligible.any():
        return None
    a, p = np.unravel_index(np.where(eligible, rank, -1).argmax(), rank.shape)
    return Clock(float(PERIODS[p]), float(last_supported[a, p]), float(agreement[a, p]))


def fit_bar(clock, neural, origin, minimum_starts=2, dominant_bar=False):
    """Infer bar positions from the downbeat channel sampled on the same beat grid."""
    count = 1 + math.floor((clock.anchor - origin) / clock.period)
    if count < (7 if dominant_bar else 5):
        return None, None
    times = clock.anchor + clock.period * np.arange(1 - count, 1)
    evidence = []
    for time in times:
        idx = round((time - origin) / FRAME)
        section = neural[max(0, idx - 3):idx + 4]
        if not len(section):
            evidence.append(0.)
            continue
        beat, down = section.max(axis=0)
        evidence.append(float(down / (.20 + down + beat)))
    source = np.asarray(evidence)
    salient = source >= .43
    total = int(salient.sum())
    best = None
    for size in range(2, 9):
        for phase in range(size):
            slots = np.arange(phase, count, size)
            if len(slots) < minimum_starts:
                continue
            hits = slots[salient[slots]]
            if len(hits) < minimum_starts or count - 1 - hits[-1] > size:
                continue
            if minimum_starts > 2 and not np.any((hits[2:] - hits[:-2]) == 2 * size):
                continue
            outside = np.arange(count) % size != phase
            contrast = float(source[slots].mean() - source[outside].mean())
            agreement = 2 * len(hits) / (len(slots) + total)
            if contrast < .17 or agreement < .62:
                continue
            rank = agreement + .25 * contrast
            if best is None or rank > best[0]:
                best = rank, size, int(hits[-1])
    if best is None:
        return None, None
    _, size, last = best
    if dominant_bar:
        # Do not promote a merely periodic accent when several positions in
        # its own bar have comparable downbeat evidence.
        bars = (last - i * size for i in (1, 2, 3))
        supporting = sum(source[i] >= max(source[i + 1:i + size]) + .08 for i in bars if i >= 0)
        if supporting < 2:
            return None, None
    return size, float(times[last])


def reading(clock, neural, origin, now, minimum_starts=2, dominant_bar=False):
    if clock is None:
        return None
    bar, down = fit_bar(clock, neural, origin, minimum_starts, dominant_bar)
    return dict(Bpm=round(60 / clock.period), PeriodSeconds=clock.period, BeatsPerBar=bar,
                SecondsSinceBeat=round(now - clock.anchor, 4),
                SecondsSinceDownbeat=round(now - down, 4) if down is not None else None)


class LatticeDecoder:
    """Bounded streaming owner. Appended frames are absolute 20 ms sample positions."""

    def __init__(self, *, confirmed_bar=False, dominant_bar=False):
        if dominant_bar and not confirmed_bar:
            raise ValueError("Local bar dominance requires confirmed bar history.")
        self.confirmed_bar = confirmed_bar
        self.dominant_bar = dominant_bar
        self.reset()

    def reset(self):
        self.frames = np.empty((0, 2))
        self.first_frame = 0
        self.prior = None
        self.last_time = self.last_reading = None

    def append(self, frame, values):
        if not len(values):
            return
        if len(self.frames) and frame != self.first_frame + len(self.frames):
            raise ValueError("Noncontiguous rhythm observations.")
        if not len(self.frames):
            self.first_frame = frame
        self.frames = np.concatenate((self.frames, values), axis=0)
        excess = max(0, len(self.frames) - round(BAR_WINDOW / FRAME) - 2)
        if excess:
            self.frames = self.frames[excess:]
            self.first_frame += excess
        self.last_time = None

    def window(self, now, seconds):
        first = max(0, math.ceil((now - seconds) / FRAME) - self.first_frame)
        return self.frames[first:], FRAME * (self.first_frame + first)

    def read(self, now):
        if self.last_time == now:
            return self.last_reading
        neural, origin = self.window(now, WINDOW)
        clock = None
        if len(neural) >= 25:
            index, strength = peaks(neural)
            clock = grid_for(index, strength, origin, now, len(neural), self.prior)
        if clock is not None:
            self.prior = clock
        if self.confirmed_bar:
            neural, origin = self.window(now, BAR_WINDOW)
        self.last_time = now
        self.last_reading = reading(clock, neural, origin, now, 3 if self.confirmed_bar else 2, self.dominant_bar)
        return self.last_reading
