import { useEffect, useRef, useState } from "react"
import { apiFetch } from "../auth"
import { isPhone, type BrowserSession } from "../hooks/useBrowserSession"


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
// The phone keyboard that suits each kind of box.
const KEYBOARDS: Record<string, string> = { email: "email", number: "decimal", tel: "tel", url: "url", search: "search" }

interface Field { id: string; x: number; y: number; w: number; h: number; kind: string; value?: string; many?: boolean; options?: { t: string; on: boolean; off: boolean }[] }
interface Finger { id: number; x: number; y: number }
interface Touches { type: string; t: number; points: Finger[] }

const isPicker = (f: Field) => !!f.options || f.value !== undefined
const SCALE = Math.min(2, Math.max(1, window.devicePixelRatio || 1))

function siteName(url: string): string {
    try {
        const u = new URL(url)
        return u.protocol === "file:" ? u.pathname.split("/").pop() || "File" : u.hostname.replace(/^www\./, "") || "New tab"
    } catch { return "New tab" }
}

// Tabs she has open, then the pages she only read; clicking one of those opens it.
function TabStrip({ session }: { session: BrowserSession }) {
    const { status, pick } = session
    const tabs = status.tabs ?? [], read = status.read ?? [], shown = status.shown ?? status.active ?? 0
    const currentRef = useRef<HTMLDivElement>(null)
    useEffect(() => { currentRef.current?.scrollIntoView({ block: "nearest", inline: "nearest" }) }, [shown])
    if (tabs.length + read.length < 2) return null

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

// Across the top of a phone: the chat, then a tab for each page. Only the one being looked at has a close button, so a
// tap meant for another tab can't close it.
export function PhoneTabs({ session }: { session: BrowserSession }) {
    const { status, hidden, pick } = session
    const tabs = status.tabs ?? [], read = status.read ?? [], shown = hidden ? -1 : status.shown ?? status.active ?? 0
    const currentRef = useRef<HTMLDivElement>(null)
    useEffect(() => { currentRef.current?.scrollIntoView({ block: "nearest", inline: "nearest" }) }, [shown])
    if (!status.open) return null

    function open(tab: { index?: number; url?: string }) {
        session.show()
        pick(tab)
    }

    return (
        <nav id="phone-tabs" aria-label="Chat and Ari's pages">
            <div ref={hidden ? currentRef : undefined} className={`pt-tab pt-chat${hidden ? " on" : ""}`}>
                <button onClick={() => session.setHidden(true)} aria-current={hidden}>Chat</button>
            </div>
            {tabs.map((url, i) => (
                <div key={i + url} ref={i === shown ? currentRef : undefined}
                     className={`pt-tab${i === shown ? " on" : ""}${status.waiting && i === (status.active ?? 0) ? " waiting" : ""}`}>
                    <button onClick={() => open({ index: i })} aria-current={i === shown}>{siteName(url)}</button>
                    {i === shown && <button className="pt-x" onClick={() => pick({ index: i, close: true })} aria-label={`Close ${siteName(url)}`}>×</button>}
                </div>
            ))}
            {read.map(url => (
                <div key={url} className="pt-tab read"><button onClick={() => open({ url })}>{siteName(url)}</button></div>
            ))}
        </nav>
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
    const [address, setAddress] = useState<string | null>(null)
    const [full, setFull] = useState(false)
    const [page, setPage] = useState<{ url: string; fields: Field[] }>({ url: "", fields: [] })
    const phone = isPhone()
    const imgRef = useRef<HTMLImageElement>(null)
    const viewRef = useRef<HTMLDivElement>(null)
    const typeRef = useRef<HTMLInputElement>(null)
    const fingersRef = useRef(new Map<number, Finger>())
    // Where a lone finger went down, until it moves or another joins it: then it is no longer a tap.
    const tapRef = useRef<{ x: number; y: number; at: number } | null>(null)
    const tappedRef = useRef<Field | null | undefined>(undefined)
    const touchesRef = useRef<{ waiting: Touches[]; sending: boolean; tap: boolean }>({ waiting: [], sending: false, tap: false })
    const typedRef = useRef(PAD)
    // The text selected in the page, kept here because the clipboard can only be written the moment copy is pressed.
    const selectedRef = useRef("")
    const mouseRef = useRef<{ down: boolean; x: number; y: number; at: number; count: number; timer?: ReturnType<typeof setTimeout> }>({ down: false, x: 0, y: 0, at: 0, count: 0 })
    const queueRef = useRef<Promise<unknown>>(Promise.resolve())
    const scrollRef = useRef<{ x: number; y: number; deltaY: number; timer?: ReturnType<typeof setTimeout> }>({ x: 0, y: 0, deltaY: 0 })

    useEffect(() => {
        setShot(null)
        setPage({ url: "", fields: [] })
    }, [base, status.shown, session.picked])

    // The address in the list of tabs is a moment behind.
    const { refresh } = session
    useEffect(() => { if (page.url) refresh() }, [page.url, refresh])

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
            es = new EventSource(base + "/stream?fields=true")
            es.addEventListener("page", e => setPage(JSON.parse((e as MessageEvent).data)))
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
    }, [base, status.open, hidden, status.shown, session.picked])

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
    const url = page.url || (status.tabs?.[status.shown ?? status.active ?? 0] ?? "")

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

    function openKeyboard(kind = "text") {
        const field = typeRef.current
        if (!field) return
        const prose = kind === "text" || kind === "lines"
        field.inputMode = KEYBOARDS[kind] ?? "text"
        field.autocapitalize = prose ? "sentences" : "off"
        field.setAttribute("autocorrect", prose ? "on" : "off")
        field.enterKeyHint = kind === "search" ? "search" : kind === "lines" ? "enter" : "go"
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

    // Fingers are passed on as they are, and Chrome decides what is a tap, a scroll, a fling or a pinch. Moves made while
    // the last lot is on its way are sent together, keeping only the newest.
    function passOn(type: string, t: number, tap = false) {
        const q = touchesRef.current, last = q.waiting[q.waiting.length - 1], next = { type, t, points: [...fingersRef.current.values()] }
        if (type === "touchMove" && last?.type === "touchMove") q.waiting[q.waiting.length - 1] = next
        else q.waiting.push(next)
        q.tap ||= tap
        if (q.sending) return
        q.sending = true
        const flush = async () => {
            while (q.waiting.length) {
                const touches = q.waiting.splice(0), wasTap = q.tap
                q.tap = false
                const result = await send({ kind: "touch", touches, tap: wasTap })
                if (!wasTap || !result) continue
                // The page has the last word: it may have moved the cursor somewhere else, or nowhere.
                if (!result.typing) typeRef.current?.blur()
                else if (document.activeElement !== typeRef.current) openKeyboard()
            }
            q.sending = false
        }
        flush()
    }

    function onPointerDown(e: React.PointerEvent) {
        if (e.pointerType === "mouse") return onMouse(e, "down")
        fingersRef.current.set(e.pointerId, { id: e.pointerId, ...point(e) })
        tapRef.current = fingersRef.current.size === 1 ? { x: e.clientX, y: e.clientY, at: e.timeStamp } : null
        passOn("touchStart", e.timeStamp)
    }

    function onPointerMove(e: React.PointerEvent) {
        if (e.pointerType === "mouse") return onMouse(e, "move")
        if (!fingersRef.current.has(e.pointerId)) return
        const tap = tapRef.current
        // A finger always wobbles a little; passing that on could turn a tap into a scroll.
        if (tap && Math.hypot(e.clientX - tap.x, e.clientY - tap.y) <= TAP_SLOP_PX) return
        tapRef.current = null
        fingersRef.current.set(e.pointerId, { id: e.pointerId, ...point(e) })
        passOn("touchMove", e.timeStamp)
    }

    function onPointerUp(e: React.PointerEvent) {
        if (e.pointerType === "mouse") return onMouse(e, "up")
        if (!fingersRef.current.delete(e.pointerId)) return
        const tap = tapRef.current
        tapRef.current = null
        if (tap) {
            const p = point(e)
            tappedRef.current = page.fields.find(f => !isPicker(f) && p.x >= f.x && p.x <= f.x + f.w && p.y >= f.y && p.y <= f.y + f.h) ?? null
        }
        passOn("touchEnd", e.timeStamp, !!tap)
    }

    // iPhones only bring up the keyboard from inside the tap itself, so it can't wait to hear back from the page.
    function onTouchEnd(e: TouchEvent) {
        if (tappedRef.current === undefined) return
        // Otherwise the click that follows takes the cursor away again.
        e.preventDefault()
        if (tappedRef.current) openKeyboard(tappedRef.current.kind)
        tappedRef.current = undefined
    }

    function onPointerCancel(e: React.PointerEvent) {
        if (e.pointerType === "mouse") return onMouse(e, "up")
        if (!fingersRef.current.size) return
        fingersRef.current.clear()
        tapRef.current = null
        passOn("touchCancel", e.timeStamp)
    }

    function choose(field: Field, text: string, options: number[] = []) {
        send({ kind: "choose", field: field.id, text, options })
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
            e.preventDefault()
            typeRef.current!.value = typedRef.current = PAD
            send({ kind: "key", text: e.key }).then(result => { if (result && !result.typing) typeRef.current?.blur() })
            return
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
            {full && !phone && (
                <div className="bp-full-banner">
                    <span>Ari's browser · full screen</span>
                    <button onClick={() => setFull(false)}>Exit full screen</button>
                </div>
            )}
            <div className="bp-bar">
                <button onClick={() => send({ kind: "back" })} title="Back" aria-label="Back">‹</button>
                <button onClick={() => send({ kind: "reload" })} title="Reload" aria-label="Reload">↻</button>
                <form onSubmit={e => {
                    e.preventDefault()
                    const to = address?.trim()
                    if (to && to !== url) send({ kind: "navigate", text: to })
                    ;(document.activeElement as HTMLElement | null)?.blur()
                }}>
                    <input value={address ?? (phone ? siteName(url) : url)} onChange={e => setAddress(e.target.value)} spellCheck={false}
                           autoCapitalize="off" autoCorrect="off" inputMode="url" enterKeyHint="go" aria-label="Address" placeholder="Search or type an address"
                           onFocus={e => { const field = e.currentTarget; setAddress(url); requestAnimationFrame(() => { if (document.activeElement === field) field.select() }) }} onBlur={() => setAddress(null)} />
                </form>
                {(!full || phone) && <button onClick={() => setFull(!full)} title={full ? "Exit full screen" : "Full screen"} aria-label={full ? "Exit full screen" : "Full screen"}>⤢</button>}
                {!phone && <button onClick={() => session.setHidden(true)} title="Hide (the Browser button in the header brings it back)">Hide ›</button>}
                {!phone && <button onClick={() => apiFetch(base + "/close", { method: "POST" })} title="Close the browser" aria-label="Close the browser">×</button>}
            </div>
            <TabStrip session={session} />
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
                            onPointerCancel={onPointerCancel} onTouchEnd={e => onTouchEnd(e.nativeEvent)} />
                      : <div className="bp-loading">Loading…</div>}
                {/* Chrome draws its own menus outside the page, so the picture never has them: the phone's picker stands in. */}
                {shot && page.fields.filter(isPicker).map(f => {
                    const style = { left: `${f.x * 100}%`, top: `${f.y * 100}%`, width: `${f.w * 100}%`, height: `${f.h * 100}%` }
                    if (!f.options) return <input key={f.id} className="bp-pick" style={style} type={f.kind} value={f.value} aria-label="Choose" onKeyDown={e => e.stopPropagation()} onChange={e => choose(f, e.target.value)} />
                    const on = f.options.flatMap((o, i) => o.on ? [String(i)] : [])
                    return (
                        <select key={f.id} className="bp-pick" style={style} aria-label="Choose" multiple={f.many} value={f.many ? on : on[0] ?? ""} onKeyDown={e => e.stopPropagation()}
                                onChange={e => choose(f, "", [...e.target.selectedOptions].map(o => Number(o.value)))}>
                            {f.options.map((o, i) => <option key={i} value={i} disabled={o.off}>{o.t}</option>)}
                        </select>
                    )
                })}
                <input ref={typeRef} className="bp-type" aria-hidden="true" autoComplete="off" defaultValue={PAD}
                       onInput={onTypeInput} onKeyDown={onKeyDown} />
            </div>
        </div>
    )
}
