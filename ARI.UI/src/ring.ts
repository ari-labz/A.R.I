// The ringing of an incoming call: two notes, then a pause, until stopped. Returns what stops it.
export function startRinging(): () => void {
    let ctx: AudioContext
    try { ctx = new AudioContext() } catch { return () => { /* no sound here; the screen still shows the call */ } }
    const burst = () => {
        if (ctx.state === "suspended") ctx.resume().catch(() => { /* needs a tap first */ })
        for (const [i, hz] of [587, 784, 587, 784].entries()) {
            const osc = ctx.createOscillator(), vol = ctx.createGain()
            const at = ctx.currentTime + i * 0.22
            osc.frequency.value = hz
            vol.gain.setValueAtTime(0, at)
            vol.gain.linearRampToValueAtTime(0.14, at + 0.02)
            vol.gain.exponentialRampToValueAtTime(0.0001, at + 0.2)
            osc.connect(vol).connect(ctx.destination)
            osc.start(at)
            osc.stop(at + 0.21)
        }
        navigator.vibrate?.([400, 200, 400])
    }
    burst()
    const timer = setInterval(burst, 2500)
    return () => {
        clearInterval(timer)
        navigator.vibrate?.(0)
        ctx.close().catch(() => { /* already closed */ })
    }
}

// Not sealed, so it must never carry more than the call's own secret. False when the call is already over.
export async function reportCall(token: string, state: "shown" | "answered" | "declined"): Promise<boolean> {
    try {
        const res = await fetch("/api/v1/calls/state", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ token, state }) })
        return res.ok
    } catch { return false }
}
