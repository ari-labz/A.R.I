import { useEffect, useRef, useState } from "react"
import { apiFetch } from "../auth"
import type { BrowserSession } from "../hooks/useBrowserSession"


const RESIZE_DELAY_MS = 250
// The stream sends a frame whenever the page changes; the poll is only the fallback when it can't connect.
const FALLBACK_POLL_MS    = 700
const RECONNECT_MS        = 1000
const SCROLL_BATCH_MS     = 30
// A touch that moves less than this is a tap, not a drag.
const TAP_SLOP_PX         = 8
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
    const [full, setFull] = useState(false)
    const imgRef = useRef<HTMLImageElement>(null)
    const viewRef = useRef<HTMLDivElement>(null)
    const typeRef = useRef<HTMLInputElement>(null)
    const touchRef = useRef<{ id: number; x: number; y: number; lastY: number; moved: boolean } | null>(null)
    const scrollRef = useRef<{ x: number; y: number; deltaY: number; timer?: ReturnType<typeof setTimeout> }>({ x: 0, y: 0, deltaY: 0 })

    useEffect(() => { setShot(null) }, [base])

    // Only while the pane is on screen.
    useEffect(() => {
        if (!base || !status.open || hidden) return
        let stop = false
        let es: EventSource | null = null
        let poll: ReturnType<typeof setInterval> | undefined
        let retry: ReturnType<typeof setTimeout> | undefined
        const grab = async () => {
            try {
                const r = await apiFetch(base + "/screen")
                if (!r.ok || stop) return
                const next = URL.createObjectURL(await r.blob())
                setShot(prev => {
                    if (prev?.startsWith("blob:")) URL.revokeObjectURL(prev)
                    return next
                })
            } catch { /* try again */ }
        }
        const connect = () => {
            if (stop) return
            es = new EventSource(base + "/stream")
            es.onmessage = e => {
                clearInterval(poll)
                poll = undefined
                setShot(prev => {
                    if (prev?.startsWith("blob:")) URL.revokeObjectURL(prev)
                    return "data:image/jpeg;base64," + e.data
                })
            }
            // A tab switch or a dropped connection ends the stream; polling covers the gap until it is back.
            es.onerror = () => {
                es?.close()
                if (!poll) poll = setInterval(grab, FALLBACK_POLL_MS)
                retry = setTimeout(connect, RECONNECT_MS)
            }
        }
        grab()
        connect()
        return () => {
            stop = true
            es?.close()
            clearInterval(poll)
            clearTimeout(retry)
        }
    }, [base, status.open, hidden])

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

    const send = (body: object) => apiFetch(base + "/input", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) }).catch(() => {})

    // Wheel and drag events arrive faster than a round trip, so they are added up and sent together.
    function scroll(at: { clientX: number; clientY: number }, deltaY: number) {
        const p = point(at)
        const batch = scrollRef.current
        batch.x = p.x
        batch.y = p.y
        batch.deltaY += deltaY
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

    // A tap clicks; a finger dragged across the page scrolls it, the way it would on the phone itself.
    function onPointerDown(e: React.PointerEvent) {
        touchRef.current = { id: e.pointerId, x: e.clientX, y: e.clientY, lastY: e.clientY, moved: false }
    }

    function onPointerMove(e: React.PointerEvent) {
        const t = touchRef.current
        if (!t || t.id !== e.pointerId || e.pointerType === "mouse") return
        if (Math.hypot(e.clientX - t.x, e.clientY - t.y) > TAP_SLOP_PX) t.moved = true
        if (!t.moved) return
        scroll(e, t.lastY - e.clientY)
        t.lastY = e.clientY
    }

    function onPointerUp(e: React.PointerEvent) {
        const t = touchRef.current
        touchRef.current = null
        if (!t || t.id !== e.pointerId || t.moved) return
        // The hidden field brings up the phone's keyboard, so a tapped text box can be typed in.
        if (e.pointerType === "mouse") viewRef.current?.focus()
        else typeRef.current?.focus()
        const p = point(e)
        send({ kind: "click", x: p.x, y: p.y })
    }

    function onTypeInput(e: React.FormEvent<HTMLInputElement>) {
        const text = e.currentTarget.value
        e.currentTarget.value = ""
        if (text) send({ kind: "type", text })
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
        <div id="browser-pane" className={`${status.waiting ? "waiting" : ""} ${full ? "full" : ""}`.trim()}>
            {full && (
                <div className="bp-full-banner">
                    <span>Ari's browser · full screen</span>
                    <button onClick={() => setFull(false)}>Exit full screen</button>
                </div>
            )}
            <div className="bp-bar">
                <span className="bp-url" title={url}>{url || "Ari's browser"}</span>
                <form onSubmit={e => { e.preventDefault(); if (address.trim()) { send({ kind: "navigate", text: address.trim() }); setAddress("") } }}>
                    <input value={address} onChange={e => setAddress(e.target.value)} placeholder="Go to…" spellCheck={false} />
                </form>
                {!full && <button onClick={() => setFull(true)} title="Full screen">⤢</button>}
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
                 onWheel={e => scroll(e, e.deltaY)}>
                {shot ? <img ref={imgRef} src={shot} alt="Ari's browser" draggable={false}
                            onPointerDown={onPointerDown} onPointerMove={onPointerMove} onPointerUp={onPointerUp}
                            onPointerCancel={() => { touchRef.current = null }} />
                      : <div className="bp-loading">Loading…</div>}
                <input ref={typeRef} className="bp-type" aria-hidden="true" autoCapitalize="off" autoCorrect="off"
                       onInput={onTypeInput} onKeyDown={onKeyDown} />
            </div>
        </div>
    )
}
