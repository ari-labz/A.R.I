import { apiFetch } from "./auth"

// Being open isn't being read: a computer left on a chat stopped the phone being told about replies. So a reply only counts as seen
// on a screen that is showing and was touched, typed on or scrolled in the last while.
const ATTENTIVE_MS = 2 * 60 * 1000

let lastInput = Date.now()
let waiting: string | null = null

function attentive(): boolean {
    return document.visibilityState === "visible" && Date.now() - lastInput < ATTENTIVE_MS
}

/** Tells the server someone is looking at this chat, now or as soon as they come back to this screen. */
export function markSeen(threadKey: string | null): void {
    if (!threadKey) return
    if (!attentive()) { waiting = threadKey; return }
    waiting = null
    apiFetch(`/api/v1/threads/${threadKey}/seen`, { method: "POST" }).catch(() => {})
}

/** The chat on screen, so coming back to a different one doesn't mark the old one. */
export function followInput(activeThread: () => string | null): () => void {
    const noticed = () => {
        lastInput = Date.now()
        if (waiting && waiting === activeThread()) markSeen(waiting)
    }
    const names = ["pointerdown", "pointermove", "keydown", "touchstart", "wheel"]
    names.forEach(n => window.addEventListener(n, noticed, { passive: true }))
    return () => names.forEach(n => window.removeEventListener(n, noticed))
}

/** Bringing the app back to the front is looking at it. */
export function cameBack(threadKey: string | null): void {
    lastInput = Date.now()
    markSeen(threadKey)
}
