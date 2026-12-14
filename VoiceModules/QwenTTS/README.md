# QwenTTS

ARI voice module for [Qwen3-TTS](https://github.com/QwenLM/Qwen3-TTS) (Apache 2.0), run on Apple silicon through [mlx-audio](https://github.com/Blaizzy/mlx-audio).

It speaks directly in a trained voice and sends sound while the rest of the sentence is still being made.

A voice folder (`Voices/QwenTTS/<name>/`) holds the trained model (`config.json`, `model.safetensors`, `speech_tokenizer/`, tokenizer files) and `speaker.wav`, a few seconds of the speaker at 24 kHz. Both the 0.6B and 1.7B sizes work.
