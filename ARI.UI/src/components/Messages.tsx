import ReviewTimeline, { reviewStepsOf } from "./ReviewTimeline"
import { BrainIcon } from "./ThreadIcons"
import { Fragment, useEffect, useRef, useState, useCallback } from "react"
import { createPortal } from "react-dom"
import type { ThreadItem, Attachment } from "../hooks/useThreads"
import { setBubbleMd, setBubbleBlocks, ensureImageLightbox } from "../hooks/useMarkdown"
import type { ContentBlock } from "../hooks/useThreads"
import { apiFetch } from "../auth"
import { useVoiceAvailable } from "../hooks/usePipelines"
import { useAssistantName } from "../hooks/useAssistantName"

// ── Speak response ────────────────────────────────────────────────────────────
let globalSpeakAbort: AbortController | null = null
// One context for the whole session avoids a cold start per sentence.
let sharedCtx: AudioContext | null = null

function getAudioCtx(): AudioContext {
    if (!sharedCtx || sharedCtx.state === "closed")
        sharedCtx = new AudioContext()
    if (sharedCtx.state === "suspended")
        sharedCtx.resume()
    return sharedCtx
}

function getVolume(): number {
    return Math.max(0, parseFloat(localStorage.getItem("ari-voice-volume") ?? "100")) / 100
}

// Decoding happens while the previous sentence plays, so there is no gap.
async function synthesise(sentence: string, signal: AbortSignal): Promise<AudioBuffer | null> {
    try {
        const resp = await apiFetch("/api/v1/speech/speak", {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ text: sentence }),
            signal,
        })
        if (!resp.ok) return null
        const ab = await resp.arrayBuffer()
        if (signal.aborted) return null
        return await getAudioCtx().decodeAudioData(ab)
    } catch {
        return null
    }
}

function scheduleBuffer(buf: AudioBuffer, startAt: number, signal: AbortSignal): Promise<number> {
    const ctx  = getAudioCtx()
    const gain = ctx.createGain()
    gain.gain.value = getVolume()
    const src  = ctx.createBufferSource()
    src.buffer = buf
    src.connect(gain)
    gain.connect(ctx.destination)

    // Behind schedule, so it plays at once.
    const playAt = Math.max(startAt, ctx.currentTime)
    const endAt  = playAt + buf.duration
    src.start(playAt)

    return new Promise((resolve, reject) => {
        const onAbort = () => {
            src.stop()
            reject(new DOMException("aborted"))
        }
        signal.addEventListener("abort", onAbort, { once: true })
        // Resolves with the precise end time.
        src.onended = () => {
            signal.removeEventListener("abort", onAbort)
            resolve(endAt)
        }
    })
}

async function speakResponse(content: string, setSpeaking: (v: boolean) => void) {
    if (globalSpeakAbort) {
        globalSpeakAbort.abort()
        globalSpeakAbort = null
    }

    const abort = new AbortController()
    globalSpeakAbort = abort
    setSpeaking(true)

    try {
        const splitRes = await apiFetch("/api/v1/speech/splitSentences", {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ text: content }),
            signal: abort.signal,
        })
        if (!splitRes.ok) throw new Error("split failed")
        const { sentences } = await splitRes.json() as { sentences: string[] }
        if (sentences.length === 0) return

        // Each sentence decodes while the one before it plays.
        let nextBuffer = synthesise(sentences[0], abort.signal)
        // So sentences play back to back without gaps.
        let scheduleAt = getAudioCtx().currentTime

        for (let i = 0; i < sentences.length; i++) {
            if (abort.signal.aborted) break

            const buf = await nextBuffer
            if (abort.signal.aborted) break

            // It decodes in parallel with playback of this one.
            if (i + 1 < sentences.length)
                nextBuffer = synthesise(sentences[i + 1], abort.signal)

            if (!buf) continue

            scheduleAt = await scheduleBuffer(buf, scheduleAt, abort.signal)
        }
    } catch (err: unknown) {
        if (err instanceof Error && err.name !== "AbortError") console.warn("[speak]", err)
    } finally {
        if (globalSpeakAbort === abort) {
            globalSpeakAbort = null
            setSpeaking(false)
        }
    }
}

function SpeakButton({ content }: { content: string }) {
    const [speaking, setSpeaking] = useState(false)
    const voiceAvailable = useVoiceAvailable()

    const handleClick = useCallback(() => {
        // Safari only lets a context start from a click.
        getAudioCtx()
        if (speaking) {
            globalSpeakAbort?.abort()
            globalSpeakAbort = null
            setSpeaking(false)
        } else {
            speakResponse(content, setSpeaking)
        }
    }, [speaking, content])

    // Hidden rather than offered and failing.
    if (!voiceAvailable) return null
    return (
        <button
            className={`btn-speak${speaking ? " speaking" : ""}`}
            title={speaking ? "Stop speaking" : "Speak response"}
            onClick={handleClick}
        >
            <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
                <polygon points="11 5 6 9 2 9 2 15 6 15 11 19 11 5"/>
                <path d="M19.07 4.93a10 10 0 0 1 0 14.14"/>
                <path d="M15.54 8.46a5 5 0 0 1 0 7.07"/>
            </svg>
        </button>
    )
}

// ── Response feedback ─────────────────────────────────────────────────────────
// Thumbs up/down beside each finished reply. The vote is what we're really collecting, so it posts on
// click and the note is an optional follow-up — a modal in front of the vote would cost most of the data.

type Vote = "up" | "down"

interface Feedback {
    id:   string
    vote: Vote
    note: string
}

interface PartFeedback { id: string; vote: Vote; excerpt: string }

function useFeedback(threadKey: string | null) {
    const [byTimestamp, setByTimestamp] = useState<Record<string, Feedback>>({})
    const [parts, setParts]             = useState<Record<string, PartFeedback[]>>({})
    const [enabled, setEnabled]         = useState(true)

    useEffect(() => {
        apiFetch("/api/v1/feedback/enabled").then(r => r.ok ? r.json() : null).then(j => { if (j) setEnabled(j.enabled !== false) }).catch(() => {})
    }, [threadKey])

    useEffect(() => {
        setByTimestamp({})
        setParts({})
        if (!threadKey) return
        let cancelled = false
        apiFetch(`/api/v1/threads/${encodeURIComponent(threadKey)}/feedback`)
            .then(r => r.ok ? r.json() : [])
            .then((rows: { id: string; vote: Vote; note: string; excerpt?: string | null; responseTimestamp: string }[]) => {
                if (cancelled) return
                const map: Record<string, Feedback> = {}, pm: Record<string, PartFeedback[]> = {}
                for (const r of rows) {
                    if (r.excerpt) (pm[r.responseTimestamp] ??= []).push({ id: r.id, vote: r.vote, excerpt: r.excerpt })
                    else map[r.responseTimestamp] = { id: r.id, vote: r.vote, note: r.note }
                }
                setByTimestamp(map)
                setParts(pm)
            })
            .catch(() => {})
        return () => { cancelled = true }
    }, [threadKey])

    const set = useCallback((timestamp: string, feedback: Feedback | null) => {
        setByTimestamp(prev => {
            const next = { ...prev }
            if (feedback) next[timestamp] = feedback
            else delete next[timestamp]
            return next
        })
    }, [])

    const setPart = useCallback((timestamp: string, excerpt: string, part: PartFeedback | null) => {
        setParts(prev => {
            const list = (prev[timestamp] ?? []).filter(p => p.excerpt !== excerpt)
            return { ...prev, [timestamp]: part ? [...list, part] : list }
        })
    }, [])

    return { byTimestamp, set, parts, setPart, enabled }
}

// ── Rating part of a reply ────────────────────────────────────────────────────
// Select words in a finished reply and thumbs appear in the gutter beside that line (the text itself is never covered). A rated part
// is tinted with the CSS Highlight API, which paints over the text without touching the reply's HTML.

const norm = (t: string) => t.replace(/\s+/g, " ").trim()

// Matched with whitespace collapsed, so it survives line breaks.
function findRanges(el: HTMLElement, text: string): Range[] {
    const nodes: Text[] = []
    const walker = document.createTreeWalker(el, NodeFilter.SHOW_TEXT)
    while (walker.nextNode()) nodes.push(walker.currentNode as Text)
    let flat = ""
    const map: { node: Text; offset: number }[] = []
    for (const n of nodes) for (let k = 0; k < n.data.length; k++) {
        const ch = /\s/.test(n.data[k]) ? " " : n.data[k]
        if (ch === " " && flat.endsWith(" ")) continue
        flat += ch
        map.push({ node: n, offset: k })
    }
    const want = norm(text)
    const out: Range[] = []
    if (!want) return out
    let at = flat.indexOf(want)
    while (at >= 0) {
        const a = map[at], b = map[at + want.length - 1]
        const r = document.createRange()
        r.setStart(a.node, a.offset)
        r.setEnd(b.node, b.offset + 1)
        out.push(r)
        at = flat.indexOf(want, at + want.length)
    }
    return out
}

function PartRating({ hostRef, threadKey, item, msgIndex, parts, onChange }: {
    hostRef:   React.RefObject<HTMLDivElement | null>
    threadKey: string | null
    item:      ThreadItem
    msgIndex:  number
    parts:     PartFeedback[]
    onChange:  (timestamp: string, excerpt: string, part: PartFeedback | null) => void
}) {
    const [pick, setPick] = useState<{ text: string; top: number; left: number } | null>(null)
    const [busy, setBusy] = useState(false)

    // One highlight per vote, shared by every reply on screen.
    useEffect(() => {
        const host = hostRef.current
        const reg = (globalThis as unknown as { CSS?: { highlights?: Map<string, { add(r: Range): void; delete(r: Range): boolean }> } }).CSS?.highlights
        const HL = (globalThis as unknown as { Highlight?: new () => { add(r: Range): void; delete(r: Range): boolean } }).Highlight
        if (!host || !reg || !HL) return
        const bubble = host.querySelector<HTMLElement>(".bubble") ?? host
        const added: [string, Range][] = []
        for (const p of parts) for (const r of findRanges(bubble, p.excerpt)) {
            const name = p.vote === "up" ? "ari-part-up" : "ari-part-down"
            if (!reg.has(name)) reg.set(name, new HL())
            reg.get(name)!.add(r)
            added.push([name, r])
        }
        return () => { for (const [name, r] of added) reg.get(name)?.delete(r) }
    }, [hostRef, parts, item.content])

    useEffect(() => {
        let t: ReturnType<typeof setTimeout>
        const onSel = () => {
            clearTimeout(t)
            t = setTimeout(() => {
                const host = hostRef.current, sel = window.getSelection()
                if (!host || !sel || sel.isCollapsed || !sel.rangeCount) {
                    setPick(null)
                    return
                }
                const r = sel.getRangeAt(0), bubble = host.querySelector(".bubble")
                const text = norm(sel.toString())
                if (!bubble || !bubble.contains(r.commonAncestorContainer) || text.length < 2) {
                    setPick(null)
                    return
                }
                // A portal, so no scrolling or clipped container can hide it.
                const rect = r.getBoundingClientRect(), br = bubble.getBoundingClientRect()
                setPick({ text: text.slice(0, 2000), top: rect.top + rect.height / 2, left: Math.min(br.right + 12, window.innerWidth - 52) })
            }, 200)
        }
        // Fixed to the window, so scrolling would leave it behind.
        const onScroll = () => setPick(null)
        document.addEventListener("selectionchange", onSel)
        window.addEventListener("scroll", onScroll, true)
        return () => {
            clearTimeout(t)
            document.removeEventListener("selectionchange", onSel)
            window.removeEventListener("scroll", onScroll, true)
        }
    }, [hostRef])

    const existing = pick ? parts.find(p => p.excerpt === pick.text) : undefined

    const rate = useCallback(async (vote: Vote) => {
        if (!threadKey || !pick || busy) return
        setBusy(true)
        try {
            if (existing && existing.vote === vote) {
                await apiFetch(`/api/v1/feedback/${existing.id}`, { method: "DELETE" })
                onChange(item.timestamp, pick.text, null)
            } else {
                const res = await apiFetch("/api/v1/feedback", {
                    method: "POST", headers: { "Content-Type": "application/json" },
                    body: JSON.stringify({ threadKey, messageIndex: msgIndex, timestamp: item.timestamp, vote, excerpt: pick.text }),
                })
                if (res.ok) {
                    const saved = await res.json()
                    onChange(item.timestamp, pick.text, { id: saved.id, vote, excerpt: pick.text })
                }
            }
            window.getSelection()?.removeAllRanges()
            setPick(null)
        } catch { /* a lost rating isn't worth interrupting the conversation for */ }
        finally { setBusy(false) }
    }, [threadKey, pick, busy, existing, item.timestamp, msgIndex, onChange])

    if (!pick) return null
    return createPortal(
        <div className="part-rate" style={{ top: pick.top, left: pick.left }} role="toolbar" aria-label="Rate the selected text"
             onMouseDown={e => e.preventDefault() /* keep the selection while clicking */}>
            <button className={`part-rate-up${existing?.vote === "up" ? " on" : ""}`} disabled={busy}
                    title={existing?.vote === "up" ? "Liked: click to undo" : "Like this part"} onClick={() => rate("up")}><ThumbIcon /></button>
            <button className={`part-rate-down${existing?.vote === "down" ? " on" : ""}`} disabled={busy}
                    title={existing?.vote === "down" ? "Disliked: click to undo" : "Dislike this part"} onClick={() => rate("down")}><ThumbIcon down /></button>
        </div>,
        document.body)
}

function ThumbIcon({ down }: { down?: boolean }) {
    return (
        <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2"
             strokeLinecap="round" strokeLinejoin="round" style={down ? { transform: "rotate(180deg)" } : undefined}>
            <path d="M14 9V5a3 3 0 0 0-3-3l-4 9v11h11.28a2 2 0 0 0 2-1.7l1.38-9a2 2 0 0 0-2-2.3zM7 22H4a2 2 0 0 1-2-2v-7a2 2 0 0 1 2-2h3"/>
        </svg>
    )
}

function FeedbackButtons({ threadKey, item, msgIndex, feedback, onChange }: {
    threadKey: string | null
    item:      ThreadItem
    msgIndex:  number
    feedback?: Feedback
    onChange:  (timestamp: string, feedback: Feedback | null) => void
}) {
    const [noteOpen, setNoteOpen] = useState(false)
    const [note, setNote]         = useState("")
    const [saving, setSaving]     = useState(false)

    const vote = feedback?.vote

    const rate = useCallback(async (next: Vote) => {
        if (!threadKey || saving) return
        setSaving(true)
        try {
            if (vote === next && feedback) {
                await apiFetch(`/api/v1/feedback/${feedback.id}`, { method: "DELETE" })
                onChange(item.timestamp, null)
                setNoteOpen(false)
                return
            }

            const res = await apiFetch("/api/v1/feedback", {
                method:  "POST",
                headers: { "Content-Type": "application/json" },
                body:    JSON.stringify({
                    threadKey,
                    messageIndex: msgIndex,
                    timestamp:    item.timestamp,
                    vote:         next,
                }),
            })
            if (!res.ok) return
            const saved: { id: string; vote: Vote; note: string } = await res.json()
            onChange(item.timestamp, { id: saved.id, vote: saved.vote, note: saved.note ?? "" })
            setNote(saved.note ?? "")
            setNoteOpen(true)
        } catch { /* ignore — a lost vote is not worth interrupting the conversation for */ }
        finally { setSaving(false) }
    }, [threadKey, msgIndex, item.timestamp, vote, feedback, onChange, saving])

    const saveNote = useCallback(async () => {
        if (!feedback) return
        setNoteOpen(false)
        try {
            await apiFetch(`/api/v1/feedback/${feedback.id}`, {
                method:  "PATCH",
                headers: { "Content-Type": "application/json" },
                body:    JSON.stringify({ note }),
            })
            onChange(item.timestamp, { ...feedback, note })
        } catch { /* ignore */ }
    }, [feedback, note, item.timestamp, onChange])

    const openNote = useCallback(() => {
        setNote(feedback?.note ?? "")
        setNoteOpen(true)
    }, [feedback])

    return (
        <div className="feedback-wrap">
            <button
                className={`btn-feedback${vote === "up" ? " voted-up" : ""}`}
                title={vote === "up" ? "Liked — click to undo" : "Good response"}
                onClick={() => rate("up")}
            ><ThumbIcon /></button>
            <button
                className={`btn-feedback${vote === "down" ? " voted-down" : ""}`}
                title={vote === "down" ? "Disliked — click to undo" : "Bad response"}
                onClick={() => rate("down")}
            ><ThumbIcon down /></button>

            {feedback && !noteOpen && (
                <button className="btn-feedback btn-feedback-note" title={feedback.note || "Add a note"} onClick={openNote}>
                    {feedback.note ? "note ✓" : "add note"}
                </button>
            )}

            {noteOpen && feedback && (
                <div className="feedback-note">
                    <textarea
                        autoFocus
                        value={note}
                        onChange={e => setNote(e.target.value)}
                        placeholder={feedback.vote === "up" ? "What worked here?" : "What was wrong with it?"}
                        onKeyDown={e => {
                            if (e.key === "Enter" && (e.metaKey || e.ctrlKey)) {
                                e.preventDefault()
                                saveNote()
                            }
                            if (e.key === "Escape") setNoteOpen(false)
                        }}
                    />
                    <div className="feedback-note-actions">
                        <button className="feedback-note-skip" onClick={() => setNoteOpen(false)}>Skip</button>
                        <button className="feedback-note-save" onClick={saveNote}>Save</button>
                    </div>
                </div>
            )}
        </div>
    )
}

interface Props {
    items:         ThreadItem[]
    isRemembering: boolean
    rememberingAt?: number | null
    activeThread:  string | null
    isInternal:    boolean
    agentName:     string | null
    processing?:   boolean
    threadStatus?: "idle" | "prefilling" | "thinking" | "typing" | "remembering" | "researching" | "syncing" | "generating" | "waiting" | "working"
}

function fileExtLabel(name: string) {
    const dot = name.lastIndexOf(".")
    return dot >= 0 ? name.slice(dot + 1).toUpperCase().slice(0, 4) : "FILE"
}

function formatTime(ts: string) {
    if (!ts || ts.startsWith("0001")) return ""
    return new Date(ts).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" })
}

function MdBubble({ content, baseClass = "bubble", msgIndex = 0, blocks }: { content: string; baseClass?: string; msgIndex?: number; blocks?: ContentBlock[] }) {
    const ref = useRef<HTMLDivElement>(null)
    const blocksKey = blocks ? JSON.stringify(blocks) : ""
    useEffect(() => {
        ensureImageLightbox()
        if (!ref.current) return
        if (blocks && blocks.length) setBubbleBlocks(ref.current, blocks, baseClass)
        else setBubbleMd(ref.current, content, msgIndex, baseClass)
    }, [content, msgIndex, blocksKey, blocks, baseClass])
    return <div ref={ref} />
}

// They are for ARI, so the app draws them as report chips.
const REPORT_AUTHOR = "Report"
const IMAGE_TOOLS = new Set(["generate_image", "edit_image"])
const plural = (n: number, one: string, many: string) => n === 1 ? one : `${n} ${many}`
function reportLabel(text: string): string {
    let images = 0, tasks = 0, failed = 0, cancelled = 0
    for (const m of text.matchAll(/\[Result of (\w+) #\d+, which you started in the background\]\n(.*)/g)) {
        if (/^it (failed|ran past)/.test(m[2])) failed++
        else if (IMAGE_TOOLS.has(m[1])) images++
        else tasks++
    }
    for (const m of text.matchAll(/Agent \d+ ".+?" (finished|failed|was cancelled)/g)) {
        if (m[1] === "finished") tasks++
        else if (m[1] === "failed") failed++
        else cancelled++
    }
    const parts: string[] = []
    if (images) parts.push(plural(images, "Image generation complete", "images generated"))
    if (tasks) parts.push(plural(tasks, "Task complete", "tasks completed"))
    if (failed) parts.push(plural(failed, "1 task failed", "tasks failed"))
    if (cancelled) parts.push(plural(cancelled, "1 task cancelled", "tasks cancelled"))
    for (const m of text.matchAll(/\[Report from your DM conversation with (.+?)(?:; it has closed itself)?\]/g)) parts.push(`${m[1]} replied via DM`)
    for (const m of text.matchAll(/\[Your DM conversation with (.+?) closed/g)) parts.push(`DM with ${m[1]} timed out`)
    for (const m of text.matchAll(/^\[A reminder you set earlier is due now: "(.+?)"/g)) parts.push(`Reminder: ${m[1]}`)
    if (text.startsWith("[You put yourself to sleep in this chat")) parts.push("Woke up")
    return parts.length > 0 ? parts.join(" · ") : "Task complete"
}

function ReportMessage({ item }: { item: ThreadItem }) {
    return (
        <div className="msg-row report">
            <details className="tool-card tool-card--done tool-card--report">
                <summary><span>{reportLabel(item.content ?? "")}</span></summary>
                <div className="tool-card-report"><MdBubble content={item.content ?? ""} baseClass="report-body" /></div>
            </details>
        </div>
    )
}

// Notes the Listener adds under spoken words for Ari, not something the user said.
const VOICE_NOTE = /^\[Voice: .*$\n?/gm

function UserMessage({ item, activeThread }: { item: ThreadItem; activeThread: string | null }) {
    if (item.username === REPORT_AUTHOR) return <ReportMessage item={item} />
    const said = (item.content ?? "").replace(VOICE_NOTE, "").trim()
    const t = formatTime(item.timestamp)
    const attachments = (item.attachments ?? []) as Attachment[]
    return (
        <>
            {attachments.map((a, i) => (
                <div key={i} className={`msg-row user ${a.isImage ? "attach-image" : "attach-file"}`} style={{ maxWidth: "var(--col-max)", margin: "0 auto" }}>
                    <div>
                        {a.isImage ? (
                            <img className="msg-image" src={
                                a.content
                                    ? `data:${a.mimeType ?? "image/jpeg"};base64,${a.content}`
                                    : `/api/v1/threads/${activeThread}/messageAttachments/${encodeURIComponent(a.id ?? "")}`
                            } alt={a.name} />
                        ) : (
                            <div className="file-card">
                                <div className="file-card-icon">{fileExtLabel(a.name)}</div>
                                <div className="file-card-name" title={a.name}>{a.name}</div>
                            </div>
                        )}
                        <div className="msg-time">{t}</div>
                    </div>
                </div>
            ))}
            {said && (
                <div className="msg-row user">
                    <div>
                        <MdBubble content={said} baseClass="bubble" />
                        <div className="msg-time">{t}</div>
                    </div>
                </div>
            )}
        </>
    )
}

function AriResponse({ item, isInternal, agentName, msgIndex, threadStatus, activeThread, feedback, onFeedbackChange, parts, onPartChange, feedbackOn }: {
    item: ThreadItem
    isInternal: boolean
    agentName: string | null
    msgIndex: number
    threadStatus?: "idle" | "prefilling" | "thinking" | "typing" | "remembering" | "researching" | "syncing" | "generating" | "waiting" | "working"
    activeThread: string | null
    feedback?: Feedback
    onFeedbackChange: (timestamp: string, feedback: Feedback | null) => void
    parts: PartFeedback[]
    onPartChange: (timestamp: string, excerpt: string, part: PartFeedback | null) => void
    feedbackOn: boolean
}) {
    const aiName = useAssistantName()
    const rowRef = useRef<HTMLDivElement>(null)
    const streaming = item.isStreaming ?? false
    const t = formatTime(item.timestamp)
    const senderLabel = isInternal ? (agentName ?? "Agent") : aiName

    let thoughtEl: React.ReactNode = null
    if (!streaming && (item.totalSeconds != null || item.thinkingSeconds != null)) {
        const total = item.totalSeconds ?? item.thinkingSeconds ?? 0
        const secs  = total.toFixed(1)

        const fmtSpeed = (tokens?: number, seconds?: number) => {
            if (!tokens || !seconds || seconds <= 0.05) return null
            const tps = tokens / seconds
            return `${tps >= 10 ? Math.round(tps) : tps.toFixed(1)}t/s`
        }

        type Row = { label: string; seconds: number; speed: string | null }
        const rows: Row[] = []
        if ((item.recallSeconds ?? 0) > 0.05)
            rows.push({ label: "Memory Recall", seconds: item.recallSeconds!, speed: null })
        if ((item.prefillSeconds ?? 0) > 0.05)
            rows.push({ label: "Reading", seconds: item.prefillSeconds!, speed: item.data?.prefillTokPerSec ? `${Math.round(item.data.prefillTokPerSec)}t/s` : null })
        if ((item.thinkingSeconds ?? 0) > 0.05)
            rows.push({ label: "Thinking", seconds: item.thinkingSeconds!, speed: null })
        if ((item.typingSeconds ?? 0) > 0.05)
            rows.push({ label: "Typing", seconds: item.typingSeconds!, speed: fmtSpeed(item.data?.completionTokens, item.typingSeconds) })
        if ((item.toolCallCount ?? 0) > 0)
            rows.push({ label: "Tool Calls", seconds: item.toolCallCount!, speed: null })

        const hasDetails = rows.length > 0 || !!(item.recallNotes || item.contextSummary)
            || !!item.webSources?.some(s => !s.url.startsWith("search: "))
        if (hasDetails) {
            thoughtEl = (
                <details className="thought-block">
                    <summary>{aiName} thought for {secs}s</summary>
                    <div className="thought-content">
                        {rows.length > 0 && (
                            <div className="thought-times" style={{ fontSize: "12px", color: "var(--col-messages-line-449-text)", width: "fit-content", minWidth: "200px", marginBottom: "8px" }}>
                                {rows.map(r => (
                                    <div key={r.label} style={{ display: "flex", justifyContent: "space-between", gap: "14px" }}>
                                        <span>{r.label}</span>
                                        <span>{r.label === "Tool Calls" ? r.seconds : `${r.seconds.toFixed(1)}s`}{r.speed ? ` (${r.speed})` : ""}</span>
                                    </div>
                                ))}
                            </div>
                        )}
                        {item.recallNotes && <RecallNotes raw={item.recallNotes} />}
                        {item.webSources && item.webSources.length > 0 && <WebSources sources={item.webSources} />}
                        {item.contextSummary && <><h4>Context summary</h4>{item.contextSummary}</>}
                    </div>
                </details>
            )
        } else {
            thoughtEl = <div style={{ fontSize: "12px", color: "var(--col-messages-line-465-text)", marginTop: "6px", userSelect: "none" }}>{aiName} thought for {secs}s</div>
        }
    }

    // The content heuristic only covers the moments before the server says.
    const PHASE_WORDS: Record<string, string> = {
        prefilling: "Reading", thinking: "Thinking", typing: "Typing", researching: "Researching",
        generating: "Generating", waiting: "Waiting", working: "Working",
    }
    let phaseWord = "Reading"
    if (streaming) {
        if (threadStatus && PHASE_WORDS[threadStatus]) phaseWord = PHASE_WORDS[threadStatus]
        else {
            // A turn that only called tools has written nothing to the user.
            const bare = (item.content ?? "").replace(/<!--ari-[^>]*?-->/g, "").trim()
            const cards = item.blocks ?? []
            const searching = cards.some(b => (b.type === "webSearching" || b.type === "browsing"))
                || /<!--ari-tool-(start|done):(search_web|fetch_page):/.test(item.content ?? "")
            const thinkingNow = cards.some(b => b.type === "thinking" && b.state === 0)
            if (bare.length > 0)   phaseWord = "Typing"
            else if (searching)    phaseWord = "Researching"
            else if (thinkingNow || cards.length > 0) phaseWord = "Thinking"
        }
    }
    return (
        <div className="msg-row assistant" ref={rowRef}>
            <div className="sender">{senderLabel}</div>
            {(item.content || (item.blocks && item.blocks.length > 0)) &&
                <MdBubble content={item.content} blocks={item.blocks} baseClass="bubble" msgIndex={msgIndex} />}
            {streaming && (
                <div className="typing-indicator">
                    <span className="typing-prefix">{aiName} is</span>
                    <span className="phase-word">{phaseWord}</span>
                    <div className="typing-dots"><b /><b /><b /></div>
                </div>
            )}
            {thoughtEl}
            {feedbackOn && !streaming && !isInternal && item.content && (
                <PartRating hostRef={rowRef} threadKey={activeThread} item={item} msgIndex={msgIndex} parts={parts} onChange={onPartChange} />
            )}
            {!streaming && item.truncated && (
                <div className="truncated-notice">Reply hit the length limit and was cut off here.</div>
            )}
            {!streaming && !item.continued && (
                <div className="msg-footer">
                    <div className="msg-time">{t}</div>
                    {item.content && <SpeakButton content={item.content} />}
                    {item.content && !isInternal && activeThread && /<!--ari-tool-done:(edit_file|edit_files|write_file|delete_file|move_file):/.test(item.content) && (
                        <UndoEditsButton threadKey={activeThread} />
                    )}
                    {item.content && !isInternal && feedbackOn && (
                        <FeedbackButtons
                            threadKey={activeThread}
                            item={item}
                            msgIndex={msgIndex}
                            feedback={feedback}
                            onChange={onFeedbackChange}
                        />
                    )}
                </div>
            )}
        </div>
    )
}

function UndoEditsButton({ threadKey }: { threadKey: string }) {
    const [state, setState] = useState<"idle" | "asking" | "working" | string>("idle")
    if (state === "idle")
        return <button className="msg-action" title="Put back the files Ari changed in her last reply that changed files" onClick={() => setState("asking")}>Undo file changes</button>
    if (state === "asking")
        return <span className="msg-action-confirm">Undo her last file changes?{" "}
            <button className="msg-action" onClick={async () => {
                setState("working")
                const r = await apiFetch(`/api/v1/threads/${encodeURIComponent(threadKey)}/edits/revert`, { method: "POST" }).catch(() => null)
                const j = r?.ok ? await r.json().catch(() => null) : null
                setState(j?.summary ?? "Couldn't undo the changes.")
            }}>Undo</button>{" "}
            <button className="msg-action" onClick={() => setState("idle")}>Cancel</button></span>
    if (state === "working") return <span className="msg-action-confirm">Undoing…</span>
    return <span className="msg-action-confirm">{state}</span>
}

function RecallNotes({ raw }: { raw: string }) {
    const blocks = raw.split(/\n(?=\[)/).map(block => {
        const match = block.match(/^\[([^|\]]+)(?:\|([^\]]+))?\]\n?([\s\S]*)/)
        return match ? { name: match[1], url: match[2] || null, content: match[3].trim() } : null
    }).filter(Boolean) as { name: string; url: string | null; content: string }[]

    return (
        <div className="recall-notes-section">
            <span className="recall-label">Notes Read</span>
            {blocks.map((n, i) => (
                <details key={i} className="recall-note">
                    <summary>
                        {n.url
                            ? <a href={n.url} target="_blank" rel="noopener" className="recall-note-link">{n.name}</a>
                            : n.name}
                    </summary>
                    <div className="recall-note-content">{n.content}</div>
                </details>
            ))}
        </div>
    )
}

function sourceLabel(url: string): string {
    try {
        const u = new URL(url)
        const host = u.hostname.replace(/^www\./, "")
        if (host === "reddit.com" || host.endsWith(".reddit.com") || u.hostname.includes("old.reddit.com")) {
            const m = u.pathname.match(/^\/r\/([^/]+)/)
            return m ? `r/${m[1]}` : "reddit.com"
        }
        return host
    } catch {
        return url
    }
}

function faviconUrl(url: string): string {
    try {
        const u = new URL(url)
        return `${u.protocol}//${u.hostname}/favicon.ico`
    } catch {
        return ""
    }
}

function WebSources({ sources }: { sources: { url: string; content?: string }[] }) {
    // The queries are already on the search cards.
    const pages = sources.filter(s => !s.url.startsWith("search: "))
    if (pages.length === 0) return null
    return (
        <div className="recall-notes-section">
            <span className="recall-label">Sources</span>
            {pages.map((s, i) => {
                const label   = sourceLabel(s.url)
                const favicon = faviconUrl(s.url)
                return (
                    <details key={i} className="recall-note">
                        <summary>
                            {favicon && (
                                <img
                                    src={favicon}
                                    className="web-source-favicon"
                                    alt=""
                                    onError={e => { (e.currentTarget as HTMLImageElement).style.display = "none" }}
                                />
                            )}
                            <a href={s.url} target="_blank" rel="noopener" className="recall-note-link">{label}</a>
                        </summary>
                        {s.content && <div className="recall-note-content web-source-content">{s.content}</div>}
                    </details>
                )
            })}
        </div>
    )
}

function CommandInput({ item }: { item: ThreadItem }) {
    const t = formatTime(item.timestamp)
    return (
        <div className="msg-row command-input-row">
            <div className="command-input">{item.input}</div>
            <div className="msg-time">{t}</div>
        </div>
    )
}

function CommandResponse({ item }: { item: ThreadItem }) {
    const t = formatTime(item.timestamp)
    return (
        <div className="msg-row command-response-row">
            <MdBubble content={item.response ?? ""} baseClass="command-response-block" />
            <div className="msg-time">{t}</div>
        </div>
    )
}

function MemoryEvent({ item }: { item: ThreadItem }) {
    const aiName = useAssistantName()
    const t = formatTime(item.timestamp)
    const changes = item.changes ?? []
    return (
        <div className="msg-row memory-event">
            <details className="thought-block memory-block">
                <summary>{aiName} will remember this</summary>
                <div className="thought-content memory-content">
                    {changes.map((c, i) => (
                        <div key={i} className="memory-change">
                            {c.url
                                ? <a href={c.url} target="_blank" rel="noopener" className="recall-note-link">{c.title}</a>
                                : c.title}
                            {" — "}
                            {c.op === "created"
                                ? <span className="memory-op memory-op-created">created</span>
                                : <><span className="memory-op memory-op-updated">updated</span> <span className="memory-summary">{c.summary}</span></>}
                        </div>
                    ))}
                </div>
            </details>
            {t && <div className="msg-time">{t}</div>}
        </div>
    )
}

const animatedDoneBadges = new Set<string>()
// So a badge chains from where the active card left off.
// Badge id to last displayed cumulative value.
const activeBadgeValues = new Map<string, number>()
// Badge id to base total at edit start.
const activeBadgeBases  = new Map<string, number>()
// So sequential done cards chain correctly.
const runningTotals = new Map<string, number>()

function fileKeyFromBadgeId(badgeId: string): string {
    return badgeId.replace(/:\d+:\d+:(add|del)$/, ":$1")
}

function animateBadge(badge: HTMLElement, d: HTMLElement, from: number, to: number, dir: string) {
    const lineH = 16
    d.style.lineHeight  = `${lineH}px`
    badge.style.height   = `${lineH}px`
    badge.style.overflow = "hidden"
    d.style.minWidth     = `${Math.max(String(from).length, String(to).length)}ch`
    // So animateDiffBadges can tell a fresh element from an animated one.
    d.dataset.current = String(to)

    if (from === to) {
        d.textContent = ""
        const s = document.createElement("span")
        s.textContent = String(to)
        d.appendChild(s)
        return
    }

    const steps = Math.min(Math.abs(to - from), 20)
    const raw: number[] = []
    for (let i = 0; i <= steps; i++) raw.push(Math.round(from + (to - from) * (i / steps)))
    const col = raw.filter((n, i) => i === 0 || n !== raw[i - 1])

    d.textContent = ""
    if (dir === "down") {
        const rev = [...col].reverse()
        rev.forEach(n => {
            const s = document.createElement("span")
            s.textContent = String(n)
            d.appendChild(s)
        })
        d.style.transition = "none"
        d.style.transform  = `translateY(-${(rev.length - 1) * lineH}px)`
        requestAnimationFrame(() => requestAnimationFrame(() => {
            d.style.transition = "transform 0.6s cubic-bezier(0.22,1,0.36,1)"
            d.style.transform  = "translateY(0)"
        }))
    } else {
        col.forEach(n => {
            const s = document.createElement("span")
            s.textContent = String(n)
            d.appendChild(s)
        })
        d.style.transition = "none"
        d.style.transform  = "translateY(0)"
        requestAnimationFrame(() => requestAnimationFrame(() => {
            d.style.transition = "transform 0.6s cubic-bezier(0.22,1,0.36,1)"
            d.style.transform  = `translateY(-${(col.length - 1) * lineH}px)`
        }))
    }
}

function animateDiffBadges(root: HTMLElement) {
    root.querySelectorAll<HTMLElement>(".diff-badge[data-target]").forEach(badge => {
        const target  = parseInt(badge.dataset.target ?? "0", 10)
        const dir     = badge.dataset.dir ?? "up"
        const isDone  = !!badge.closest(".tool-card--done")
        const badgeId = badge.dataset.badgeId ?? ""

        const d = badge.querySelector<HTMLElement>(".badge-digits")
        if (!d) return

        if (isDone) {
            const doneKey = `done:${badgeId}`
            const fileKey = fileKeyFromBadgeId(badgeId)
            const base = activeBadgeBases.get(badgeId) ?? (runningTotals.get(fileKey) ?? 0)
            // Base before this edit plus the actual count is the cumulative total.
            const to   = base + target

            if (animatedDoneBadges.has(doneKey)) {
                // Replacing innerHTML makes a fresh element that shows 0.
                const storedTo = runningTotals.get(fileKey) ?? to
                if (d.dataset.current !== String(storedTo)) animateBadge(badge, d, storedTo, storedTo, dir)
                return
            }
            animatedDoneBadges.add(doneKey)
            runningTotals.set(fileKey, to)

            const from = activeBadgeValues.get(badgeId) ?? base
            activeBadgeValues.delete(badgeId)
            activeBadgeBases.delete(badgeId)
            animateBadge(badge, d, from, to, dir)
        } else {
            const fileKey = fileKeyFromBadgeId(badgeId)

            if (!activeBadgeBases.has(badgeId))
                activeBadgeBases.set(badgeId, runningTotals.get(fileKey) ?? 0)

            const base       = activeBadgeBases.get(badgeId)!
            // What should display now.
            const cumulative = base + target
            if (d.dataset.current === String(cumulative)) return

            const from = activeBadgeValues.get(badgeId) ?? base
            activeBadgeValues.set(badgeId, cumulative)
            animateBadge(badge, d, from, cumulative, dir)
        }
    })
}

// Put where she started remembering, not where she finished.
function MemoryMarker({ done }: { done: boolean }) {
    const aiName = useAssistantName()
    return (
        <div className="memory-marker" role="status" aria-live="polite">
            <div className="memory-marker-icon" aria-hidden="true">
                <BrainIcon size={22} />
            </div>
            <div className="memory-marker-text">
                <span className="memory-marker-title">{aiName} will remember that</span>
                <span className="memory-marker-sub">
                    {done ? "Added to memory" : <>Adding to memory<span className="memory-marker-dots"><b /><b /><b /></span></>}
                </span>
            </div>
        </div>
    )
}

export default function Messages({ items, isRemembering, rememberingAt, activeThread, isInternal, agentName, processing, threadStatus }: Props) {
    const aiName = useAssistantName()
    const bottomRef  = useRef<HTMLDivElement>(null)
    const messagesEl = useRef<HTMLDivElement>(null)
    // Flips off when the user scrolls up, so reading isn't interrupted.
    const stick = useRef(true)

    // Once they have scrolled up: what is at the top of their screen and how far down it starts, from the exact line out to its message.
    const held = useRef<{ node: HTMLElement; top: number }[]>([])

    useEffect(() => {
        stick.current = true
        held.current = []
    }, [activeThread])

    const { byTimestamp: feedback, set: setFeedback, parts: partFeedback, setPart, enabled: feedbackOn } = useFeedback(activeThread)

    const [markers, setMarkers] = useState<{ at: number; done: boolean; snap: number | null }[]>([])
    const itemsRef = useRef(items)
    itemsRef.current = items
    useEffect(() => { setMarkers([]) }, [activeThread])

    // The server counts only prompts and replies, so map its count to the item after the last one it covers.
    const positionFor = (snap: number | null): number => {
        const list = itemsRef.current
        if (snap === null) return list.length === 0 ? -1 : list.length
        let seen = 0
        for (let i = 0; i < list.length; i++) {
            if (list[i].type === "userMessage" || list[i].type === "ariResponse") seen++
            if (seen >= snap) return i + 1
        }
        return list.length
    }

    useEffect(() => {
        const snap = isRemembering ? (rememberingAt ?? null) : null
        setMarkers(m => {
            const last = m[m.length - 1]
            const active = last && !last.done ? last : undefined
            if (!isRemembering)
                return active ? [...m.slice(0, -1), { ...active, done: true }] : m
            // Same sweep: only move it once the snapshot size is known.
            if (active && (active.snap === snap || snap === null))
                return m
            if (active && active.snap === null)
                return [...m.slice(0, -1), { at: positionFor(snap), done: false, snap }]
            const at = positionFor(snap)
            const closed = active ? [...m.slice(0, -1), { ...active, done: true }] : m
            // A finished notice at the same spot is reused rather than stacked.
            const prev = closed[closed.length - 1]
            if (prev && prev.done && prev.at === at) return [...closed.slice(0, -1), { at, done: false, snap }]
            return [...closed, { at, done: false, snap }]
        })
    }, [isRemembering, rememberingAt])

    // Within 80px of the bottom keeps auto-scrolling. Further up, the reader's place is held: when anything above it changes height
    // (a picture arrives, a card opens) the list is scrolled by the same amount. Done here because Safari has no scroll anchoring.
    useEffect(() => {
        const el = messagesEl.current
        if (!el) return
        let height = el.scrollHeight, clicked = 0
        const topOf = (node: HTMLElement) => node.getBoundingClientRect().top - el.getBoundingClientRect().top
        const hold = () => {
            const edge = el.getBoundingClientRect().top
            held.current = []
            let host: HTMLElement | undefined = el
            while (host && held.current.length < 6) {
                host = (Array.from(host.children) as HTMLElement[]).find(c => c.getBoundingClientRect().bottom > edge + 1)
                if (host) held.current.unshift({ node: host, top: topOf(host) })
            }
            height = el.scrollHeight
        }
        const onScroll = () => {
            // Content that shrank moves the list by itself. That isn't the reader scrolling, so it doesn't count.
            if (!stick.current && el.scrollHeight !== height) return
            stick.current = el.scrollHeight - el.scrollTop - el.clientHeight < 80
            if (!stick.current) hold()
        }
        const onResize = () => {
            if (stick.current) {
                // Opening a card at the bottom shouldn't push its top out of sight.
                if (performance.now() - clicked > 600) el.scrollTop = el.scrollHeight
                return
            }
            // The exact line may have been redrawn: then the nearest part around it that is still there is used.
            const place = held.current.find(h => h.node.isConnected)
            const moved = place ? topOf(place.node) - place.top : 0
            if (Math.abs(moved) > 1) el.scrollTop += moved
            hold()
        }
        const onClick = () => { clicked = performance.now() }
        const sizes = new ResizeObserver(onResize)
        const watchRows = () => { for (const row of el.children) sizes.observe(row) }
        const rows = new MutationObserver(watchRows)
        watchRows()
        rows.observe(el, { childList: true })
        el.addEventListener("scroll", onScroll, { passive: true })
        el.addEventListener("click", onClick, true)
        return () => {
            sizes.disconnect()
            rows.disconnect()
            el.removeEventListener("scroll", onScroll)
            el.removeEventListener("click", onClick, true)
        }
    }, [])

    // scrollIntoView would also scroll every container above it.
    useEffect(() => {
        const el = messagesEl.current
        if (!stick.current || !el) return
        const bottom = el.scrollHeight - el.clientHeight
        if (Math.abs(el.scrollTop - bottom) > 1) el.scrollTop = bottom
        const wrap = el.parentElement
        if (wrap && wrap.scrollTop !== 0) wrap.scrollTop = 0
    }, [items, processing])

    // They are plain HTML in the bubble, so their buttons are picked up here.
    useEffect(() => {
        const el = messagesEl.current
        if (!el) return
        const onClick = (e: MouseEvent) => {
            const btn = (e.target as HTMLElement).closest<HTMLElement>("[data-persona-approve],[data-persona-reject]")
            if (!btn) return
            const approve = btn.dataset.personaApprove
            const reject  = btn.dataset.personaReject
            const id      = approve ?? reject
            if (!id) return

            btn.setAttribute("disabled", "true")
            apiFetch(`/api/v1/admin/personaProposals/${encodeURIComponent(id)}/${approve ? "approve" : "reject"}`, { method: "POST" })
                .then(async r => {
                    if (r.ok) return
                    const body = await r.json().catch(() => ({ error: "" }))
                    btn.removeAttribute("disabled")
                    if (body.error) alert(body.error)
                })
                .catch(() => btn.removeAttribute("disabled"))
        }
        el.addEventListener("click", onClick)
        return () => el.removeEventListener("click", onClick)
    }, [])

    useEffect(() => {
        const el = messagesEl.current
        if (!el) return
        animateDiffBadges(el)
        const observer = new MutationObserver(() => animateDiffBadges(el))
        observer.observe(el, { childList: true, subtree: true })
        return () => observer.disconnect()
    }, [])

    type Unit =
        | { kind: "item"; item: ThreadItem; key: number }
        | { kind: "ari";  parts: ThreadItem[]; key: number }
    const units: Unit[] = []
    items.forEach((item, i) => {
        if (item.type === "ariResponse") {
            units.push({ kind: "ari", parts: [item], key: i })
        } else {
            units.push({ kind: "item", item, key: i })
        }
    })

    const markersAt = (pos: number) => markers.filter(m => m.at === pos).map((m, i) => <MemoryMarker key={`mm-${pos}-${i}`} done={m.done} />)

    return (
        <div id="messages" ref={messagesEl}>
            {units.map((u, ui) => <Fragment key={u.key}>{markersAt(u.key)}{((): React.ReactNode => {
                if (u.kind === "item") {
                    switch (u.item.type) {
                        case "userMessage":     return <UserMessage key={u.key} item={u.item} activeThread={activeThread} />
                        case "commandInput":    return <CommandInput key={u.key} item={u.item} />
                        case "commandResponse": return <CommandResponse key={u.key} item={u.item} />
                        case "engramEvent":     return <MemoryEvent key={u.key} item={u.item} />
                        default:                return null
                    }
                }
                // Kept open, with no footer, while any part still streams.
                const last = u.parts[u.parts.length - 1] as ThreadItem & Record<string, unknown>
                const anyStreaming = u.parts.some(p => (p as { isStreaming?: boolean }).isStreaming)
                const sum = (field: keyof ThreadItem) =>
                    u.parts.reduce((s, p) => s + ((p[field] as number | undefined) || 0), 0)
                const thinking = sum("thinkingSeconds"), prefill = sum("prefillSeconds")
                const typing   = sum("typingSeconds"),   total   = sum("totalSeconds")
                const recall   = sum("recallSeconds"),   tools   = sum("toolCallCount")
                const mergedData = u.parts.reduce((acc, p) => {
                    const d = (p as ThreadItem).data
                    if (!d) return acc
                    return {
                        completionTokens: (acc.completionTokens ?? 0) + (d.completionTokens ?? 0),
                        promptTokens:     (acc.promptTokens ?? 0) + (d.promptTokens ?? 0),
                        prefillTokPerSec: d.prefillTokPerSec ?? acc.prefillTokPerSec,
                    }
                }, {} as NonNullable<ThreadItem["data"]>)
                const merged = {
                    ...last,
                    content: u.parts.map(p => (p as { content?: string }).content).filter(Boolean).join("\n\n"),
                    isStreaming: anyStreaming || (ui === units.length - 1 && !!processing),
                    thinkingSeconds: thinking > 0 ? thinking : undefined,
                    prefillSeconds:  prefill  > 0 ? prefill  : undefined,
                    typingSeconds:   typing   > 0 ? typing   : undefined,
                    totalSeconds:    total    > 0 ? total    : undefined,
                    recallSeconds:   recall   > 0 ? recall   : undefined,
                    toolCallCount:   tools    > 0 ? tools    : undefined,
                    data:            Object.keys(mergedData).length > 0 ? mergedData : undefined,
                } as ThreadItem
                const isLast = ui === units.length - 1
                const review = reviewStepsOf(u.parts)
                return <Fragment key={u.key}>
                    <AriResponse item={merged} isInternal={isInternal} agentName={agentName} msgIndex={u.key}
                                 threadStatus={isLast ? threadStatus : undefined} activeThread={activeThread}
                                 feedback={feedback[merged.timestamp]} onFeedbackChange={setFeedback}
                                 parts={partFeedback[merged.timestamp] ?? []} onPartChange={setPart} feedbackOn={feedbackOn} />
                    {review && <ReviewTimeline steps={review} />}
                </Fragment>
            })()}</Fragment>)}

            {markers.filter(m => m.at === -1 || m.at >= items.length).map((m, i) => <MemoryMarker key={`mm-end-${i}`} done={m.done} />)}

            {threadStatus === "syncing" && (
                <div className="msg-row assistant" id="typing-indicator">
                    <div className="sender">{aiName}</div>
                    <div className="typing-indicator">
                        <span className="typing-prefix">Syncing</span>
                        <span className="phase-word">project files</span>
                        <div className="typing-dots"><b /><b /><b /></div>
                    </div>
                </div>
            )}

            <div ref={bottomRef} />
        </div>
    )
}
