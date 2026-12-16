import { useState, useCallback, useRef } from "react"
import { env } from "../env"
import { apiFetch } from "../auth"

export type PipelineKind = "dialogue" | "code" | "speech" | "dream"

// expired is a saved conversation that is no longer live.
export type ThreadState = "unread" | "active" | "streaming" | "inactive" | "dormant" | "deleted" | "expired"

export interface ThreadEntry {
    key:          string
    isInternal:   boolean
    agentName:    string | null
    isCodeMode:   boolean
    pipeline:     PipelineKind
    state:        ThreadState
    status?:      ThreadStatus
    personaId?:   string
    lastMessageAt: string
    projectName?: string | null
    projectId?:   string | null
    title?:       string | null
    // Only for admins, on threads that belong to another user.
    ownerName?:   string | null
    // Its commands run on that machine.
    desktopBound?:     boolean
    desktopConnected?: boolean
}

export type StorageBackend = "ServerFs" | "RemoteFs"

export interface Project {
    id:           string
    name:         string
    description:  string
    instructions: string
    category:     string
    backend:      StorageBackend
    rootPath:     string | null
    // What a new chat in the project runs on.
    chatPipeline?: string
    // So chats outside the desktop app can use them.
    serverCopy?:   boolean
}

export function useThreads() {
    const [threads, setThreads] = useState<ThreadEntry[]>([])

    const load = useCallback(async () => {
        try {
            const res = await apiFetch("/api/v1/threads")
            if (!res.ok) return
            const data: ThreadEntry[] = await res.json()
            setThreads(data)
        } catch { /* ignore */ }
    }, [])

    return { threads, load }
}

// Serialised polymorphically by the server; type is the discriminator.
export interface ContentBlock {
    type:       string
    state:      number
    isVisible:  boolean
    text?:      string
    fileName?:  string
    path?:      string
    pattern?:   string
    command?:   string
    task?:      string
    project?:   string
    added?:     number
    removed?:   number
    patch?:     string
    query?:           string
    results?:         number
    enginesDown?:     number
    nothingRelevant?: boolean
    url?:             string
    title?:           string
    count?:     number
    partial?:   boolean
    report?:    string
    name?:      string
    wait?:      boolean
    replied?:   boolean
    label?:     string
    blocks?:    ContentBlock[]
}

export interface ThreadItem {
    type:            string
    content:         string
    blocks?:         ContentBlock[]
    username?:       string
    // So the sender can tell its own optimistic copy from the stored one.
    clientId?:       string
    timestamp:       string
    thinkingSeconds?: number
    prefillSeconds?:  number
    typingSeconds?:   number
    totalSeconds?:    number
    recallSeconds?:  number
    toolCallCount?:  number
    webSources?:     { url: string; content?: string }[]
    recallNotes?:    string
    data?: {
        completionTokens?: number
        promptTokens?:     number
        prefillTokPerSec?: number
    }
    contextSummary?: string
    input?:          string
    response?:       string
    changes?:        MemoryChange[]
    attachments?:    Attachment[]
    isImage?:        boolean
    mimeType?:       string
    name?:           string
    isStreaming?:    boolean
    continued?:      boolean
    truncated?:      boolean
}

export interface MemoryChange {
    title:   string
    url:     string | null
    op:      string
    summary: string
}

export interface Attachment {
    // Absent for promoted (non-image) scratchpad text files.
    id?:      string
    name:     string
    isImage:  boolean
    mimeType: string | null
    content:  string | null
    // Thread scratchpad and project file attachments served by the API.
    url?:     string
}

export async function createThread(projectId?: string | null, pipeline?: string | null): Promise<string> {
    return (await createThreadWithMode(projectId, pipeline)).key
}

export async function createThreadWithMode(projectId?: string | null, pipeline?: string | null): Promise<{ key: string; isCodeMode: boolean }> {
    const res = await apiFetch("/api/v1/threads", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ projectId: projectId ?? null, desktop: env.isDesktop, pipeline: pipeline ?? null }),
    })
    const { key, isCodeMode } = await res.json()
    return { key, isCodeMode: isCodeMode === true }
}

// The server runs Engram before deleting it.
export async function closeThread(key: string): Promise<boolean> {
    const res = await apiFetch(`/api/v1/threads/${key}`, { method: "DELETE" })
    if (res.ok)
        await window.ARIE2EE?.forgetMedia?.(key)
    return res.ok
}

// Only this user's view changes; it stays saved.
export async function hideThread(key: string, hide = true): Promise<boolean> {
    const res = await apiFetch(`/api/v1/threads/${key}/hide?hide=${hide}`, { method: "POST" })
    return res.ok
}

// Also stops auto-renaming.
export async function renameThread(key: string, title: string): Promise<boolean> {
    const res = await apiFetch(`/api/v1/threads/${key}/title`, {
        method: "PUT",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ title }),
    })
    return res.ok
}

export async function loadHistory(key: string, raw = false): Promise<ThreadItem[]> {
    const url = raw ? `/api/v1/threads/${key}/messages?raw=true` : `/api/v1/threads/${key}/messages`
    const res = await apiFetch(url)
    if (!res.ok) throw new Error(`HTTP ${res.status}`)
    return res.json()
}

export interface ThreadDetail {
    key:           string
    state:         ThreadState
    // A pipeline kind, or the id of the graph it was switched to.
    pipeline:      PipelineKind | string
    isInternal:    boolean
    lastMessageAt: string
    history:       ThreadItem[]
}

export async function fetchThread(key: string): Promise<ThreadDetail | null> {
    try {
        const [info, messages] = await Promise.all([apiFetch(`/api/v1/threads/${key}`), apiFetch(`/api/v1/threads/${key}/messages`)])
        if (!info.ok || !messages.ok) return null
        return { ...(await info.json()), history: await messages.json() }
    } catch { return null }
}

export function pollThreadWhileStreaming(
    key: string,
    onUpdate: (detail: ThreadDetail) => void,
): () => void {
    let active = true
    let handle: ReturnType<typeof setTimeout>

    async function tick() {
        if (!active) return
        const detail = await fetchThread(key)
        if (!active) return
        if (detail) {
            onUpdate(detail)
            if (detail.state === "streaming") {
                handle = setTimeout(tick, 150)
                return
            }
        }
        active = false
    }

    tick()
    return () => {
        active = false
        clearTimeout(handle)
    }
}

export function openWatchStream(
    key: string,
    onEvent: (data: WatchEvent) => void,
    onError: () => void,
): EventSource {
    const es = new EventSource(`/api/v1/threads/${key}/watch`)
    es.onmessage = e => {
        try { onEvent(JSON.parse(e.data)) } catch { /* ignore */ }
    }
    es.onerror = onError
    return es
}

export type ThreadStatus = "idle" | "prefilling" | "thinking" | "typing" | "remembering" | "researching" | "syncing" | "generating" | "waiting" | "working"

export interface WatchEvent {
    deleted?:    boolean
    status?:     ThreadStatus
    // Separate from status, so a reply can stream while it saves.
    remembering?: boolean
    // Messages the snapshot being saved covers, so its notice sits where it was taken.
    rememberingAt?: number | null
    isCodeMode?: boolean
    // Null once answered.
    approval?:   { id: string; title: string; command: string; segment?: import("../commandApproval").SegmentInfo | null } | null
}

export interface AppEvent {
    type:       "newThread" | "streaming" | "streamingFinished" | "threadDeleted" | "threadExpired" | "threadUpdated" | "threadBound" | "projectsChanged" | "imageReady" | "incomingCall" | "callEnded"
    threadKey:  string
    text?:      string | null
}

export function openEventStream(
    onEvent: (data: AppEvent) => void,
    onError: () => void,
): EventSource {
    const es = new EventSource("/api/v1/events")
    es.onmessage = e => {
        try { onEvent(JSON.parse(e.data)) } catch { /* ignore */ }
    }
    es.onerror = onError
    return es
}

export function useTypingHeartbeat(getThreadKey: () => string | null) {
    const timer = useRef<ReturnType<typeof setInterval> | null>(null)

    function send() {
        const key = getThreadKey()
        if (!key) return
        apiFetch(`/api/v1/threads/${key}/typing`, { method: "POST" }).catch(() => {})
    }

    function start() {
        if (timer.current) return
        send()
        timer.current = setInterval(send, 3000)
    }

    function stop() {
        if (timer.current) {
            clearInterval(timer.current)
            timer.current = null
        }
    }

    return { start, stop }
}
