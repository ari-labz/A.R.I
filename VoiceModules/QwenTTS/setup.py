"""QwenTTS voice module installer.

Creates a Python venv and installs the speech library. The voice itself (model and speaker sample) lives in the voice's
own folder, so nothing else is downloaded. Idempotent: skips work already done.

Usage:
    python setup.py install
"""

import argparse
import os
import platform
import subprocess
import sys

MODULE_DIR = os.path.dirname(os.path.abspath(__file__))
VENV_DIR = os.path.join(MODULE_DIR, "venv")
VENV_PYTHON = os.path.join(VENV_DIR, "bin", "python")
DEPS_VERSION = 1
STAMP = os.path.join(VENV_DIR, ".ari_deps_version")

PACKAGES = ["mlx==0.32.5", "mlx-audio==0.6.5", "mlx-lm==0.32.2", "transformers==5.27.1", "numpy==2.3.5", "soundfile>=0.13.0,<1", "flask>=3,<4"]


def _run(cmd, label):
    print(f"[setup] {label}...", flush=True)
    r = subprocess.run(cmd, cwd=MODULE_DIR, capture_output=True, text=True)
    if r.returncode != 0:
        sys.stderr.write(r.stdout[-2000:] + r.stderr[-4000:] + "\n")
        raise RuntimeError(f"{label} failed (exit {r.returncode})")


def install():
    if sys.platform != "darwin" or platform.machine() != "arm64":
        raise RuntimeError("QwenTTS runs on Apple silicon Macs only.")
    if not os.path.exists(VENV_PYTHON):
        _run([sys.executable, "-m", "venv", VENV_DIR], "Creating venv")
    if os.path.exists(STAMP) and open(STAMP).read().strip() == str(DEPS_VERSION):
        print("[setup] Dependencies already installed.", flush=True)
    else:
        _run([VENV_PYTHON, "-m", "pip", "install", "-q", "--upgrade", "pip"], "Upgrading pip")
        _run([VENV_PYTHON, "-m", "pip", "install", "-q", *PACKAGES], "Installing dependencies")
        with open(STAMP, "w") as f:
            f.write(str(DEPS_VERSION))
    print("[setup] QwenTTS ready.", flush=True)


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("command", choices=["install"])
    p.add_argument("--module-dir", help="Accepted for ARI's installer; the module always installs next to this file.")
    p.parse_args()
    install()
