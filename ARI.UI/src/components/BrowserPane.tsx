import { useEffect, useRef, useState } from "react"
import { apiFetch } from "../auth"
import type { BrowserSession } from "../hooks/useBrowserSession"


const RESIZE_DELAY_MS = 250
// Polls quickly for a moment after any input, so a click or scroll shows its result straight away.
const IDLE_POLL_MS        = 1200
const WAITING_POLL_MS     = 700
const ACTIVE_POLL_MS      = 250
const ACTIVE_FOR_MS       = 3000
const AFTER_INPUT_MS      = 120
const SCROLL_BATCH_MS     = 60
const SCALE = Math.min(2, Math.max(1, window.devicePixelRatio || 1))

export function BrowserButton({ session }: { session: BrowserSession }) {
    const { status, hidden } = session
    if (!status.open) return null
    const tabs = status.tabs?.length ?? 1
    return (
        <button id="browser-btn" className={`${status.waiting ? "waiting" : ""} ${hidden ? "" : "on"}`.trim()} onClick={session.toggle}
                title={hidden ? "Show Ari's browser" : "Hide Ari's browser"}>
            <span className="bb-dot" aria-hidden="true" />
            <span>Browser</span>
            <span className="bb-sub">· {status.waiting ? "needs you" : `${tabs} tab${tabs === 1 ? "" : "s"}`}</span>
        </button>
    )
}

export function BrowserNeedsYou({ session }: { session: BrowserSession }) {
    const { status, hidden } = session
    if (!status.open || !status.waiting || !hidden) return null
    return (
        <div id="browser-need">
            <span>{status.prompt || "Ari needs you to do something in the browser."}</span>
            <button onClick={session.show}>Open browser</button>
        </div>
    )
}

export default function BrowserPane({ session }: { session: BrowserSession }) {
    const { base, status, hidden } = session
    const [shot, setShot] = useState<string | null>(null)
    const [address, setAddress] = useState("")
    const imgRef = useRef<HTMLImageElement>(null)
    const viewRef = useRef<HTMLDivElement>(null)
    const grabRef = useRef<() => void>(() => {})
    const lastInputRef = useRef(0)
    const scrollRef = useRef<{ x: number; y: number; deltaY: number; timer?: ReturnType<typeof setTimeout> }>({ x: 0, y: 0, deltaY: 0 })

    useEffect(() => { setShot(null) }, [base])

    // Only while the pane is on screen.
    useEffect(() => {
        if (!base || !status.open || hidden) return
        let stop = false
        const grab = async () => {
            try {
                const r = await apiFetch(base + "/screen")
                if (!r.ok || stop) return
                const next = URL.createObjectURL(await r.blob())
                setShot(prev => {
                    if (prev) URL.revokeObjectURL(prev)
                    return next
                })
            } catch { /* try again */ }
        }
        grabRef.current = grab
        let timer: ReturnType<typeof setTimeout>
        const loop = async () => {
            await grab()
            if (stop) return
            const active = Date.now() - lastInputRef.current < ACTIVE_FOR_MS
            timer = setTimeout(loop, active ? ACTIVE_POLL_MS : status.waiting ? WAITING_POLL_MS : IDLE_POLL_MS)
        }
        loop()
        return () => {
            stop = true
            clearTimeout(timer)
            grabRef.current = () => {}
        }
    }, [base, status.open, status.waiting, hidden])

    // So the picture fills it with no empty strip.
    useEffect(() => {
        const view = viewRef.current
        if (!view || !base || !status.open || hidden) return
        let timer: ReturnType<typeof setTimeout> | undefined
        const report = () => {
            clearTimeout(timer)
            timer = setTimeout(() => {
                const { width, height } = view.getBoundingClientRect()
                if (width > 0 && height > 0) apiFetch(base + "/size", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ width: Math.round(width), height: Math.round(height), scale: SCALE }) }).catch(() => {})
            }, RESIZE_DELAY_MS)
        }
        const observer = new ResizeObserver(report)
        observer.observe(view)
        report()
        return () => {
            clearTimeout(timer)
            observer.disconnect()
        }
    }, [base, status.open, hidden])

    if (!base || !status.open || hidden) return null
    const url = status.tabs?.[status.active ?? 0] ?? ""

    const send = async (body: object) => {
        lastInputRef.current = Date.now()
        await apiFetch(base + "/input", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) }).catch(() => {})
        setTimeout(() => grabRef.current(), AFTER_INPUT_MS)
    }

    // Wheel events arrive faster than a round trip, so they are added up and sent together.
    function onWheel(e: React.WheelEvent) {
        const p = point(e)
        const batch = scrollRef.current
        batch.x = p.x
        batch.y = p.y
        batch.deltaY += e.deltaY
        if (batch.timer) return
        batch.timer = setTimeout(() => {
            send({ kind: "scroll", x: batch.x, y: batch.y, deltaY: batch.deltaY })
            batch.deltaY = 0
            batch.timer = undefined
        }, SCROLL_BATCH_MS)
    }

    function point(e: { clientX: number; clientY: number }) {
        const img = imgRef.current!, r = img.getBoundingClientRect()
        // Drawn top left, as large as fits; the picture is SCALE times the page's own size.
        const scale = Math.min(r.width / img.naturalWidth, r.height / img.naturalHeight) * SCALE
        return { x: (e.clientX - r.left) / scale, y: (e.clientY - r.top) / scale }
    }

    function onKeyDown(e: React.KeyboardEvent) {
        if (e.metaKey || e.ctrlKey) return
        if (e.key.length === 1) {
            e.preventDefault()
            send({ kind: "type", text: e.key })
        }
        else if (["Enter", "Backspace", "Tab", "Escape", "ArrowUp", "ArrowDown", "ArrowLeft", "ArrowRight", "Delete"].includes(e.key)) {
            e.preventDefault()
            send({ kind: "key", text: e.key })
        }
    }

    function onPaste(e: React.ClipboardEvent) {
        const text = e.clipboardData.getData("text")
        if (text) {
            e.preventDefault()
            send({ kind: "type", text })
        }
    }

    return (
        <div id="browser-pane" className={status.waiting ? "waiting" : ""}>
            <div className="bp-bar">
                <span className="bp-url" title={url}>{url || "Ari's browser"}</span>
                <form onSubmit={e => { e.preventDefault(); if (address.trim()) { send({ kind: "navigate", text: address.trim() }); setAddress("") } }}>
                    <input value={address} onChange={e => setAddress(e.target.value)} placeholder="Go to…" spellCheck={false} />
                </form>
                <button onClick={() => session.setHidden(true)} title="Hide (the Browser button in the header brings it back)">Hide ›</button>
                <button onClick={() => apiFetch(base + "/close", { method: "POST" })} title="Close the browser">×</button>
            </div>
            {status.waiting && (
                <div className="bp-ask">
                    <span>{status.prompt || "Ari needs you to do something in the page."}</span>
                    <button onClick={() => apiFetch(base + "/done", { method: "POST" })}>Done</button>
                </div>
            )}
            <div ref={viewRef} className="bp-view" tabIndex={0} onKeyDown={onKeyDown} onPaste={onPaste}
                 onWheel={onWheel}>
                {shot ? <img ref={imgRef} src={shot} alt="Ari's browser" draggable={false}
                            onClick={e => { (e.currentTarget.parentElement as HTMLElement).focus(); const p = point(e); send({ kind: "click", x: p.x, y: p.y }) }} />
                      : <div className="bp-loading">Loading…</div>}
            </div>
        </div>
    )
}
