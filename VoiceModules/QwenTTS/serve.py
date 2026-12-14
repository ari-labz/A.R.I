"""QwenTTS voice module server (ARI voice module contract).

Qwen3-TTS speaks the text directly in the trained voice. A voice folder holds the trained model (config.json,
model.safetensors, speech_tokenizer/) and speaker.wav, a few seconds of the speaker.

Endpoints: /info /health /synthesise
"""

import argparse
import io
import os
import queue
import struct
import sys
import threading
import time

p = argparse.ArgumentParser()
p.add_argument("--voice-dir", required=True)
p.add_argument("--port", type=int, default=8028)
p.add_argument("--cpu", action="store_true")
p.add_argument("--data-dir")
p.add_argument("--phoneme-subs")
args = p.parse_args()


def _watch_parent(ppid=os.getppid()):
    # Exit with ARI: if the parent goes away, so does this server.
    while True:
        time.sleep(2)
        if os.getppid() != ppid:
            os._exit(0)


threading.Thread(target=_watch_parent, daemon=True).start()
os.environ["HF_HUB_OFFLINE"] = "1"   # everything is in the voice folder
os.environ["TRANSFORMERS_VERBOSITY"] = "error"

import mlx.core as mx
import numpy as np
import soundfile as sf
from flask import Flask, Response, jsonify, request
from mlx_audio.tts.utils import load_model

app = Flask(__name__)
SR = 24000
PIECE_SECONDS = 0.32
CODES_PER_SECOND = 12.5
QUIET = 0.01
KEEP_BEFORE_SPEECH = SR * 40 // 1000
CUT_SEARCH = SR * 80 // 1000
CUT_WINDOW = SR * 5 // 1000
TEMPERATURE = 0.9
# A first piece slower than this means the graphics chip is shared with a busy language model, and the line may be made slower
# than it plays. Then it starts late enough to finish without a pause in the middle, but never later than the longest wait.
BUSY_FIRST_PIECE = 0.45
LONGEST_WAIT = 2.5
LETTERS_PER_SECOND = 16

jobs = queue.Queue()


class Job:
    def __init__(self, text, temperature):
        self.text, self.temperature = text, temperature
        self.pieces = queue.Queue()
        self.cancelled = False


def _cut_point(audio):
    # Pieces are played back to back, so each ends in the quietest spot near its end, where a join can't be heard.
    tail = audio[-CUT_SEARCH:]
    loudness = np.convolve(tail ** 2, np.ones(CUT_WINDOW), "valid")
    middle = int(np.argmin(loudness)) + CUT_WINDOW // 2
    crossings = np.nonzero(np.signbit(tail[1:]) != np.signbit(tail[:-1]))[0] + 1
    if len(crossings):
        middle = int(crossings[np.argmin(np.abs(crossings - middle))])
    return len(audio) - len(tail) + middle


def _enough_to_start(text, made, first_made, first_at, now):
    if now >= LONGEST_WAIT or first_at < BUSY_FIRST_PIECE:
        return True
    if made <= first_made:
        return False
    pace = (made - first_made) / (now - first_at)
    left = max(0.0, 0.5 + len(text) / LETTERS_PER_SECOND - made)
    return made >= left * (1 / pace - 1)


def _speak(model, speaker, job):
    # A line that loses its way never finds the end by itself.
    longest = 4 + 0.8 * len(job.text.split()) + 0.05 * len(job.text)
    held, started, made, t0 = np.zeros(0, np.float32), False, 0, time.time()
    plays_until = gap = 0.0
    waiting, first_made, first_at = [], None, None
    for result in model.generate(text=job.text, ref_audio=speaker, lang_code="english", temperature=job.temperature, split_pattern=None,
                                 max_tokens=int(longest * CODES_PER_SECOND), stream=True, streaming_interval=PIECE_SECONDS):
        if job.cancelled:
            return
        audio = np.array(result.audio, dtype=np.float32).reshape(-1)
        made += len(audio)
        held = np.concatenate([held, audio])
        if first_at is None:
            first_made, first_at = made / SR, time.time() - t0
        if not started:
            loud = np.nonzero(np.abs(held) > QUIET)[0]
            if not len(loud):
                continue
            held, started = held[max(0, loud[0] - KEEP_BEFORE_SPEECH):], True
        if len(held) <= CUT_SEARCH:
            continue
        cut = _cut_point(held)
        waiting.append(held[:cut])
        held = held[cut:]
        now = time.time()
        if not plays_until and not _enough_to_start(job.text, made / SR, first_made, first_at, now - t0):
            continue
        if plays_until:
            gap += max(0.0, now - plays_until)
        else:
            first = now - t0
        for piece in waiting:
            job.pieces.put(piece)
            plays_until = max(now, plays_until) + len(piece) / SR
        waiting = []
    if started:
        took = time.time() - t0
        if not plays_until:
            first = took
        for piece in [*waiting, held]:
            if len(piece):
                job.pieces.put(piece)
        sys.stderr.write(f"[synthesise] first sound {first:.2f}s, {made / SR:.1f}s of speech in {took:.2f}s, waited {gap:.2f}s mid-line\n")


def _work():
    # The Apple GPU library keeps its work per thread, so one thread loads the model and does all the speaking.
    try:
        model = load_model(args.voice_dir)
        speaker, sr = sf.read(os.path.join(args.voice_dir, "speaker.wav"), dtype="float32", always_2d=True)
        if sr != SR:
            raise ValueError(f"speaker.wav must be {SR} Hz, not {sr}")
        speaker = mx.array(speaker.mean(axis=1))
        for _ in model.generate(text="Ready.", ref_audio=speaker, lang_code="english", max_tokens=25, stream=True, streaming_interval=PIECE_SECONDS):
            pass   # the first line is always slow, so it isn't one anybody is waiting for
    except Exception as e:
        sys.stderr.write(f"[QwenTTS] ERROR: couldn't load the voice in {args.voice_dir}: {e}\n")
        os._exit(1)
    loaded.set()
    while True:
        job = jobs.get()
        try:
            if not job.cancelled:
                _speak(model, speaker, job)
            job.pieces.put(None)
        except Exception as e:
            sys.stderr.write(f"[synthesise] ERROR: {e}\n")
            job.pieces.put(e)
        mx.clear_cache()


loaded = threading.Event()
threading.Thread(target=_work, daemon=True).start()


def _pieces(job):
    try:
        while (piece := job.pieces.get()) is not None:
            if isinstance(piece, Exception):
                raise piece
            yield piece
    finally:
        job.cancelled = True   # whoever was listening has gone


def _wav(audio):
    buf = io.BytesIO()
    sf.write(buf, np.clip(audio, -1, 1), SR, format="WAV", subtype="PCM_16")
    return buf.getvalue()


@app.route("/health")
def health():
    return jsonify({"ok": loaded.is_set()}), 200 if loaded.is_set() else 503


@app.route("/info")
def info():
    return jsonify({
        "engine": "QwenTTS",
        "type": "oneshot",
        "parameters": [{"name": "temperature", "label": "Expressiveness", "min": 0.3, "max": 1.2, "default": TEMPERATURE, "step": 0.05}],
        "features": ["stream"],
    })


@app.route("/synthesise", methods=["POST"])
def synthesise():
    d = request.json or {}
    text = " ".join((d.get("text") or "").split())
    if not text:
        return jsonify({"error": "no text"}), 400
    job = Job(text, float(d.get("temperature", TEMPERATURE)))
    jobs.put(job)
    if d.get("stream"):
        # Each piece is a complete WAV after its length (4 bytes, little-endian).
        wavs = (_wav(piece) for piece in _pieces(job))
        return Response((struct.pack("<I", len(w)) + w for w in wavs), mimetype="application/octet-stream")
    parts = list(_pieces(job))
    return Response(_wav(np.concatenate(parts) if parts else np.zeros(1, np.float32)), mimetype="audio/wav")


app.run(port=args.port, threaded=True)
