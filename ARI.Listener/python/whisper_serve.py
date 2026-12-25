#!/usr/bin/env python3
"""
whisper_serve.py — ARI.Listener's speech-to-text worker.

A tiny WebSocket server that receives raw PCM (16-bit LE, mono, 16 kHz), segments it into utterances with
VAD (Silero, the model faster-whisper ships; energy fallback), transcribes each finished utterance with faster-whisper, and sends back
JSON: {"type": "partial"|"final", "text": "..."} (finals add "clarity" and a "marked" text) (partials every ~0.5 s while speaking). The C# ListenerSession pipes the browser mic to this and forwards
transcripts to the awareness gate.

Run: python whisper_serve.py --port 8123 --model base.en
Deps: pip install faster-whisper websockets numpy   (Silero VAD comes with faster-whisper; energy VAD if it can't load)
"""
import argparse
import asyncio
import json
import os
import platform
import re
import sys
from concurrent.futures import ThreadPoolExecutor

import numpy as np
import websockets
from faster_whisper import WhisperModel
from types import SimpleNamespace

SAMPLE_RATE = 16000
FRAME_SAMPLES = 512                                   # Silero's window at 16 kHz
FRAME_MS = FRAME_SAMPLES * 1000 // SAMPLE_RATE        # 32
FRAME_BYTES = FRAME_SAMPLES * 2
SILENCE_MS_END = 800      # trailing silence that ends an utterance
MAX_UTTERANCE_MS = 60000  # hard cap so a long monologue still flushes
MIN_SPEECH_MS = 350       # require this much actual speech before transcribing (rejects blips/noise)
PRE_ROLL_FRAMES = 6       # ~200 ms kept from before speech is detected: the VAD needs a frame or two to be sure, and
                          # without this the start of the first word is clipped and misheard

# Common whisper hallucinations on silence/noise — dropped outright.
HALLUCINATIONS = {
    "you", "thank you", "thank you.", "thanks for watching", "thanks for watching!",
    "okay", "ok", "bye", "bye.", "so", "uh", "um", "hmm", "mm", "yeah", ".", "the",
    "please subscribe", "subscribe", "i'm sorry",
}

# Silero gives a speech probability per frame. Speech starts at SPEECH_ON and only ends once it drops below SPEECH_OFF,
# so a soft syllable mid-word doesn't count as silence (Silero's own recommended gap).
SPEECH_ON = 0.5
SPEECH_OFF = 0.35

model = None


class SileroVad:
    """Streaming Silero VAD: faster-whisper's bundled model, run one 32 ms frame at a time with its memory kept
    between frames (faster-whisper's own wrapper resets it on every call, which only suits whole files)."""
    CONTEXT = 64  # samples of the previous frame the model reads with each new one

    def __init__(self):
        from faster_whisper.vad import get_vad_model
        self.session = get_vad_model().session
        self.h = np.zeros((1, 1, 128), dtype=np.float32)
        self.c = np.zeros((1, 1, 128), dtype=np.float32)
        self.context = np.zeros(self.CONTEXT, dtype=np.float32)

    def prob(self, frame: bytes) -> float:
        x = np.frombuffer(frame, dtype=np.int16).astype(np.float32) / 32768.0
        inp = np.concatenate([self.context, x])[None, :]
        out, self.h, self.c = self.session.run(None, {"input": inp, "h": self.h, "c": self.c})
        self.context = x[-self.CONTEXT:]
        return float(out.reshape(-1)[0])


def load_vad():
    try:
        return SileroVad()
    except Exception as e:  # onnxruntime missing or the model file gone: fall back rather than not listen at all
        log(f"[whisper_serve] Silero VAD unavailable ({e}); using the energy fallback.")
        return None


def log(*a):
    print(*a, file=sys.stderr, flush=True)


def is_junk(text: str) -> bool:
    """True if a transcript looks like a hallucination rather than real speech."""
    t = text.strip().lower().strip(" .,!?-—…")
    if not t or not any(c.isalpha() for c in t):
        return True
    if t in HALLUCINATIONS:
        return True
    words = t.split()
    # highly repetitive output (e.g. "okay okay okay …") = hallucination loop
    if len(words) >= 6 and len(set(words)) <= max(2, len(words) // 4):
        return True
    return False


class Segmenter:
    """Frame-by-frame VAD endpointing: accumulate speech, emit an utterance on trailing silence."""

    def __init__(self):
        self.vad = load_vad()
        self.in_speech = False    # VAD hysteresis state (see SPEECH_ON / SPEECH_OFF)
        self.pre_roll = []        # the last few non-speech frames before an utterance starts
        self.buf = bytearray()    # leftover bytes not yet a full frame
        self.utter = bytearray()  # accumulated speech (+ trailing silence)
        self.silence_ms = 0
        self.had_speech = False
        self.utter_ms = 0
        self.speech_ms = 0        # how much of the utterance was actually speech
        self.utterance_id = 0     # bumps on every reset, so a late partial can tell its utterance has ended
        self.extra_ms = 0         # extra silence to wait when the latest partial sounds unfinished

    def _is_speech(self, frame: bytes) -> bool:
        if self.vad is not None:
            p = self.vad.prob(frame)
            self.in_speech = p >= (SPEECH_OFF if self.in_speech else SPEECH_ON)
            return self.in_speech
        arr = np.frombuffer(frame, dtype=np.int16).astype(np.float32)
        return float(np.sqrt(np.mean(arr * arr))) > 500.0  # energy fallback

    def add(self, data: bytes):
        """Feed PCM bytes; return a list of finalized utterance byte-blobs (usually 0 or 1)."""
        self.buf.extend(data)
        out = []
        while len(self.buf) >= FRAME_BYTES:
            frame = bytes(self.buf[:FRAME_BYTES])
            del self.buf[:FRAME_BYTES]
            if self._is_speech(frame):
                if not self.had_speech:
                    for f in self.pre_roll:
                        self.utter.extend(f)
                        self.utter_ms += FRAME_MS
                    self.pre_roll.clear()
                self.utter.extend(frame)
                self.had_speech = True
                self.silence_ms = 0
                self.utter_ms += FRAME_MS
                self.speech_ms += FRAME_MS
            elif not self.had_speech:
                self.pre_roll.append(frame)
                if len(self.pre_roll) > PRE_ROLL_FRAMES:
                    self.pre_roll.pop(0)
            else:
                self.utter.extend(frame)
                self.utter_ms += FRAME_MS
                self.silence_ms += FRAME_MS
                if self.silence_ms >= SILENCE_MS_END + self.extra_ms:
                    if self.speech_ms >= MIN_SPEECH_MS:
                        out.append(bytes(self.utter))
                    self._reset()
            if self.had_speech and self.utter_ms >= MAX_UTTERANCE_MS:
                if self.speech_ms >= MIN_SPEECH_MS:
                    out.append(bytes(self.utter))
                self._reset()
        return out

    def flush(self):
        u = bytes(self.utter) if self.speech_ms >= MIN_SPEECH_MS else None
        self._reset()
        return u

    def _reset(self):
        self.utterance_id += 1
        self.extra_ms = 0
        self.utter = bytearray()
        self.silence_ms = 0
        self.had_speech = False
        self.utter_ms = 0
        self.speech_ms = 0


def transcribe(pcm: bytes) -> str:
    """Partials: quick text only, low-confidence segments dropped."""
    return transcribe_final(pcm, partial=True)["text"]


# How sure Whisper was of a final, from its own scores. avg_logprob is about -0.25 for clear speech and falls to
# -0.5..-1.3 when wind, noise or a cutting-out mic garbles it; a word below LOW_WORD_PROB is one it was guessing at.
UNCLEAR_LOGPROB  = -0.55   # below this the turn is "unclear": the gist is probably there, some words may be wrong
GARBLED_LOGPROB  = -1.0    # below this it is "garbled": mostly guesswork
DROP_LOGPROB     = -1.8    # below this it is noise, not speech
LOW_WORD_PROB    = 0.5
UNCLEAR_LOW_FRAC = 0.25    # this share of guessed words also makes a turn unclear


class CarefulModel:
    """A much bigger Whisper on the Mac's graphics chip, for what was finally said. It hears names and noisy speech far better, and is
    quick enough to finish inside the pause. The small one still follows along while they talk, and does everything until this has loaded."""
    MIN_MEMORY_GB = 24

    def __init__(self, name: str):
        self.name = name
        self.model = None
        self.thread = ThreadPoolExecutor(1)  # MLX wants everything on the thread it was loaded on

    @staticmethod
    def suits_this_machine() -> bool:
        if sys.platform != "darwin" or platform.machine() != "arm64":
            return False
        return os.sysconf("SC_PAGE_SIZE") * os.sysconf("SC_PHYS_PAGES") / 2**30 >= CarefulModel.MIN_MEMORY_GB

    def load(self):
        try:
            from mlx_audio.stt.utils import load_model
            loaded = load_model(self.name)
            self._run(loaded, np.zeros(SAMPLE_RATE, dtype=np.float32))
            self.model = loaded
            log(f"[whisper_serve] careful model ready ({self.name}, graphics chip).")
        except Exception as e:
            log(f"[whisper_serve] careful model unavailable, using the small one for everything: {type(e).__name__}: {e}")

    @staticmethod
    def _run(m, audio):
        return m.generate(audio, language="en", temperature=0.0, condition_on_previous_text=False)

    def transcribe(self, pcm: bytes):
        """The same answer as transcribe_final without its guessed words marked, or None when it can't."""
        try:
            audio = np.frombuffer(pcm, dtype=np.int16).astype(np.float32) / 32768.0
            segments = [SimpleNamespace(**{**s, "words": []}) for s in self._run(self.model, audio).segments or []]
            return judge(segments, DROP_LOGPROB, False)
        except Exception as e:
            log(f"[whisper_serve] careful model failed on this one: {type(e).__name__}: {e}")
            return None


careful = None

# With less than this share of its words heard by both models, a turn is mostly guesswork.
GARBLED_AGREEMENT = 0.4


def compare(heard: dict, small: dict) -> dict:
    """The careful model is sure of itself even when it is wrong, so its own scores say nothing. Where the small one heard another word,
    that word is the doubtful one: noise and unfamiliar names pull the two apart, clear speech doesn't."""
    plain = lambda w: re.sub(r"[^\w']", "", w.lower())
    also = {plain(w) for w in small["text"].split()}
    words = heard["text"].split()
    doubtful = [len(plain(w)) > 2 and plain(w) not in also for w in words]
    if not words or not any(doubtful):
        return heard
    garbled = len(words) > 2 and 1 - sum(doubtful) / len(words) < GARBLED_AGREEMENT
    marked = " ".join(w + ("(?)" if d else "") for w, d in zip(words, doubtful))
    log(f"[whisper_serve] careful: {sum(doubtful)}/{len(words)} words heard differently")
    return {**heard, "clarity": "garbled" if garbled else "unclear", "marked": marked}


def transcribe_final(pcm: bytes, partial: bool = False) -> dict:
    """Returns {"text", "clarity": clear|unclear|garbled, "marked"}: marked is the text with guessed words flagged (?)."""
    audio = np.frombuffer(pcm, dtype=np.int16).astype(np.float32) / 32768.0
    segments, _ = model.transcribe(
        audio,
        language="en",
        beam_size=1,
        vad_filter=False,                  # we already VAD-segment upstream
        temperature=0.0,                   # deterministic; no creative fallbacks
        condition_on_previous_text=False,  # stops "okay okay okay…" runaway loops
        no_speech_threshold=0.6,           # skip segments the model thinks are silence
        log_prob_threshold=-1.0,
        compression_ratio_threshold=2.4,   # drop repetitive/degenerate segments
        word_timestamps=not partial,       # per-word confidence; adds next to nothing on short turns
    )
    return judge(segments, -1.0 if partial else DROP_LOGPROB, partial)


def judge(segments, floor: float, partial: bool) -> dict:
    """Keeps what is speech, and says how sure Whisper was of it."""
    kept = []
    for s in segments:
        if getattr(s, "no_speech_prob", 0.0) > 0.6:
            continue
        if getattr(s, "avg_logprob", 0.0) < floor:
            continue
        if getattr(s, "compression_ratio", 1.0) > 2.4:
            continue
        kept.append(s)
    text = " ".join(s.text.strip() for s in kept).strip()
    if partial or not kept:
        return {"text": text, "clarity": "clear", "marked": text}

    # Weight each segment's score by its length so one short shaky segment doesn't decide a long turn.
    lengths = [max(1, len(s.text)) for s in kept]
    logprob = sum(s.avg_logprob * n for s, n in zip(kept, lengths)) / sum(lengths)
    words = [w for s in kept for w in (s.words or [])]
    low = [w for w in words if w.probability < LOW_WORD_PROB]
    low_frac = len(low) / len(words) if words else 0.0
    if logprob < GARBLED_LOGPROB:
        clarity = "garbled"
    elif logprob < UNCLEAR_LOGPROB or low_frac >= UNCLEAR_LOW_FRAC:
        clarity = "unclear"
    else:
        clarity = "clear"
    marked = text
    if clarity != "clear" and words:
        marked = "".join(w.word + ("(?)" if w.probability < LOW_WORD_PROB else "") for w in words).strip()
    log(f"[whisper_serve] clarity={clarity} logprob={logprob:.2f} guessed={len(low)}/{len(words)}")
    return {"text": text, "clarity": clarity, "marked": marked}


# A pause after "and", "um", "so" or a trailing comma usually isn't the end of the turn; wait this much longer.
UNFINISHED_EXTRA_MS = 600
UNFINISHED_TAIL = re.compile(r"(,|-|\.\.\.|…|\b(and|but|so|or|um+|uh+|er+|like|because|the|a|to|of|with|if|that|my|your|i|is|are|was|were|about|for|from|into|at|when|than|which|who|whose|our|their|his|its|an)\.?)\s*$", re.I)
# No full stop: Whisper heard it as going on, though it often leaves one off short sentences, so this waits less.
NO_FULL_STOP_EXTRA_MS = 400


def extra_wait(text: str) -> int:
    if UNFINISHED_TAIL.search(text):
        return UNFINISHED_EXTRA_MS
    return 0 if text.rstrip().endswith((".", "?", "!")) else NO_FULL_STOP_EXTRA_MS

# This long into a pause the sentence is transcribed as if it had ended. If it has, the text is ready when the pause has lasted long
# enough to be sure, instead of being started then; if they go on talking it is thrown away.
EARLY_FINAL_MS = 128

PARTIAL_EVERY_MS = 500  # re-transcribe the growing utterance this often, so Ari can start on it before it ends


async def handle(ws, *_):
    seg = Segmenter()
    loop = asyncio.get_event_loop()
    partial = {"task": None, "at_ms": 0}
    early = {"task": None, "uid": -1, "speech_ms": -1}

    async def send_partial(pcm: bytes, uid: int):
        text = await loop.run_in_executor(None, transcribe, pcm)
        # Never send a partial once its utterance has been finalised — it would arrive after the final.
        if text and uid == seg.utterance_id and not is_junk(text):
            seg.extra_ms = extra_wait(text)
            await ws.send(json.dumps({"type": "partial", "text": text}))

    async def final_text(pcm: bytes) -> dict:
        if careful is not None and careful.model is not None:
            r, small = await asyncio.gather(loop.run_in_executor(careful.thread, careful.transcribe, pcm), loop.run_in_executor(None, transcribe_final, pcm))
            return small if r is None else compare(r, small)
        return await loop.run_in_executor(None, transcribe_final, pcm)

    async def transcribe_early(pcm: bytes, uid: int, speech_ms: int):
        r = await final_text(pcm)
        # Still the same pause: the whole sentence says better than the last partial whether it sounds finished.
        if r["text"] and uid == seg.utterance_id and speech_ms == seg.speech_ms and not is_junk(r["text"]):
            seg.extra_ms = extra_wait(r["text"])
            await ws.send(json.dumps({"type": "partial", "text": r["text"], "paused": True}))
        return r

    async def send_final(pcm: bytes, uid: int, speech_ms: int):
        if early["task"] is not None and early["uid"] == uid and early["speech_ms"] == speech_ms:
            r = await early["task"]
        else:
            r = await final_text(pcm)
        if r["text"] and not is_junk(r["text"]):
            log(f'[whisper_serve] transcript: "{r["text"]}"')
            await ws.send(json.dumps({"type": "final", **r}))
        elif r["text"]:
            log(f'[whisper_serve] dropped (hallucination): "{r["text"]}"')

    try:
        async for msg in ws:
            if isinstance(msg, (bytes, bytearray)):
                uid, speech_ms = seg.utterance_id, seg.speech_ms
                finals = seg.add(bytes(msg))
                if partial.get("uid") != seg.utterance_id:
                    partial["uid"], partial["at_ms"] = seg.utterance_id, 0
                if not finals and seg.silence_ms >= EARLY_FINAL_MS and seg.speech_ms >= MIN_SPEECH_MS \
                        and (early["uid"], early["speech_ms"]) != (seg.utterance_id, seg.speech_ms):
                    early.update(uid=seg.utterance_id, speech_ms=seg.speech_ms,
                                 task=asyncio.ensure_future(transcribe_early(bytes(seg.utter), seg.utterance_id, seg.speech_ms)))
                # Not during a pause, where it would only hold up the one above.
                if not finals and seg.had_speech and seg.silence_ms == 0 and seg.speech_ms >= MIN_SPEECH_MS \
                        and seg.utter_ms - partial["at_ms"] >= PARTIAL_EVERY_MS \
                        and (partial["task"] is None or partial["task"].done()):
                    partial["at_ms"] = seg.utter_ms
                    partial["task"] = asyncio.ensure_future(send_partial(bytes(seg.utter), seg.utterance_id))
                for utter in finals:
                    await send_final(utter, uid, speech_ms)
            else:
                try:
                    obj = json.loads(msg)
                except Exception:
                    continue
                if obj.get("type") == "end":
                    uid, speech_ms = seg.utterance_id, seg.speech_ms
                    u = seg.flush()
                    if u:
                        await send_final(u, uid, speech_ms)
    except websockets.ConnectionClosed:
        pass


async def main(port: int):
    async with websockets.serve(handle, "127.0.0.1", port, max_size=None):
        log(f"[whisper_serve] listening on ws://127.0.0.1:{port}/ws  (vad={'silero' if load_vad() else 'energy'})")
        await asyncio.Future()


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, default=8123)
    ap.add_argument("--model", default="base.en")
    ap.add_argument("--device", default="cpu")           # CTranslate2 has no MPS; CPU int8 is the portable path
    ap.add_argument("--compute-type", default="int8")
    ap.add_argument("--cpu-threads", type=int, default=6)  # main speed knob for CPU decoding
    ap.add_argument("--silence-ms", type=int, default=800)  # trailing silence that ends an utterance
    ap.add_argument("--careful-model", default="")       # used for finished sentences on an Apple silicon Mac; empty turns it off
    args = ap.parse_args()

    SILENCE_MS_END = args.silence_ms

    log(f"[whisper_serve] loading model {args.model} ({args.device}/{args.compute_type}, {args.cpu_threads} threads)...")
    model = WhisperModel(args.model, device=args.device, compute_type=args.compute_type, cpu_threads=args.cpu_threads)
    # Warm up so the first real utterance isn't a cold-start (graph/kernels get compiled here instead).
    try:
        list(model.transcribe(np.zeros(SAMPLE_RATE, dtype=np.float32), language="en", beam_size=1)[0])
    except Exception:
        pass
    if args.careful_model and CarefulModel.suits_this_machine():
        careful = CarefulModel(args.careful_model)
        careful.thread.submit(careful.load)
    log(f"[whisper_serve] model ready (silence gate {SILENCE_MS_END}ms).")
    asyncio.run(main(args.port))
