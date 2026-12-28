import { useCallback, useEffect, useRef, useState } from "react"
import { apiFetch } from "../auth"

export interface BrowserStatus { open: boolean; waiting?: boolean; prompt?: string | null; tabs?: string[]; active?: number; shown?: number; read?: string[] }

export interface TabChoice { index?: number; id?: string; url?: string; close?: boolean }

// On a phone the chat and Ari's pages are tabs across the top, and a conversation always opens on the chat.
export const isPhone = () => window.matchMedia("(max-width: 640px)").matches

export interface BrowserSession {
    base: string | null
    status: BrowserStatus
    hidden: boolean
    setHidden: (hidden: boolean) => void
    show: () => void
    toggle: () => void
    refresh: () => Promise<void>
    // Index or id picks an open tab, url opens a page she read. The count goes up each time, so the picture reconnects.
    pick: (tab: TabChoice) => Promise<boolean>
    picked: number
}

// Shared by the header button, the docked pane and the cards.
export function useBrowserSession(activeThread: string | null): BrowserSession {
    const [status, setStatus] = useState<BrowserStatus>({ open: false })
    const [hidden, setHidden] = useState(isPhone)
    const [allowed, setAllowed] = useState(false)
    const [picked, setPicked] = useState(0)
    const wasWaiting = useRef(false)

    const base = activeThread ? `/api/v1/threads/${activeThread}/browser` : null

    useEffect(() => {
        setStatus({ open: false })
        setHidden(isPhone())
    }, [activeThread])

    const baseRef = useRef(base)
    baseRef.current = base
    const refresh = useCallback(async () => {
        if (!base) return
        try {
            const r = await apiFetch(base)
            if (baseRef.current === base) setAllowed(r.ok)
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

    useEffect(() => { if (!status.open && isPhone()) setHidden(true) }, [status.open])

    useEffect(() => {
        if (status.waiting && !wasWaiting.current && !isPhone()) setHidden(false)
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
    const pick = useCallback(async (tab: object) => {
        if (!base) return false
        const r = await apiFetch(base + "/tab", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(tab) }).catch(() => null)
        await refresh()
        setPicked(n => n + 1)
        return !!r?.ok
    }, [base, refresh])

    // The cards for pages she read. Where her browser can't be used they stay ordinary links.
    const opening = useRef(false)
    useEffect(() => {
        if (!base || !allowed) return
        const onClick = async (e: MouseEvent) => {
            const link = (e.target as Element | null)?.closest?.<HTMLAnchorElement>("a[data-open-page]")
            if (!link || e.defaultPrevented || e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return
            e.preventDefault()
            if (opening.current) return
            opening.current = true
            link.setAttribute("aria-busy", "true")
            try {
                const opened = await pick({ url: link.href })
                if (baseRef.current !== base) return
                if (opened) setHidden(false)
                else window.open(link.href, "_blank", "noopener")
            } finally {
                opening.current = false
                link.removeAttribute("aria-busy")
            }
        }
        document.addEventListener("click", onClick)
        return () => document.removeEventListener("click", onClick)
    }, [base, allowed, pick])
    return { base, status, hidden, setHidden, show, toggle, refresh, pick, picked }
}
