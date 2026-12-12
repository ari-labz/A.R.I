import { useRef, useEffect, useState, type KeyboardEvent } from "react"
import { useAssistantName } from "../hooks/useAssistantName"
import type { PipelineOption } from "../hooks/usePipelines"
import type { PendingAttachment } from "../App"
import type { Project } from "../hooks/useThreads"
import PipelineSelector from "./PipelineSelector"
import ThinkingEffort from "./ThinkingEffort"
import type { PersonaOption } from "./PersonaPicker"
import RunningTasks from "./RunningTasks"

interface Command { cmd: string; desc: string }

interface Props {
    isStreaming:      boolean
    planProposed:     boolean
    pendingAttach:    PendingAttachment[]
    commands:         Command[]
    projects:         Project[]
    selectedProject:  string | null
    onProjectChange:  (id: string | null) => void
    pipelines:        PipelineOption[]
    selectedPipeline: string | null
    onPipelineChange: (id: string | null) => void
    onBeginSpeech:    () => void
    inCall:           boolean
    threadLocked:     boolean
    // The composer says why rather than failing on send.
    serverReady:      boolean
    onSend:           (text: string) => void
    onUploadFiles:    (files: File[]) => void
    onRemoveAttach:   (idOrName: string) => void
    onHeartbeatStart: () => void
    onHeartbeatStop:  () => void
    codeMode:         boolean
    safetyMode:       boolean
    onToggleSafety:   () => void
    personas:         PersonaOption[]
    personaId:        string
    onChoosePersona:  (id: string) => void
    // The chat whose background tasks show above the composer.
    activeThread?:    string | null
    tasksRefreshKey?: number
}

function fileExtLabel(name: string) {
    const dot = name.lastIndexOf(".")
    return dot >= 0 ? name.slice(dot + 1).toUpperCase().slice(0, 4) : "FILE"
}

export default function InputArea({
    isStreaming, planProposed, pendingAttach, commands,
    projects, selectedProject, onProjectChange,
    pipelines, selectedPipeline, onPipelineChange, onBeginSpeech, inCall, threadLocked, serverReady,
    onSend, onUploadFiles, onRemoveAttach,
    onHeartbeatStart, onHeartbeatStop,
    codeMode, safetyMode, onToggleSafety,
    activeThread = null, tasksRefreshKey = 0,
}: Props) {
    const aiName = useAssistantName()
    const [input, setInput]         = useState("")
    const [amending, setAmending]   = useState(false)
    const [cmdMatches, setCmdMatches] = useState<Command[]>([])
    const [cmdIndex, setCmdIndex]   = useState(-1)
    const textareaRef  = useRef<HTMLTextAreaElement>(null)
    const fileInputRef = useRef<HTMLInputElement>(null)
    const wrapRef      = useRef<HTMLDivElement>(null)
    const submitting   = useRef(false)

    useEffect(() => { if (!planProposed) setAmending(false) }, [planProposed])

    useEffect(() => {
        const ta = textareaRef.current
        if (!ta) return
        ta.style.height = "auto"
        ta.style.height = `${Math.min(ta.scrollHeight, 180)}px`
    }, [input])

    function updateCmdPopup(val: string) {
        if (!val.startsWith("/")) {
            setCmdMatches([])
            setCmdIndex(-1)
            return
        }
        const query = val.toLowerCase()
        const matches = commands.filter(c => c.cmd.toLowerCase().startsWith(query))
        if (!matches.length || matches.some(c => c.cmd.toLowerCase() === query.trimEnd())) {
            setCmdMatches([])
            setCmdIndex(-1)
            return
        }
        setCmdMatches(matches)
    }

    function applyCmd(c: Command) {
        setInput(c.cmd + " ")
        setCmdMatches([])
        setCmdIndex(-1)
        textareaRef.current?.focus()
    }

    function handleKeyDown(e: KeyboardEvent<HTMLTextAreaElement>) {
        if (!serverReady) {
            e.preventDefault()
            return
        }
        if (cmdMatches.length > 0) {
            if (e.key === "ArrowDown") {
                e.preventDefault()
                setCmdIndex(i => (i + 1) % cmdMatches.length)
                return
            }
            if (e.key === "ArrowUp") {
                e.preventDefault()
                setCmdIndex(i => (i - 1 + cmdMatches.length) % cmdMatches.length)
                return
            }
            if (e.key === "Tab") {
                e.preventDefault()
                applyCmd(cmdMatches[cmdIndex >= 0 ? cmdIndex : 0])
                return
            }
            if (e.key === "Escape") {
                setCmdMatches([])
                setCmdIndex(-1)
                return
            }
        }
        const isMobile = window.matchMedia("(pointer: coarse)").matches
        if (e.key === "Enter" && !e.shiftKey && !isMobile) {
            e.preventDefault()
            submit()
        }
    }

    function submit() {
        if (submitting.current) return
        const text = input.trim()
        if (!text && pendingAttach.length === 0) return
        submitting.current = true
        onSend(text)
        setInput("")
        setCmdMatches([])
        setCmdIndex(-1)
        requestAnimationFrame(() => { submitting.current = false })
    }

    async function handlePaste(e: React.ClipboardEvent<HTMLTextAreaElement>) {
        const items = [...(e.clipboardData?.items ?? [])]
        const imageItems = items.filter(i => i.kind === "file" && i.type.startsWith("image/"))
        if (imageItems.length) {
            e.preventDefault()
            const files = imageItems.map(i => i.getAsFile()).filter(Boolean) as File[]
            // Browsers name every pasted image the same, so each gets a unique name.
            const renamed = files.map((f, i) => {
                const ext = f.name.includes(".") ? f.name.slice(f.name.lastIndexOf(".")) : ".png"
                return new File([f], `paste-${Date.now()}-${i}${ext}`, { type: f.type })
            })
            if (renamed.length) onUploadFiles(renamed)
            return
        }
        const text = e.clipboardData?.getData("text/plain") ?? ""
        if (text.length > 1000) {
            e.preventDefault()
            const blob = new Blob([text], { type: "text/plain" })
            const file = new File([blob], "paste.txt", { type: "text/plain" })
            onUploadFiles([file])
        }
    }

    const speechCompose = !threadLocked && selectedPipeline === "speech"

    const planDecision = planProposed && !amending && !isStreaming

    return (
        <div id="input-area">
            <RunningTasks threadId={activeThread} refreshKey={tasksRefreshKey} />
            {!threadLocked && (
                <div id="input-pipeline-row">
                    <PipelineSelector
                        pipelines={pipelines}
                        value={selectedPipeline}
                        onChange={onPipelineChange}
                        orientation="horizontal"
                    />
                </div>
            )}
            {planDecision ? (
                <div id="plan-decision">
                    <button className="plan-decision-btn plan-decision-accept" onClick={() => onSend("[approve-plan]")}>
                        <svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2.5" strokeLinecap="round" strokeLinejoin="round">
                            <path d="M20 6L9 17l-5-5"/>
                        </svg>
                        Accept &amp;{" "}
                        Build
                    </button>
                    <button className="plan-decision-btn plan-decision-amend" onClick={() => { setAmending(true); requestAnimationFrame(() => textareaRef.current?.focus()) }}>
                        Amend
                    </button>
                </div>
            ) : speechCompose ? (
                <button id="btn-begin-speech" onClick={onBeginSpeech}>
                    <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
                        <path d="M12 1a3 3 0 0 0-3 3v8a3 3 0 0 0 6 0V4a3 3 0 0 0-3-3z"/><path d="M19 10v2a7 7 0 0 1-14 0v-2"/><line x1="12" y1="19" x2="12" y2="23"/>
                    </svg>
                    Begin
                </button>
            ) : (
            <div id="input-wrap" ref={wrapRef} onClick={e => {
                const tag = (e.target as HTMLElement).tagName
                if (tag !== "SELECT" && tag !== "BUTTON" && tag !== "INPUT") textareaRef.current?.focus()
            }}>
                {/* pre-send attachment chips */}
                <div id="msg-attach-preview">
                    {pendingAttach.map(a => (
                        <div key={a.id ?? a.name} className={`msg-attach-chip${a.uploading ? " uploading" : ""}`}>
                            {a.uploading
                                ? <div className="chip-file-icon chip-uploading-icon">…</div>
                                : a.isImage && a.content
                                    ? <img src={`data:${a.mimeType};base64,${a.content}`} alt={a.name} />
                                    : <div className="chip-file-icon">{fileExtLabel(a.name)}</div>}
                            <span className="chip-name" title={a.name}>{a.uploading ? "Uploading…" : a.name}</span>
                            {!a.uploading && <button className="chip-remove" onClick={e => { e.stopPropagation(); onRemoveAttach(a.id ?? a.name) }}>×</button>}
                        </div>
                    ))}
                </div>

                {/* slash command popup */}
                {cmdMatches.length > 0 && (
                    <div id="cmd-popup">
                        <ul id="cmd-list">
                            {cmdMatches.map((c, i) => (
                                <li key={c.cmd} className={i === cmdIndex ? "active" : ""}
                                    onMouseDown={e => { e.preventDefault(); applyCmd(c) }}>
                                    <span className="cmd-name">{c.cmd}</span>
                                    <span className="cmd-desc">{c.desc}</span>
                                </li>
                            ))}
                        </ul>
                    </div>
                )}

                {!serverReady && (
                    <div id="no-server-warning">
                        No model server is running. Open the control panel, choose the model you want to run,
                        and start the server.
                    </div>
                )}

                <textarea
                    id="input"
                    ref={textareaRef}
                    rows={1}
                    value={input}
                    disabled={!serverReady}
                    placeholder={
                        !serverReady ? "Waiting for a model server…"
                        : amending    ? "Describe the changes to the plan…"
                        : `Message ${aiName}...`
                    }
                    onChange={e => { setInput(e.target.value); updateCmdPopup(e.target.value) }}
                    onKeyDown={handleKeyDown}
                    onPaste={handlePaste}
                    onFocus={() => { if (input.trim()) onHeartbeatStart() }}
                    onBlur={onHeartbeatStop}
                    onInput={() => { if (input.trim()) onHeartbeatStart(); else onHeartbeatStop() }}
                />
                <div id="input-footer">
                    <div id="input-project-row">
                        <svg width="12" height="12" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
                            <path d="M22 19a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h5l2 3h9a2 2 0 0 1 2 2z"/>
                        </svg>
                        <select
                            id="input-project-select"
                            value={selectedProject ?? ""}
                            onChange={e => onProjectChange(e.target.value || null)}
                            title={threadLocked ? "Move this conversation to another project" : "Project for the new conversation"}
                        >
                            <option value="">No project</option>
                            {projects.map(p => (
                                <option key={p.id} value={p.id}>{p.name}</option>
                            ))}
                        </select>
                    </div>
                    <div id="input-actions">
                        {!inCall && (
                            <button id="btn-call" title="Call Ari in this chat" aria-label="Call Ari in this chat" disabled={!serverReady} onClick={onBeginSpeech}>
                                <svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
                                    <path d="M5 4h4l2 5-2.5 1.5a11 11 0 0 0 5 5L15 13l5 2v4a2 2 0 0 1-2 2A16 16 0 0 1 3 6a2 2 0 0 1 2-2"/>
                                </svg>
                            </button>
                        )}
                        <button id="btn-attach" title="Attach file" onClick={() => fileInputRef.current?.click()}>
                            <svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2">
                                <path d="M21.44 11.05l-9.19 9.19a6 6 0 0 1-8.49-8.49l9.19-9.19a4 4 0 0 1 5.66 5.66l-9.2 9.19a2 2 0 0 1-2.83-2.83l8.49-8.48"/>
                            </svg>
                        </button>
                        <input
                            ref={fileInputRef} type="file" multiple
                            style={{ display: "none" }}
                            onChange={e => {
                                if (e.target.files?.length) onUploadFiles([...e.target.files])
                                e.target.value = ""
                            }}
                        />
                        <button
                            className="btn-send"
                            disabled={!serverReady || (!input.trim() && pendingAttach.length === 0)}
                            onClick={submit}
                            title={isStreaming ? "Send — she'll read it and continue" : "Send"}
                        >
                            <svg width="15" height="15" viewBox="0 0 24 24" fill="currentColor">
                                <path d="M2.01 21L23 12 2.01 3 2 10l15 2-15 2z"/>
                            </svg>
                        </button>
                    </div>
                </div>
            </div>
            )}
            {!speechCompose && (
                <div id="input-hint-row">
                    <p id="input-hint">Enter to send &nbsp;·&nbsp; Shift+Enter for new line</p>
                    <ThinkingEffort serverReady={serverReady} codeMode={codeMode} />
                    {/* Under the input, right of the brain: inside the box a long prompt's scroll bar covered it (#255). */}
                    {codeMode && (
                        <button
                            id="btn-safety-toggle"
                            className={safetyMode ? "active" : ""}
                            title={safetyMode ? "Safety on — ARI will not modify files" : "Safety off — ARI can modify files"}
                            onClick={e => { e.stopPropagation(); onToggleSafety() }}
                        >
                            <svg width="14" height="14" viewBox="0 0 24 24" fill={safetyMode ? "currentColor" : "none"} stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
                                <path d="M12 22s8-4 8-10V5l-8-3-8 3v7c0 6 8 10 8 10z"/>
                            </svg>
                        </button>
                    )}
                </div>
            )}
        </div>
    )
}
