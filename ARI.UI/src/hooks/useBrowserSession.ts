import { useCallback, useEffect, useRef, useState } from "react"
import { apiFetch } from "../auth"

export interface BrowserStatus { open: boolean; waiting?: boolean; prompt?: string | null; tabs?: string[]; active?: number }

export interface BrowserSession {
    base: string | null
    status: BrowserStatus
    hidden: boolean
    setHidden: (hidden: boolean) => void
    show: () => void
    toggle: () => void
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

    useEffect(() => {
        if (!base) return
        let stop = false
        const tick = async () => {
            try {
                const r = await apiFetch(base)
                if (!stop && r.ok) setStatus(await r.json())
                else if (!stop) setStatus({ open: false })
            } catch { /* server busy */ }
        }
        tick()
        const t = setInterval(tick, 2000)
        return () => {
            stop = true
            clearInterval(t)
        }
    }, [base])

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
    return { base, status, hidden, setHidden, show, toggle }
}
