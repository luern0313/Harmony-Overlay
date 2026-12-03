"""Find a new rhythm epoch from newly received PCM in overlapping windows."""
import numpy as np


class RhythmPause:
    def __init__(self):
        self.epoch = self.rate = self.scanned_until = None
        self.last_active = self.start = 0
        self.paused = False

    def begin(self, rate, epoch, cursor):
        """Start checking incoming audio after a rhythm has been established."""
        self.epoch, self.rate, self.scanned_until = epoch, rate, cursor
        self.last_active, self.start, self.paused = cursor - 1, 0, False

    def scan(self, pcm, rate, epoch, cursor):
        first = cursor - len(pcm)
        if (self.epoch != epoch or self.rate != rate or self.scanned_until is None
                or not first <= self.scanned_until <= cursor):
            self.epoch, self.rate, self.scanned_until = epoch, rate, first
            self.last_active, self.start, self.paused = first - 1, first, False

        active = np.flatnonzero(np.abs(pcm[self.scanned_until - first:]) > 1e-5) + self.scanned_until
        self.scanned_until = cursor
        reset = False
        if len(active):
            # One second of consecutive quiet samples may be between two
            # active samples, even if both occur in the same request.
            gaps = np.flatnonzero(np.diff(active, prepend=self.last_active) > rate)
            if len(gaps):
                self.start = int(active[gaps[-1]])
                reset = True
            self.last_active = int(active[-1])
        paused = cursor - self.last_active - 1 >= rate
        reset |= paused and not self.paused
        self.paused = paused
        if paused or cursor - self.start < 2 * rate:
            return None, reset
        return self.start, reset
