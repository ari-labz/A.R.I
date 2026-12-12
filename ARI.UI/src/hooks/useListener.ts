
import { HUD_BANDS } from "ari-hud"

export type ListenerEventType = "ready" | "partial" | "attending" | "transcript" | "thinking" | "speaking" | "say" | "filler" | "done" | "played" | "hangup" | "error"

export interface ListenerEvent {
    type: ListenerEventType
    text?: string
    addressed?: boolean
    // On done: false when she chose to stay quiet.
    spoke?: boolean
    message?: string
}

export interface ListenerHandle {
    stop: () => void
    // The mic keeps running so unmuting is instant.
    setMuted: (muted: boolean) => void
}

// Voice energy lives around 80 Hz to 6 kHz.
const BAND_EDGES_HZ = [50, 200, 500, 1200, 3000, 8000]

function clampToInt16(f: number): number {
    const s = Math.max(-1, Math.min(1, f))
    return s < 0 ? s * 0x8000 : s * 0x7fff
}

function downsampleToInt16(input: Float32Array, inRate: number): ArrayBuffer {
    const outRate = 16000
    if (inRate === outRate) {
        const out = new Int16Array(input.length)
        for (let i = 0; i < input.length; i++) out[i] = clampToInt16(input[i])
        return out.buffer
    }
    const ratio = inRate / outRate
    const outLen = Math.floor(input.length / ratio)
    const out = new Int16Array(outLen)
    for (let i = 0; i < outLen; i++) out[i] = clampToInt16(input[Math.floor(i * ratio)])
    return out.buffer
}

function computeBands(freq: Uint8Array, sampleRate: number, fftSize: number, out: number[]): void {
    const binHz = sampleRate / fftSize
    for (let b = 0; b < HUD_BANDS; b++) {
        const i0 = Math.max(0, Math.floor(BAND_EDGES_HZ[b] / binHz))
        const i1 = Math.min(freq.length - 1, Math.ceil(BAND_EDGES_HZ[b + 1] / binHz))
        let sum = 0, n = 0
        for (let i = i0; i <= i1; i++) {
            sum += freq[i]
            n++
        }
        const avg = n > 0 ? sum / n / 255 : 0
        // Gamma and gain so quiet speech still registers.
        out[b] = Math.min(1, Math.pow(avg, 0.85) * 1.5)
    }
}

export async function startListening(
    threadKey: string,
    onEvent: (e: ListenerEvent) => void,
    levels?: { current: number[] },
    mic?: { current: number },
): Promise<ListenerHandle> {
    const wsProto = location.protocol === "https:" ? "wss" : "ws"
    const ws = new WebSocket(`${wsProto}://${location.host}/api/v1/listener/stream?source=web&threadKey=${encodeURIComponent(threadKey)}`)
    ws.binaryType = "arraybuffer"

    const stream = await navigator.mediaDevices.getUserMedia({
        audio: { channelCount: 1, echoCancellation: true, noiseSuppression: true, autoGainControl: true },
    })
    const ctx = new AudioContext()
    // Safari creates the context suspended outside a click.
    const resume = () => { if (ctx.state === "suspended") ctx.resume().catch(() => { /* retried on next gesture */ }) }
    resume()
    document.addEventListener("pointerdown", resume)
    document.addEventListener("keydown", resume)
    const source = ctx.createMediaStreamSource(stream)
    const processor = ctx.createScriptProcessor(4096, 1, 1)
    const inRate = ctx.sampleRate

    let muted = false
    processor.onaudioprocess = ev => {
        const input = ev.inputBuffer.getChannelData(0)
        if (mic) {
            let sum = 0
            for (let i = 0; i < input.length; i++) sum += input[i] * input[i]
            mic.current = muted ? 0 : Math.min(1, Math.sqrt(sum / input.length) * 6)
        }
        if (muted || ws.readyState !== WebSocket.OPEN) return
        const pcm = downsampleToInt16(input, inRate)
        if (pcm.byteLength) ws.send(pcm)
    }
    source.connect(processor)
    // Needed for the processor to run; it emits no audio itself.
    processor.connect(ctx.destination)

    // So the HUD reacts to her voice, not the mic.
    const analyser = ctx.createAnalyser()
    analyser.fftSize = 1024
    analyser.smoothingTimeConstant = 0.75
    analyser.connect(ctx.destination)
    const freq = new Uint8Array(analyser.frequencyBinCount)
    let rafId = 0
    const tick = () => {
        analyser.getByteFrequencyData(freq)
        if (levels) computeBands(freq, ctx.sampleRate, analyser.fftSize, levels.current)
        rafId = requestAnimationFrame(tick)
    }
    rafId = requestAnimationFrame(tick)

    // One frame per sentence, played back to back.
    let nextStart = 0
    const active = new Set<AudioBufferSourceNode>()
    let playChain: Promise<void> = Promise.resolve()
    let replyDone = false
    // Her reply's own chunks, fillers left out, so cutting in can be placed at the word they heard.
    let replyChunks: { start: number; end: number }[] = []
    let nextIsFiller = false
    let hangUpWhenQuiet = false
    const tell = (msg: object) => { if (ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify(msg)) }
    const checkPlayed = () => {
        if (active.size > 0) return
        if (replyDone) {
            replyDone = false
            tell({ type: "played" })
            onEvent({ type: "played" })
        }
        if (hangUpWhenQuiet) {
            hangUpWhenQuiet = false
            onEvent({ type: "hangup" })
        }
    }
    const reportCutIn = () => {
        const now = ctx.currentTime
        const at = replyChunks.filter(c => c.start <= now).length - 1
        if (at < 0) return
        const { start, end } = replyChunks[at]
        tell({ type: "interrupted", chunk: at, part: Math.min(1, (now - start) / Math.max(0.01, end - start)) })
        replyChunks = []
    }

    const playWav = (data: ArrayBuffer, filler: boolean) => {
        playChain = playChain.then(async () => {
            const buf = await ctx.decodeAudioData(data.slice(0))
            const src = ctx.createBufferSource()
            src.buffer = buf
            // Analyser then destination: audible and analysed.
            src.connect(analyser)
            const start = Math.max(ctx.currentTime + 0.02, nextStart)
            src.start(start)
            nextStart = start + buf.duration
            if (!filler) replyChunks.push({ start, end: nextStart })
            active.add(src)
            src.onended = () => {
                active.delete(src)
                checkPlayed()
            }
        }).catch(() => { /* skip undecodable frame */ })
    }
    const flushAudio = () => {
        active.forEach(s => { try { s.stop() } catch { /* ignore */ } })
        active.clear()
        nextStart = ctx.currentTime
    }

    // Two soft notes the moment her ears close, so a pause never feels like she missed it.
    const heardTone = () => {
        [660, 880].forEach((hz, i) => {
            const osc = ctx.createOscillator(), vol = ctx.createGain()
            const at = ctx.currentTime + i * 0.07
            osc.frequency.value = hz
            vol.gain.setValueAtTime(0, at)
            vol.gain.linearRampToValueAtTime(0.05, at + 0.015)
            vol.gain.exponentialRampToValueAtTime(0.0001, at + 0.14)
            osc.connect(vol).connect(ctx.destination)
            osc.start(at)
            osc.stop(at + 0.15)
        })
    }

    ws.onmessage = e => {
        // Binary is audio.
        if (typeof e.data !== "string") {
            playWav(e.data as ArrayBuffer, nextIsFiller)
            nextIsFiller = false
            return
        }
        try {
            const evt = JSON.parse(e.data)
            // A new turn supersedes queued speech.
            if (evt.type === "thinking") { flushAudio(); replyDone = false; replyChunks = [] }
            if (evt.type === "filler") nextIsFiller = true
            if (evt.type === "transcript" && evt.addressed) heardTone()
            // Short backchannels don't count as barging in.
            if (evt.type === "partial" && active.size > 0 && String(evt.text ?? "").trim().split(/\s+/).length >= 3) {
                reportCutIn()
                flushAudio()
            }
            if (evt.type === "hangup") { hangUpWhenQuiet = true; void playChain.then(checkPlayed); return }
            onEvent(evt)
            if (evt.type === "done") { replyDone = true; void playChain.then(checkPlayed) }
        } catch { /* ignore */ }
    }

    let stopped = false
    const stop = () => {
        if (stopped) return
        stopped = true
        cancelAnimationFrame(rafId)
        document.removeEventListener("pointerdown", resume)
        document.removeEventListener("keydown", resume)
        if (levels) levels.current.fill(0)
        if (mic) mic.current = 0
        flushAudio()
        try { processor.disconnect(); source.disconnect() } catch { /* ignore */ }
        stream.getTracks().forEach(t => t.stop())
        void ctx.close().catch(() => {})
        try {
            if (ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify({ type: "end" }))
            ws.close()
        } catch { /* ignore */ }
    }

    return { stop, setMuted: m => { muted = m } }
}
