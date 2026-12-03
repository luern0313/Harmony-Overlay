"""Beat This! Live Zero on absolute audio sample positions (22,050 Hz)."""
import functools
import hashlib
import inspect
import math
from pathlib import Path, PurePosixPath
import sys
from types import MethodType

import torch
import torch.nn.functional as F

from harmony_beat_clock import LatticeDecoder


CHECKPOINT_NAME = "beat_this_live_zero.ckpt"
CHECKPOINT_SHA256 = "f95ddc8ce271dee67b1e14a883326017dbee95ef270ffb944a2af02733ab2ccd"
SR, NFFT, HOP = 22050, 1024, 441
EVENT_AGE_SAMPLES = 2 * HOP


def mel_filterbank():
    step = math.log(6.4) / 27

    def mel(hz):
        return hz / (200 / 3) if hz < 1000 else 15 + math.log(hz / 1000) / step

    band = torch.linspace(mel(30), mel(11000), 130)
    hz = torch.where(band < 15, (200 / 3) * band, 1000 * torch.exp(step * (band - 15)))
    freq = torch.linspace(0, SR // 2, NFFT // 2 + 1)
    slopes = hz[None, :] - freq[:, None]
    lengths = hz[1:] - hz[:-1]
    return torch.minimum(-slopes[:, :-2] / lengths[:-1], slopes[:, 2:] / lengths[1:]).clamp_min(0)


class Frontend:
    def __init__(self):
        self.bank = mel_filterbank()
        self.window = torch.hann_window(NFFT)

    def __call__(self, pcm):
        # Upstream normalization and frequency spacing, without right-edge
        # frames whose centered window would require unreceived samples.
        ready = max(0, (len(pcm) - NFFT // 2 - 1) // HOP + 1)
        if not ready:
            return self.bank.new_empty((0, self.bank.shape[1]))
        magnitude = torch.stft(pcm, NFFT, HOP, window=self.window, normalized=True, return_complex=True).abs()
        return torch.log1p(1000 * (magnitude[:, :ready].T.contiguous() @ self.bank))


@functools.lru_cache(maxsize=12)
def attention_mask(length, window):
    index = torch.arange(length)
    difference = index[:, None] - index[None, :]
    return (difference >= 0) & (difference <= window)


def cpu_attention(self, q, k, v, use_kv_cache=False):
    if use_kv_cache or q.shape[2] != k.shape[2]:
        raise ValueError("The checked CPU path uses bounded attention without KV caching.")
    return F.scaled_dot_product_attention(q, k, v, attn_mask=attention_mask(q.shape[2], self.sw_attention_window_size))


def load_model(source, deps, checkpoint, *, channels_last=True):
    actual = hashlib.sha256(Path(checkpoint).read_bytes()).hexdigest()
    if actual != CHECKPOINT_SHA256:
        raise ValueError("The upstream Beat This! Live checkpoint fingerprint changed.")
    sys.path[:0] = [str(Path(source).resolve()), str(Path(deps).resolve())]
    from beat_this.model.beat_tracker import BeatThis
    from beat_this.model.roformer import Attend

    with torch.serialization.safe_globals([(PurePosixPath, "pathlib.PosixPath")]):
        state = torch.load(checkpoint, map_location="cpu", weights_only=True)
    hp = state["hyper_parameters"]
    if not hp["causal_transformer"] or not hp["causal_convolution"] or hp["label_shift"] != -3 or hp["sw_attention_window_size"] != 256:
        raise ValueError("Expected the official causal three-frame-shift checkpoint.")
    model = BeatThis(**{k: v for k, v in hp.items() if k in inspect.signature(BeatThis).parameters}).eval()
    model.load_state_dict({k.removeprefix("model."): v for k, v in state["state_dict"].items()}, strict=True)
    for module in model.modules():
        if isinstance(module, Attend) and module.sw_attention_window_size:
            module.forward = MethodType(cpu_attention, module)
    if channels_last:
        torch.nn.utils.convert_conv2d_weight_memory_format(model, torch.channels_last)
    return model, -hp["label_shift"]


class BeatThisLiveTracker:
    def __init__(self, root=None, *, model=None, shift=None):
        if root is not None:
            root = Path(root).resolve()
            model, shift = load_model(root / "source", root / "deps", root / CHECKPOINT_NAME)
        if model is None or shift != 3:
            raise ValueError("Beat This! Live Zero requires its verified causal checkpoint.")
        self.network = model
        self.shift = shift
        self.frontend = Frontend()
        self.decoder = LatticeDecoder(confirmed_bar=True, dominant_bar=True)
        self.epoch = self.next_frame = None

    def update(self, audio, origin, epoch):
        end = origin + len(audio)
        # The wire always describes the latest six seconds. Round the start
        # forward to the first STFT grid point actually in that packet.
        first = (origin + HOP - 1) // HOP
        start = first * HOP - origin
        available = first + self.shift
        if epoch != self.epoch or self.next_frame < available:
            self.epoch, self.next_frame = epoch, available
            self.decoder.reset()
        last_event = (end - EVENT_AGE_SAMPLES) // HOP
        if self.next_frame <= last_event:
            with torch.inference_mode():
                spec = self.frontend(torch.from_numpy(audio[start:].copy()))
                stop = min(first + len(spec) + self.shift, last_event + 1)
                if stop > self.next_frame:
                    frame = slice(self.next_frame - available, stop - available)
                    heads = self.network(spec[None])
                    beat, down = (heads[name][0, frame].sigmoid() for name in ("beat", "downbeat"))
                    # Independent heads: the downbeat mass should not also be counted as an ordinary beat.
                    self.decoder.append(self.next_frame, torch.stack((beat * (1 - down), down), dim=1).numpy())
                    self.next_frame = stop
        return self.decoder.read(end / SR)
