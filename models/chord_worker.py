"""Resident BTC and Beat This! Live worker. Reads local PCM over stdin."""
import argparse
import contextlib
import json
import os
import pickle
import struct
import sys

OUTPUT = sys.stdout


class LaunchParser(argparse.ArgumentParser):
    def error(self, message):
        raise ValueError(message)


def parse_launch(argv):
    parser = LaunchParser(allow_abbrev=False, description=__doc__)
    parser.add_argument("btc_directory")
    parser.add_argument("beat_directory", nargs="?")
    parser.add_argument("--split-beat", action="store_true")
    parser.add_argument("--early-rhythm-start", action="store_true")
    parser.add_argument("--rhythm-pause-reset", action="store_true")
    parser.add_argument("--rhythm-only", action="store_true")
    parser.add_argument("--prepared-cqt", action="store_true")
    parser.add_argument("--three-pitch-views", action="store_true")
    parser.add_argument("--torch-threads", action="append", choices=("1", "2", "4"))
    parser.add_argument("--rhythm-decoder", action="append",
                        choices=("beat-this-live",))
    options = parser.parse_intermixed_args(argv)
    threads, rhythm = options.torch_threads, options.rhythm_decoder
    if threads and len(threads) != 1:
        raise ValueError("CPU budget may only be specified once.")
    if rhythm and len(rhythm) != 1:
        raise ValueError("Rhythm decoder may only be specified once.")
    options.torch_threads = int(threads[0]) if threads else None
    has_beat = bool(options.beat_directory)
    if rhythm and not has_beat:
        raise ValueError("Beat This! Live needs a rhythm model directory.")
    options.rhythm_decoder = "beat-this-live" if has_beat else None
    if options.rhythm_only and not has_beat:
        raise ValueError("Rhythm-only mode needs a rhythm model directory.")
    if options.split_beat and (options.rhythm_only or not has_beat):
        raise ValueError("Split replies require both BTC and Beat This! Live.")
    if options.early_rhythm_start and not (has_beat and (options.split_beat or options.rhythm_only)):
        raise ValueError("Short starting windows require split replies or rhythm-only mode.")
    if options.rhythm_pause_reset and not has_beat:
        raise ValueError("Rhythm pause reset requires Beat This! Live.")
    if options.prepared_cqt and options.rhythm_only:
        raise ValueError("Prepared CQT requires BTC.")
    if options.three_pitch_views and not options.prepared_cqt:
        raise ValueError("Three pitch views require prepared CQT filters.")
    if threads and not options.three_pitch_views:
        raise ValueError("The thread budget is specified for three-view BTC.")
    return options


def reply(value):
    print(json.dumps(value), file=OUTPUT, flush=True)


@contextlib.contextmanager
def startup_handshake():
    """Report initialization failures before the stream switches to PCM replies."""
    try:
        yield
    except (ImportError, FileNotFoundError, ValueError, KeyError, EOFError, pickle.UnpicklingError) as error:
        reply({"ConfigurationError": f"{type(error).__name__}: {error}"})
        raise SystemExit(2) from error
    except Exception as error:
        reply({"StartupError": f"{type(error).__name__}: {error}"})
        raise SystemExit(1) from error


def serve(options):
    split = options.split_beat
    rhythm_decoder = options.rhythm_decoder
    with contextlib.redirect_stdout(sys.stderr), startup_handshake():
        import numpy as np
        import soxr
        import torch
        from harmony_btc import BTC, CONTEXT, SR

        torch.set_num_threads(options.torch_threads or 4)
        torch.set_num_interop_threads(1)

        model = None if options.rhythm_only else BTC(
            options.btc_directory, "cpu", prepared_cqt=options.prepared_cqt, pitch_views=options.three_pitch_views)
        silence = np.zeros(SR * CONTEXT, dtype=np.float32)
        def select_chord(signal, rhythm_prefix=False):
            if model is None or rhythm_prefix:
                return [{"Label": "X", "Score": 1.0}], None
            return model.current_readings(signal)

        if model is not None:
            select_chord(silence)
        rhythm = None
        pause = None
        if options.rhythm_pause_reset:
            from harmony_rhythm_pause import RhythmPause
            pause = RhythmPause()
        if options.beat_directory:
            os.environ.setdefault("MPLBACKEND", "Agg")
            from harmony_beat_this_live import BeatThisLiveTracker
            rhythm = BeatThisLiveTracker(options.beat_directory)
            rhythm.update(silence, 0, -1)

    reply("harmony-btc-split-v1" if split else "harmony-btc-v2")
    source = sys.stdin.buffer
    rhythm_retry_after = None
    while header := source.read(20):
        if len(header) != 20:
            break
        rate, frames, epoch, cursor = struct.unpack("<IIiq", header)
        rhythm_prefix = options.early_rhythm_start and 2 * rate <= frames < rate * CONTEXT and cursor == frames
        if not 8000 <= rate <= 384000 or (frames != rate * CONTEXT and not rhythm_prefix):
            raise ValueError("Invalid PCM header")
        block = source.read(frames * 4)
        if len(block) != frames * 4:
            break
        pcm = np.frombuffer(block, dtype="<f4")
        y = pcm
        if rate != SR:
            y = soxr.resample(y, rate, SR, quality="HQ")
        with contextlib.redirect_stdout(sys.stderr):
            candidates, display = select_chord(y, rhythm_prefix)
            chord_result = {"Candidates": candidates}
            if display is not None:
                chord_result["Display"] = display
            if rhythm_decoder is not None:
                chord_result["RhythmDecoder"] = rhythm_decoder
            if options.prepared_cqt and not rhythm_prefix:
                chord_result["PreparedCqt"] = True
            if options.three_pitch_views and not rhythm_prefix:
                chord_result["PitchViewCount"] = 3
            if options.torch_threads is not None:
                chord_result["TorchThreads"] = torch.get_num_threads()
            origin = round((cursor - frames) * SR / rate)
            audio_end = (origin + len(y)) / SR
            if split:
                reply(chord_result)
            meter = None
            if pause is not None:
                rhythm_start, reset_rhythm = pause.scan(pcm, rate, epoch, cursor) if pause.epoch == epoch else (0, False)
            else:
                rhythm_start, reset_rhythm = cursor - frames, False
            if reset_rhythm:
                rhythm_retry_after = None
            if rhythm is not None and rhythm_start is not None and (rhythm_retry_after is None or rhythm_retry_after[0] != epoch
                                       or audio_end >= rhythm_retry_after[1]):
                try:
                    rhythm_pcm, rhythm_origin = y, origin
                    if rhythm_start > cursor - frames:
                        rhythm_pcm = pcm[rhythm_start - (cursor - frames):]
                        if rate != SR:
                            rhythm_pcm = soxr.resample(rhythm_pcm, rate, SR, quality="HQ")
                        rhythm_origin = round(rhythm_start * SR / rate)
                    rhythm_epoch = (epoch, rhythm_start) if pause is not None else epoch
                    meter = rhythm.update(rhythm_pcm, rhythm_origin, rhythm_epoch)
                    if meter is not None and pause is not None and pause.epoch != epoch:
                        pause.begin(rate, epoch, cursor)
                    rhythm_retry_after = None
                except Exception as error:
                    print(f"Rhythm inference retrying after: {error}", file=sys.stderr)
                    rhythm.epoch = None  # Rebuild the streaming state on the next attempt.
                    rhythm_retry_after = epoch, audio_end + 2
        if split:
            tail = {"Kind": "rhythm", "Rhythm": meter}
            if rhythm_decoder is not None:
                tail["RhythmDecoder"] = rhythm_decoder
            if reset_rhythm:
                tail["ResetRhythm"] = True
            reply(tail)
        else:
            if reset_rhythm:
                chord_result["ResetRhythm"] = True
            reply(dict(chord_result, Rhythm=meter))

if __name__ == "__main__":
    try:
        launch = parse_launch(sys.argv[1:])
    except ValueError as error:
        reply({"ConfigurationError": str(error)})
        raise SystemExit(f"Invalid chord worker configuration: {error}")
    serve(launch)
