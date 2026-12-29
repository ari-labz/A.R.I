<img width="1810" height="869" alt="A·R·I" src="https://github.com/user-attachments/assets/d0743f8e-5a59-4db1-b10c-ee1824aebfbf" />

A·R·I is a self-hosted AI assistant with long-term memory, voice and its own tools. It runs on your hardware, and everything between your devices and your server is end-to-end encrypted.

Use it from the [desktop app](https://github.com/ari-labz/A.R.I-Desktop), your phone or any browser. The language model is a replaceable part: memory, personality and tools live outside it, so changing models doesn't mean starting again.

## Features

- **Private by design.** Models, memory and conversations stay on your machine. No subscription, no tracking.
- **Long-term memory.** Facts, people and events are saved as linked markdown notes, which you can read and edit in Obsidian.
- **Coding.** Explores a project, proposes a plan, then makes the changes once you approve.
- **Voice calls.** Talk hands-free, interrupt mid-sentence, and make a voice from a single clip.
- **Its own browser.** Watch it work, or take over at any time.
- **Tools.** Files, shell, git, documents, reminders and more. Risky commands ask first.
- **Plugins.** Discord, GitHub, web search, ComfyUI image generation and others install from a built-in catalog. MCP servers work too.
- **Several models at once.** Give each agent its own, such as a small fast model for memory and a larger one for replies.

## Requirements

Runs on Windows, macOS and Linux. Graphics memory (or unified memory on a Mac) decides which models you can use:

| Memory | Suggested model |
|---|---|
| 8 to 12 GB | Around 9B parameters |
| 16 to 24 GB | A mid-size model |
| 32 GB or more | Qwen 27B or 35B-A3B (recommended) |

Any GGUF model works, through llama.cpp.

## Install

- **Windows, macOS or Linux desktop:** download the [installer](https://github.com/ari-labz/Installer/releases) and choose **Server**.
- **Linux server:** use Docker, with an NVIDIA, AMD or Intel GPU, or none.

**[Full installation guide](https://github.com/ari-labz/A.R.I/wiki/Installation)**, including Docker setup and the "unverified app" warning.

## Good to know

A·R·I is a personal project under active development. Local models are slower and less capable than the largest hosted ones, so expect a useful assistant rather than a frontier model.

Questions and bug reports are welcome in [Issues](https://github.com/ari-labz/A.R.I/issues).

## License

[GNU AGPL v3](LICENSE) with [additional terms](ADDITIONAL-TERMS.md) that protect credit. You can use, change and share it. If you publish or host your own version, keep it open source and visibly credit the original. Please fork rather than re-upload. Plugins built against `ARI.Sdk` can use any licence.

A·R·I builds on llama.cpp, Whisper, StyleTTS2 and more: see [THIRD_PARTY.md](THIRD_PARTY.md).

Created by [Xywren](https://github.com/Xywren).
