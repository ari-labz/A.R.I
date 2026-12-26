import { useEffect, useRef, useState } from "react"
import { apiFetch } from "../auth"
import type { BrowserSession } from "../hooks/useBrowserSession"


const RESIZE_DELAY_MS = 250
// The stream sends a frame whenever the page changes; the poll is only the fallback when it can't connect.
const FALLBACK_POLL_MS    = 700
const RECONNECT_MS        = 1000
const SCROLL_BATCH_MS     = 30
const DRAG_BATCH_MS       = 40
const DOUBLE_CLICK_MS     = 450
// A touch that moves less than this is a tap, not a drag.
const TAP_SLOP_PX         = 8
// Always in the hidden field, so a phone's backspace has something to delete and is noticed.
const PAD = "\u200b"
const TOUCH = window.matchMedia("(pointer: coarse)").matches
const SCALE = Math.min(2, Math.max(1, window.devicePixelRatio || 1))

function siteName(url: string): string {
    try {
        const u = new URL(url)
        return u.protocol === "file:" ? u.pathname.split("/").pop() || "File" : u.hostname.replace(/^www\./, "") || "New tab"
    } catch { return "New tab" }
}

// Tabs she has open, then the pages she only read; clicking one of those opens it.
function TabStrip({ session, onPicked }: { session: BrowserSession; onPicked: () => void }) {
    const { base, status } = session
    const tabs = status.tabs ?? [], read = status.read ?? [], shown = status.shown ?? status.active ?? 0
    const currentRef = useRef<HTMLDivElement>(null)
    useEffect(() => { currentRef.current?.scrollIntoView({ block: "nearest", inline: "nearest" }) }, [shown])
    if (tabs.length + read.length < 2) return null

    async function pick(body: object) {
        await apiFetch(base + "/tab", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) }).catch(() => {})
        await session.refresh()
        onPicked()
    }

    return (
        <div className="bp-tabs">
            {tabs.map((url, i) => (
                <div key={i + url} ref={i === shown ? currentRef : undefined} className={`bp-tab${i === shown ? " on" : ""}`}>
                    <button onClick={() => pick({ index: i })} title={url} aria-current={i === shown}>{siteName(url)}</button>
                    <button className="bp-tab-x" onClick={() => pick({ index: i, close: true })} aria-label={`Close ${siteName(url)}`}>×</button>
                </div>
            ))}
            {read.map(url => (
                <div key={url} className="bp-tab read">
                    <button onClick={() => pick({ url })} title={`Ari read this page: ${url}`}>{siteName(url)}</button>
                </div>
            ))}
        </div>
    )
}

export function BrowserButton({ session }: { session: BrowserSession }) {
    const { status, hidden } = session
    if (!status.open) return null
    const tabs = (status.tabs?.length ?? 1) + (status.read?.length ?? 0)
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
    const [picked, setPicked] = useState(0)
    const imgRef = useRef<HTMLImageElement>(null)
    const viewRef = useRef<HTMLDivElement>(null)
    const typeRef = useRef<HTMLInputElement>(null)
    const touchRef = useRef<{ id: number; x: number; y: number; lastY: number; moved: boolean } | null>(null)
    const typedRef = useRef(PAD)
    // The text selected in the page, kept here because the clipboard can only be written the moment copy is pressed.
    const selectedRef = useRef("")
    const mouseRef = useRef<{ down: boolean; x: number; y: number; at: number; count: number; timer?: ReturnType<typeof setTimeout> }>({ down: false, x: 0, y: 0, at: 0, count: 0 })
    const queueRef = useRef<Promise<unknown>>(Promise.resolve())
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
    }, [base, status.open, hidden, status.shown, picked])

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
    const url = status.tabs?.[status.shown ?? status.active ?? 0] ?? ""

    // One at a time: letters sent side by side can arrive out of order.
    function send(body: object): Promise<{ typing?: boolean; selected?: string } | null> {
        const next = queueRef.current.then(async () => {
            try {
                const r = await apiFetch(base + "/input", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) })
                return r.ok ? await r.json() : null
            } catch { return null }
        })
        queueRef.current = next
        return next
    }

    function openKeyboard() {
        const field = typeRef.current
        if (!field) return
        field.value = typedRef.current = PAD
        field.focus({ preventScroll: true })
    }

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

    // As a share of the picture, which is drawn top left, as large as fits.
    function point(e: { clientX: number; clientY: number }) {
        const img = imgRef.current!, r = img.getBoundingClientRect()
        const scale = Math.min(r.width / img.naturalWidth, r.height / img.naturalHeight)
        return { x: (e.clientX - r.left) / (img.naturalWidth * scale), y: (e.clientY - r.top) / (img.naturalHeight * scale) }
    }

    // A tap clicks; a finger dragged across the page scrolls it, the way it would on the phone itself.
    function onPointerDown(e: React.PointerEvent) {
        if (e.pointerType === "mouse") return onMouse(e, "down")
        touchRef.current = { id: e.pointerId, x: e.clientX, y: e.clientY, lastY: e.clientY, moved: false }
    }

    function onPointerMove(e: React.PointerEvent) {
        const t = touchRef.current
        if (e.pointerType === "mouse") return onMouse(e, "move")
        if (!t || t.id !== e.pointerId) return
        if (Math.hypot(e.clientX - t.x, e.clientY - t.y) > TAP_SLOP_PX) t.moved = true
        if (!t.moved) return
        scroll(e, t.lastY - e.clientY)
        t.lastY = e.clientY
    }

    function onPointerUp(e: React.PointerEvent) {
        if (e.pointerType === "mouse") return onMouse(e, "up")
        const t = touchRef.current
        touchRef.current = null
        if (!t || t.id !== e.pointerId || t.moved) return
        const p = point(e)
        // The keyboard takes half a phone's screen, so it only comes up for something that can be typed in.
        send({ kind: "click", x: p.x, y: p.y }).then(result => {
            if (!result) return
            if (result.typing) openKeyboard()
            else typeRef.current?.blur()
        })
    }

    // A mouse presses, drags and lets go in the page itself, so text can be selected.
    function onMouse(e: React.PointerEvent, kind: "down" | "move" | "up") {
        const m = mouseRef.current
        if (kind === "down") {
            if (e.button !== 0) return
            e.currentTarget.setPointerCapture(e.pointerId)
            viewRef.current?.focus()
            const again = e.timeStamp - m.at < DOUBLE_CLICK_MS && Math.hypot(e.clientX - m.x, e.clientY - m.y) < TAP_SLOP_PX
            Object.assign(m, { down: true, at: e.timeStamp, count: again ? m.count % 3 + 1 : 1 })
            selectedRef.current = ""
        }
        if (!m.down) return
        m.x = e.clientX
        m.y = e.clientY
        if (kind === "move") {
            m.timer ??= setTimeout(() => {
                m.timer = undefined
                send({ kind: "move", ...point({ clientX: m.x, clientY: m.y }) })
            }, DRAG_BATCH_MS)
            return
        }
        clearTimeout(m.timer)
        m.timer = undefined
        const sent = send({ kind, ...point(e), count: m.count })
        if (kind === "down") return
        m.down = false
        sent.then(result => { selectedRef.current = result?.selected ?? "" })
    }

    // Phone keyboards rewrite whole words as they go, so what changed is sent rather than each key.
    function onTypeInput(e: React.FormEvent<HTMLInputElement>) {
        const field = e.currentTarget, before = typedRef.current, now = field.value
        let same = 0
        while (same < before.length && before[same] === now[same]) same++
        for (let i = same; i < before.length; i++) send({ kind: "key", text: "Backspace" })
        if (now.length > same) send({ kind: "type", text: now.slice(same).split(PAD).join("") })
        typedRef.current = now
        if (!now) field.value = typedRef.current = PAD
    }

    function onKeyDown(e: React.KeyboardEvent) {
        if (e.metaKey || e.ctrlKey) {
            if (e.key.toLowerCase() === "a" && e.target !== typeRef.current) {
                e.preventDefault()
                send({ kind: "selectAll" }).then(result => { selectedRef.current = result?.selected ?? "" })
            }
            return
        }
        // The hidden field reports letters and deletions itself.
        if (e.target === typeRef.current) {
            e.stopPropagation()
            if (e.key !== "Enter" && e.key !== "Tab") return
            typeRef.current!.value = typedRef.current = PAD
        }
        if (e.key.length === 1) {
            e.preventDefault()
            send({ kind: "type", text: e.key })
        }
        else if (["Enter", "Backspace", "Tab", "Escape", "ArrowUp", "ArrowDown", "ArrowLeft", "ArrowRight", "Delete"].includes(e.key)) {
            e.preventDefault()
            send({ kind: "key", text: e.key })
        }
    }

    function onCopy(e: React.ClipboardEvent) {
        if (!selectedRef.current) return
        e.preventDefault()
        e.clipboardData.setData("text/plain", selectedRef.current)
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
                    <input value={address} onChange={e => setAddress(e.target.value)} placeholder={window.innerWidth <= 640 && url ? url : "Go to…"} spellCheck={false} />
                </form>
                {TOUCH && <button onClick={openKeyboard} title="Keyboard" aria-label="Open the keyboard">⌨</button>}
                {!full && <button onClick={() => setFull(true)} title="Full screen" aria-label="Full screen">⤢</button>}
                <button onClick={() => session.setHidden(true)} title="Hide (the Browser button in the header brings it back)">Hide ›</button>
                <button onClick={() => apiFetch(base + "/close", { method: "POST" })} title="Close the browser" aria-label="Close the browser">×</button>
            </div>
            <TabStrip session={session} onPicked={() => setPicked(n => n + 1)} />
            {status.waiting && (
                <div className="bp-ask">
                    <span>{status.prompt || "Ari needs you to do something in the page."}</span>
                    <button onClick={() => apiFetch(base + "/done", { method: "POST" })}>Done</button>
                </div>
            )}
            <div ref={viewRef} className="bp-view" tabIndex={0} onKeyDown={onKeyDown} onPaste={onPaste} onCopy={onCopy}
                 onWheel={e => scroll(e, e.deltaY)}>
                {shot ? <img ref={imgRef} src={shot} alt="Ari's browser" draggable={false}
                            onPointerDown={onPointerDown} onPointerMove={onPointerMove} onPointerUp={onPointerUp}
                            onPointerCancel={e => { touchRef.current = null; if (e.pointerType === "mouse") onMouse(e, "up") }} />
                      : <div className="bp-loading">Loading…</div>}
                <input ref={typeRef} className="bp-type" aria-hidden="true" autoCapitalize="off" autoCorrect="off" defaultValue={PAD}
                       onInput={onTypeInput} onKeyDown={onKeyDown} />
            </div>
        </div>
    )
}
