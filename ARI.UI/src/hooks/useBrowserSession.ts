import { useCallback, useEffect, useRef, useState } from "react"
import { apiFetch } from "../auth"

export interface BrowserStatus { open: boolean; waiting?: boolean; prompt?: string | null; tabs?: string[]; active?: number; shown?: number; read?: string[] }

export interface BrowserSession {
    base: string | null
    status: BrowserStatus
    hidden: boolean
    setHidden: (hidden: boolean) => void
    show: () => void
    toggle: () => void
    refresh: () => Promise<void>
}

// Shared by the header button, the docked pane and the cards.
export function useBrowserSession(activeThread: string | null): BrowserSession {
    const [status, setStatus] = useState<BrowserStatus>({ open: false })
    const [hidden, setHidden] = useState(false)
    const wasWaiting = useRef(false)

    const base = activeThread ? `/api/v1/threads/${activeThread}/browser` : null

    useEffect(() => {
        setStatus({ open: false })
        setHidden(false)
    }, [activeThread])

    const baseRef = useRef(base)
    baseRef.current = base
    const refresh = useCallback(async () => {
        if (!base) return
        try {
            const r = await apiFetch(base)
            const next = r.ok ? await r.json() : { open: false }
            if (baseRef.current === base) setStatus(next)
        } catch { /* server busy */ }
    }, [base])

    useEffect(() => {
        if (!base) return
        refresh()
        const t = setInterval(refresh, 2000)
        return () => clearInterval(t)
    }, [base, refresh])

    useEffect(() => {
        if (status.waiting && !wasWaiting.current) setHidden(false)
        wasWaiting.current = !!status.waiting
    }, [status.waiting])

    useEffect(() => {
        const onClick = (e: MouseEvent) => { if ((e.target as Element | null)?.closest?.("[data-open-browser]")) setHidden(false) }
        const onKey = (e: KeyboardEvent) => {
            if ((e.key === "Enter" || e.key === " ") && (e.target as Element | null)?.closest?.("[data-open-browser]")) {
                e.preventDefault()
                setHidden(false)
            }
        }
        document.addEventListener("click", onClick)
        document.addEventListener("keydown", onKey)
        return () => {
            document.removeEventListener("click", onClick)
            document.removeEventListener("keydown", onKey)
        }
    }, [])

    const show = useCallback(() => setHidden(false), [])
    const toggle = useCallback(() => setHidden(h => !h), [])
    return { base, status, hidden, setHidden, show, toggle, refresh }
}
