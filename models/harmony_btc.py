"""Small, local adapter for the original BTC inference checkpoint."""
import sys
from pathlib import Path

import librosa
import numpy as np
import torch

SR = 22050
CONTEXT = 6
HOP_SECONDS = .25
LOOKBACK = .30


class BTC:
    def __init__(self, source, device, *, prepared_cqt=False, pitch_views=False):
        import yaml
        sys.path.insert(0, str(Path(source).resolve()))
        # These were aliases to the builtins in the model's original NumPy.
        if not hasattr(np, "float"):
            np.float = float
        if not hasattr(np, "int"):
            np.int = int
        from btc_model import BTC_model
        from utils.mir_eval_modules import idx2voca_chord

        root = Path(source)
        config_path = root / "run_config.yaml"
        try:
            config = yaml.safe_load(config_path.read_text(encoding="utf-8"))
        except yaml.YAMLError as error:
            raise ValueError(f"Invalid BTC configuration in {config_path}: {error}") from error
        if not isinstance(config, dict) or not all(isinstance(config.get(k), dict) for k in ("model", "feature")):
            raise ValueError(f"Missing BTC model or feature settings in {config_path}")
        config["model"]["num_chords"] = 170
        self.device, self.model = device, BTC_model(config=config["model"]).to(device).eval()
        self.labels = idx2voca_chord()
        self.frames = config["model"]["timestep"]
        self.feature_config = {k: config["feature"][k] for k in ("n_bins", "bins_per_octave", "hop_length")}
        self.dt = self.feature_config["hop_length"] / SR
        self._cqt_plan = None
        self._pitch_views = None
        if prepared_cqt:
            from harmony_cqt_plan import FixedCqtPlan
            self._cqt_plan = FixedCqtPlan(SR, **self.feature_config)
        if pitch_views:
            if self._cqt_plan is None:
                raise ValueError("Three pitch views require prepared CQT filters.")
            from harmony_pitch_views import PitchViewDecoder
            self._pitch_views = PitchViewDecoder(self, int((CONTEXT - LOOKBACK) / self.dt))
            self._pitch_plans = self._pitch_views.prepared(SR, self._cqt_plan)
        # Keep the weights-only loader; allow the precise legacy NumPy metadata types.
        with torch.serialization.safe_globals([
            (np._core.multiarray.scalar, "numpy.core.multiarray.scalar"),
            (np._core.multiarray._reconstruct, "numpy.core.multiarray._reconstruct"),
            np.dtype, np.dtypes.Float32DType, np.dtypes.Float64DType, np.ndarray
        ]):
            path = root / "test/btc_model_large_voca.pt"
            try:
                checkpoint = torch.load(path, map_location=device, weights_only=True)
                self.model.load_state_dict(checkpoint["model"])
            except RuntimeError as error:
                if "PytorchStreamReader" in str(error) or "Error(s) in loading state_dict" in str(error):
                    raise ValueError(f"Invalid BTC checkpoint {path}: {error}") from error
                raise
        self.mean, self.std = checkpoint["mean"], checkpoint["std"]

    def __call__(self, y):
        cqt = librosa.cqt(y, sr=SR, **self.feature_config)
        features = (np.log(np.abs(cqt).T + 1e-6) - self.mean) / self.std
        chunks = []
        with torch.inference_mode():
            for i in range(0, len(features), self.frames):
                block = torch.as_tensor(features[i:i + self.frames], dtype=torch.float32, device=self.device)[None]
                result, _ = self.model.self_attn_layers(block)
                classification, _ = self.model.output_layer(result)
                chunks.extend(classification.flatten().tolist())
        if not chunks:
            return []
        indices = [0] + [i for i in range(1, len(chunks)) if chunks[i] != chunks[i-1]] + [len(chunks)]
        return [[s * self.dt, min(e * self.dt, len(y) / SR), self.labels[chunks[s]]]
                for s, e in zip(indices, indices[1:]) if s * self.dt < len(y) / SR]

    def current_candidates(self, y, count=8):
        if self._pitch_views is not None:
            return self._pitch_views.candidates(y, self._pitch_plans, count=count)
        return self.candidate_sets(y, (LOOKBACK,), count)[0]

    def current_readings(self, y):
        if (self._pitch_views is not None and self.feature_config["bins_per_octave"] == 24 and
                self.feature_config["n_bins"] == 144 and self.feature_config["hop_length"] == 2048):
            return self._pitch_views.candidates(y, self._pitch_plans, with_display=True)
        return self.current_candidates(y), None

    def candidate_sets(self, y, lookbacks, count=8):
        """Score multiple causal readout times using one forward pass."""
        return self.candidate_sets_from_magnitude(self.magnitude(y), lookbacks, count)

    def magnitude(self, y):
        if self._cqt_plan is not None:
            return np.abs(self._cqt_plan.transform(y))
        return np.abs(librosa.cqt(y, sr=SR, **self.feature_config))

    def candidate_sets_from_magnitude(self, magnitude, lookbacks, count=8):
        features = (np.log(magnitude.T + 1e-6) - self.mean) / self.std
        with torch.inference_mode():
            block = torch.as_tensor(features, dtype=torch.float32, device=self.device)[None]
            vectors, _ = self.model.self_attn_layers(block)
            probabilities = self.model.output_layer.output_projection(vectors)[0].softmax(-1)
            sets = []
            for offset in lookbacks:
                at = int((CONTEXT - offset) / self.dt)
                if not 1 <= at < len(probabilities) - 1:
                    raise ValueError("The readout and its neighbours must have already been received.")
                averaged = .20 * probabilities[at - 1] + .60 * probabilities[at] + .20 * probabilities[at + 1]
                values, ids = averaged.topk(count)
                sets.append([{"Label": self.labels[index], "Score": value}
                             for index, value in zip(ids.tolist(), values.tolist())])
        return sets


def current_label(spans):
    position = CONTEXT - LOOKBACK
    return next((name for start, end, name in spans if start <= position < end), "N")
