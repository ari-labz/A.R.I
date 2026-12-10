import { useEffect, useRef, useState } from "react"
import { apiFetch } from "../auth"

interface RunningTask { kind: "image" | "task"; label: string; started: string }

const POLL_MS = 3000

function elapsed(started: string, now: number): string {
    const s = Math.max(0, Math.floor((now - new Date(started).getTime()) / 1000))
    return `${Math.floor(s / 60)}:${String(s % 60).padStart(2, "0")}`
}

// Background work (images, subagents, async tools) still running in this chat.
export default function RunningTasks({ threadId, refreshKey }: { threadId: string | null; refreshKey: number }) {
    const [tasks, setTasks] = useState<RunningTask[]>([])
    const [open, setOpen]   = useState(false)
    const [now, setNow]     = useState(Date.now())
    const wrapRef = useRef<HTMLDivElement>(null)

    useEffect(() => {
        setTasks([])
        if (!threadId) return
        let stopped = false
        const load = async () => {
            try {
                const r = await apiFetch(`/api/v1/threads/${encodeURIComponent(threadId)}/tasks`)
                if (r.ok && !stopped) setTasks(((await r.json()).tasks ?? []) as RunningTask[])
            } catch { /* try again next tick */ }
        }
        load()
        const id = setInterval(load, POLL_MS)
        return () => { stopped = true; clearInterval(id) }
    }, [threadId, refreshKey])

    useEffect(() => {
        if (tasks.length === 0) { setOpen(false); return }
        const id = setInterval(() => setNow(Date.now()), 1000)
        return () => clearInterval(id)
    }, [tasks.length])

    useEffect(() => {
        if (!open) return
        const close = (e: MouseEvent) => { if (!wrapRef.current?.contains(e.target as Node)) setOpen(false) }
        document.addEventListener("mousedown", close)
        return () => document.removeEventListener("mousedown", close)
    }, [open])

    if (tasks.length === 0) return null
    const label = `${tasks.length} running task${tasks.length === 1 ? "" : "s"}`
    return (
        <div id="running-tasks" ref={wrapRef}>
            {open && (
                <ul id="running-tasks-list">
                    {tasks.map((t, i) => (
                        <li key={i}>
                            <span className="running-task-spinner" aria-hidden="true" />
                            <span className="running-task-label">{t.label}</span>
                            <span className="running-task-time">{elapsed(t.started, now)}</span>
                        </li>
                    ))}
                </ul>
            )}
            <button type="button" id="running-tasks-pill" aria-expanded={open} onClick={() => setOpen(o => !o)}>
                <span className="running-task-dot" aria-hidden="true" />
                {label}
                <svg width="12" height="12" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2.5" aria-hidden="true">
                    <path d={open ? "M6 9l6 6 6-6" : "M6 15l6-6 6 6"} />
                </svg>
            </button>
        </div>
    )
}
