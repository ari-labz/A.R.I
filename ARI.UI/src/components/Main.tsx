import type { PersonaOption } from "./PersonaPicker"
import { useState, useRef, useCallback, useEffect, useMemo } from "react"
import type { PipelineOption } from "../hooks/usePipelines"
import Messages from "./Messages"
import InputArea from "./InputArea"
import ThreadPanel from "./ThreadPanel"
import DropOverlay from "./DropOverlay"
import BrowserPane, { BrowserButton, BrowserNeedsYou, PhoneTabs } from "./BrowserPane"
import { useBrowserSession } from "../hooks/useBrowserSession"
import Hud, { type HudWindow } from "./Hud"
import CallBar from "./CallBar"
import EditWindows, { editWindowsFrom, pageWindow, type EditWin } from "./EditWindows"
import type { AppMode, PendingAttachment } from "../App"
import type { ThreadItem, Attachment, Project } from "../hooks/useThreads"
import { apiFetch } from "../auth"

interface Command { cmd: string; desc: string }

interface Props {
    mode:          AppMode
    codeMode:      boolean
    shieldMode:    boolean
    planProposed:  boolean
    items:         ThreadItem[]
    isRemembering: boolean
    rememberingAt?: number | null
    isStreaming:   boolean
    threadStatus?: "idle" | "prefilling" | "thinking" | "typing" | "remembering" | "researching" | "syncing" | "generating" | "waiting" | "working"
    activeThread:  string | null
    isInternal:    boolean
    agentName:     string | null
    sidebarCollapsed: boolean
    onOpenSidebar: () => void
    onSetSidebarCollapsed: (collapsed: boolean) => void
    pendingAttach: PendingAttachment[]
    threadAttach:  Attachment[]
    onSend:        (text: string) => void
    onUploadThreadFiles:  (files: File[]) => Promise<string[]>
    onUploadMessageFiles: (files: File[]) => void
    onRemoveThreadAttach: (name: string) => void
    onRemoveMessageAttach: (name: string) => void
    onHeartbeatStart:  () => void
    onHeartbeatStop:   () => void
    safetyMode:        boolean
    onToggleSafety:    () => void
    commands:         Command[]
    projects:         Project[]
    selectedProject:  string | null
    onProjectChange:  (id: string | null) => void
    pipelines:        PipelineOption[]
    selectedPipeline: string | null
    onPipelineChange: (id: string | null) => void
    speechMode:       boolean
    onBeginSpeech:    () => void
    speechCaption:    string | null
    speechState:      "idle" | "listening" | "thinking" | "speaking"
    speechInCall:     boolean
    speechMuted:      boolean
    // When the current call began (ms); windows come from replies after it.
    speechCallStart:  number
    onSpeechMute:     () => void
    onHangUp:         () => void
    speechLevels:     { current: number[] }
    speechMic:        { current: number }
    serverReady:      boolean
    devMode:          boolean
    personas:         PersonaOption[]
    personaId:        string
    onChoosePersona:  (id: string) => void
}

export default function Main({
    mode, codeMode, shieldMode, planProposed, items, isRemembering, rememberingAt, isStreaming, threadStatus,
    activeThread, isInternal, agentName,
    sidebarCollapsed, onOpenSidebar, onSetSidebarCollapsed,
    pendingAttach, threadAttach,
    onSend, onUploadThreadFiles, onUploadMessageFiles,
    onRemoveThreadAttach, onRemoveMessageAttach,
    onHeartbeatStart, onHeartbeatStop, commands,
    projects, selectedProject, onProjectChange,
    pipelines, selectedPipeline, onPipelineChange,
    speechMode, onBeginSpeech, speechCaption, speechState,
    speechInCall, speechMuted, speechCallStart, onSpeechMute, onHangUp, speechLevels, speechMic,
    safetyMode, onToggleSafety, serverReady, devMode, personas, personaId, onChoosePersona,
}: Props) {
    const [threadPanelOpen, setThreadPanelOpen] = useState(false)
    const [closedWindows,   setClosedWindows]   = useState<Set<string>>(new Set())
    useEffect(() => { setClosedWindows(new Set()) }, [speechCallStart])
    const hudWindows = useMemo(
        () => speechInCall ? hudWindowsFrom(items, speechCallStart).filter(w => !closedWindows.has(w.id)) : [],
        [items, speechInCall, speechCallStart, closedWindows])
    const [reopened,    setReopened]    = useState<EditWin | null>(null)
    const [closedPages, setClosedPages] = useState<Set<string>>(new Set())
    const userTurns = useMemo(() => items.filter(i => i.type === "userMessage").length, [items])
    useEffect(() => {
        setReopened(null)
        setClosedPages(new Set())
    }, [userTurns, activeThread])
    useEffect(() => {
        const open = (e: Event) => {
            const card = (e.target as HTMLElement | null)?.closest?.<HTMLElement>(".ari-visual-card")
            if (!card || (e instanceof KeyboardEvent && e.key !== "Enter")) return
            const w = pageWindow(card.dataset.visualSrc ?? "", card.dataset.visualName ?? "page")
            setClosedPages(c => {
                const n = new Set(c)
                n.delete(w.id)
                return n
            })
            setReopened(w)
        }
        document.addEventListener("click", open)
        document.addEventListener("keydown", open)
        return () => {
            document.removeEventListener("click", open)
            document.removeEventListener("keydown", open)
        }
    }, [])
    const liveEdits = useMemo(() => {
        if (speechMode) return []
        const wins = editWindowsFrom(items).filter(w => !closedPages.has(w.id))
        return reopened && !closedPages.has(reopened.id) && !wins.some(w => w.id === reopened.id) ? [...wins, reopened] : wins
    }, [items, speechMode, reopened, closedPages])
    const [shownEdits, setShownEdits] = useState(liveEdits)
    const [leaving, setLeaving] = useState(false)
    useEffect(() => {
        if (liveEdits.length) {
            setShownEdits(liveEdits)
            setLeaving(false)
            return
        }
        if (!shownEdits.length) return
        setLeaving(true)
        const t = window.setTimeout(() => {
            setShownEdits([])
            setLeaving(false)
        }, 900)
        return () => clearTimeout(t)
        // eslint-disable-next-line react-hooks/exhaustive-deps
    }, [liveEdits])
    const browser = useBrowserSession(activeThread)
    // The browser is a window like the edits, so it opens the windows' side too.
    const browserShown = Boolean(browser.base && browser.status.open && !browser.hidden)
    const editsOpen = (shownEdits.length > 0 || browserShown) && !leaving
    const mainRef = useRef<HTMLDivElement>(null)
    useEffect(() => {
        const el = mainRef.current
        if (!el) return
        const measure = () => {
            const colMax = parseFloat(getComputedStyle(el).getPropertyValue("--col-max")) || 760
            const target = Math.min(el.clientWidth * 0.6, colMax + 48)
            el.style.setProperty("--header-shift", `${(el.clientWidth - target) / 2}px`)
        }
        measure()
        const ro = new ResizeObserver(measure)
        ro.observe(el)
        return () => ro.disconnect()
    }, [])
    const sidebarFoldedForEdits = useRef(false)
    useEffect(() => {
        if (editsOpen && !sidebarCollapsed) {
            sidebarFoldedForEdits.current = true
            onSetSidebarCollapsed(true)
        }
        else if (!editsOpen && !shownEdits.length && sidebarFoldedForEdits.current) {
            sidebarFoldedForEdits.current = false
            onSetSidebarCollapsed(false)
        }
        // eslint-disable-next-line react-hooks/exhaustive-deps
    }, [editsOpen, shownEdits.length])
    const [dropVisible,     setDropVisible]     = useState(false)
    const [dropHovering,    setDropHovering]    = useState(false)
    const dragCounterRef = useRef(0)
    const threadFileRef  = useRef<HTMLInputElement>(null)

    useEffect(() => { setThreadPanelOpen(false) }, [activeThread])

    const handleDragEnter = useCallback((e: DragEvent) => {
        if (!e.dataTransfer?.types?.includes("Files")) return
        e.preventDefault()
        dragCounterRef.current++
        setDropVisible(true)
    }, [])
    const handleDragLeave = useCallback(() => {
        dragCounterRef.current--
        if (dragCounterRef.current <= 0) {
            dragCounterRef.current = 0
            setDropVisible(false)
            setDropHovering(false)
        }
    }, [])
    const handleDragOver = useCallback((e: DragEvent) => {
        if (e.dataTransfer?.types?.includes("Files")) e.preventDefault()
    }, [])
    const handleDrop = useCallback((e: DragEvent) => {
        e.preventDefault()
        dragCounterRef.current = 0
        setDropVisible(false)
        setDropHovering(false)
    }, [])

    useEffect(() => {
        document.addEventListener("dragenter", handleDragEnter)
        document.addEventListener("dragleave", handleDragLeave)
        document.addEventListener("dragover",  handleDragOver)
        document.addEventListener("drop",      handleDrop)
        return () => {
            document.removeEventListener("dragenter", handleDragEnter)
            document.removeEventListener("dragleave", handleDragLeave)
            document.removeEventListener("dragover",  handleDragOver)
            document.removeEventListener("drop",      handleDrop)
        }
    }, [handleDragEnter, handleDragLeave, handleDragOver, handleDrop])

    // Escape stops the turn but keeps the partial work.
    useEffect(() => {
        function onKey(e: KeyboardEvent) {
            if (e.key !== "Escape" || !isStreaming || !activeThread) return
            apiFetch(`/api/v1/threads/${activeThread}/interrupt`, { method: "POST" }).catch(() => {})
        }
        document.addEventListener("keydown", onKey)
        return () => document.removeEventListener("keydown", onKey)
    }, [isStreaming, activeThread])

    // An .ari file is a plugin to install, not an attachment.
    function takePluginFiles(files: File[]): boolean {
        const pkg = files.find(f => /\.ari$/i.test(f.name))
        if (!pkg) return false
        if (!window.confirm(`Install ${pkg.name}?\n\nA plugin is code that runs on this machine with full access to ARI. Only install ones you trust. It arrives switched off; turn it on from the Plugins page.`)) return true
        apiFetch("/api/v1/admin/plugins/install", { method: "POST", headers: { "Content-Type": "application/octet-stream" }, body: pkg })
            .then(async r => {
                const j = await r.json().catch(() => ({} as { error?: string; id?: string }))
                window.alert(r.ok ? `Installed. It's switched off: open Plugins in the control panel to turn on ${j.id}.` : (j.error || "The install failed."))
            })
            .catch(() => window.alert("The install failed."))
        return true
    }

    function handleDropMessage(files: File[]) {
        dragCounterRef.current = 0
        setDropVisible(false)
        setDropHovering(false)
        if (files.length && !takePluginFiles(files)) onUploadMessageFiles(files)
    }


    const mainClasses = [
        mode === "active" ? "active" : "",
        codeMode ? "code-mode" : "",
        speechMode ? "speech-mode" : "",
        editsOpen ? "with-windows" : "",
        editsOpen && (browserShown || shownEdits.some(w => w.visual)) ? "with-page" : "",
        editsOpen && browserShown ? "with-browser" : "",
        browser.status.open ? "with-tabs" : "",
    ].filter(Boolean).join(" ")

    return (
        <div id="main" ref={mainRef} className={mainClasses}>
            {/* floating toggle when sidebar collapsed */}
            <button
                id="topbar-toggle"
                className={sidebarCollapsed ? "visible" : ""}
                title="Open sidebar"
                onClick={onOpenSidebar}
            >
                <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
                    <rect x="3" y="3" width="18" height="18" rx="2"/><path d="M9 3v18"/>
                </svg>
            </button>

            {devMode && (
                <span id="dev-chip" tabIndex={0} aria-label="Dev mode is on">
                    <i aria-hidden="true" />DEV MODE
                    <span className="dev-chip-tip" role="tooltip">Dev mode is on. Conversations in dev mode are not saved and are lost when ARI restarts.</span>
                </span>
            )}
            <PhoneTabs session={browser} />
            <div id="chat-col">
                {/* animated logo header */}
                <div id="main-header">
                    <div id="header-logos">
                        <img id="main-logo" src="/images/logo-black.png?v=2" alt="A·R·I" />
                        <img id="code-logo" src="/images/BlackCode.png?v=2" alt="Code" />
                    </div>
                    <BrowserButton session={browser} />
                </div>

                {/* messages + thread panel zone */}
                <div id="messages-wrap">
                    <DropOverlay
                        visible={dropVisible}
                        hovering={dropHovering}
                        onDropMessage={handleDropMessage}
                    />

                    <button
                        id="btn-open-thread-panel"
                        className={threadPanelOpen ? "hidden" : ""}
                        title="Open thread panel"
                        onClick={() => setThreadPanelOpen(true)}
                    >
                        <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
                            <rect x="3" y="3" width="18" height="18" rx="2"/><path d="M15 3v18"/>
                        </svg>
                    </button>

                    {speechMode && activeThread ? (
                        <Hud
                            state={!speechInCall || (speechMuted && speechState === "listening") ? "idle" : speechState}
                            caption={speechCaption}
                            windows={hudWindows}
                            onCloseWindow={id => setClosedWindows(prev => new Set(prev).add(id))}
                            inCall={speechInCall}
                            muted={speechMuted}
                            onMute={onSpeechMute}
                            onHangUp={onHangUp}
                            onCall={onBeginSpeech}
                            levels={speechLevels}
                            mic={speechMic}
                        />
                    ) : (
                        <Messages
                            items={items}
                            isRemembering={isRemembering}
                            rememberingAt={rememberingAt}
                            activeThread={activeThread}
                            isInternal={isInternal}
                            agentName={agentName}
                            processing={isStreaming}
                            threadStatus={threadStatus}
                        />
                    )}

                    <ThreadPanel
                        open={threadPanelOpen}
                        attachments={threadAttach}
                        activeThread={activeThread}
                        onClose={() => setThreadPanelOpen(false)}
                        onAttach={() => threadFileRef.current?.click()}
                        onRemove={onRemoveThreadAttach}
                    />
                    <input
                        ref={threadFileRef} type="file" multiple
                        style={{ display: "none" }}
                        onChange={e => {
                            if (e.target.files?.length) onUploadThreadFiles([...e.target.files])
                            e.target.value = ""
                        }}
                    />
                </div>

                <BrowserNeedsYou session={browser} />

                {speechInCall && !speechMode && (
                    <CallBar state={speechState} caption={speechCaption} muted={speechMuted} onMute={onSpeechMute} onHangUp={onHangUp} />
                )}
                {!isInternal && !(speechMode && activeThread) && (
                    <InputArea
                        isStreaming={isStreaming}
                        planProposed={planProposed}
                        pendingAttach={pendingAttach}
                        commands={commands}
                        projects={projects}
                        selectedProject={selectedProject}
                        onProjectChange={onProjectChange}
                        pipelines={pipelines}
                        selectedPipeline={selectedPipeline}
                        onPipelineChange={onPipelineChange}
                        onBeginSpeech={onBeginSpeech}
                        inCall={speechInCall}
                        threadLocked={activeThread !== null}
                        serverReady={serverReady}
                        onSend={onSend}
                        onUploadFiles={onUploadMessageFiles}
                        onRemoveAttach={onRemoveMessageAttach}
                        onHeartbeatStart={onHeartbeatStart}
                        onHeartbeatStop={onHeartbeatStop}
                        codeMode={shieldMode}
                        activeThread={activeThread}
                        tasksRefreshKey={items.length}
                        safetyMode={safetyMode}
                        onToggleSafety={onToggleSafety}
                        personas={personas}
                        personaId={personaId}
                        onChoosePersona={onChoosePersona}
                    />
                )}
            </div>

            {(shownEdits.length > 0 || browserShown) && <EditWindows windows={shownEdits} leaving={leaving}
                onClose={id => setClosedPages(c => new Set([...c, id]))}
                extra={browserShown ? <BrowserPane session={browser} /> : undefined} />}
        </div>
    )
}

const VISUAL_MARK = /<!--ari-visual:([^:]+):([^>]+?)-->/g
const IMAGE_MARK  = /<!--ari-image:([^>]+):([^:>]+?)-->/g   // split at the last colon: chat IDs can hold one
function hudWindowsFrom(items: ThreadItem[], since: number): HudWindow[] {
    const found = new Map<string, HudWindow>()
    for (const item of items) {
        if (item.type !== "ariResponse" || Date.parse(item.timestamp) < since - 2000) continue
        const text = [item.content, ...(item.blocks ?? []).map(b => b.text ?? "")].join("\n")
        for (const [re, kind] of [[VISUAL_MARK, "visual"], [IMAGE_MARK, "image"]] as const) {
            for (const [, threadKey, file] of text.matchAll(re)) {
                const src = kind === "image"
                    ? `/api/v1/threads/${encodeURIComponent(threadKey)}/scratchpad/${encodeURIComponent(file)}`
                    : `/api/v1/threads/${encodeURIComponent(threadKey)}/files/content?path=${encodeURIComponent(file)}`
                // The same title updates in place.
                found.delete(src)
                found.set(src, { id: src, kind, src, title: file.replace(/\.[a-z0-9]+$/i, "").replace(/[-_]+/g, " ") })
            }
        }
    }
    return [...found.values()]
}
