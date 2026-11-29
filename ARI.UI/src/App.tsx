import { useState, useEffect, useCallback, useRef, type CSSProperties } from "react"
import Sidebar from "./components/Sidebar"
import Main from "./components/Main"
import ProjectsPage from "./components/ProjectsPage"
import {
    useThreads, createThread, createThreadWithMode, closeThread, hideThread, renameThread, loadHistory, fetchThread, pollThreadWhileStreaming,
    openEventStream, openWatchStream, useTypingHeartbeat,
    type ThreadItem, type ThreadEntry, type AppEvent, type Attachment, type Project, type ThreadStatus, type WatchEvent,
} from "./hooks/useThreads"
import { usePipelines } from "./hooks/usePipelines"
import { startListening, type ListenerHandle } from "./hooks/useListener"
import { HUD_BANDS } from "ari-hud"

type SpeechState = "idle" | "listening" | "thinking" | "speaking"
const SPEECH_IDLE_AFTER_MS = 3000   // quiet this long while listening and she goes back to idle
import { env } from "./env"
import { playResponseChime } from "./notify"
import LoginScreen from "./components/LoginScreen"
import SetupWizard from "./components/SetupWizard"
import { startTour } from "./tour"
import { initPush } from "./push"
import UserPreferences from "./components/UserPreferences"
import { apiFetch, fetchMe, setToken, getToken, type AuthUser } from "./auth"
import { decideCommand, cleanAllowlist, type CommandDecision, type SegmentInfo } from "./commandApproval"
import "./styles/app.css"

export type AppMode = "idle" | "active"

// Phone or tablet in portrait — matches the CSS breakpoints that give the sidebar overlay-drawer
// behavior instead of a persistent column (app.css: max-width:640px, and the 641–1024px tablet-portrait
// block). Narrow-and-tall is what makes a permanently open sidebar cost too much width to justify.
function isNarrowPortrait(): boolean {
    if (typeof window === "undefined" || !window.matchMedia) return false
    return window.matchMedia("(max-width: 1024px) and (orientation: portrait)").matches
}

function buildSafetyDiff(newStr: string, startLine?: number, endLine?: number): string {
    const range = startLine != null
        ? ` (replacing lines ${startLine}${endLine != null && endLine !== startLine ? `–${endLine}` : ""})`
        : ""
    const added = newStr.split("\n").map(l => `+ ${l}`).join("\n")
    return `\`\`\`diff\n# proposed${range}\n${added}\n\`\`\``
}

export interface PendingAttachment {
    id?:       string   // absent while uploading; also absent for promoted (non-image) text files
    name:      string
    isImage:   boolean
    mimeType:  string | null
    content:   string | null
    uploading: boolean
}

const COMMANDS = [
    { cmd: "/code",          desc: "Switch this thread to Code mode" },
    { cmd: "/uncode",        desc: "Switch this thread back to Dialogue mode" },
    { cmd: "/engram on",     desc: "Enable engram memory extraction" },
    { cmd: "/engram off",    desc: "Disable engram memory extraction" },
    { cmd: "/engram sweep",  desc: "Run a manual engram sweep now" },
    { cmd: "/engram status", desc: "Show engram enabled/disabled state" },
    { cmd: "/refactor",      desc: "Incremental refactor — process dirty notes + 1-hop neighbours" },
    { cmd: "/refactor all",  desc: "Full graph refactor — scans every note (use for first run or rebuild)" },
    { cmd: "/purge notes",   desc: "Delete all notes from the brain" },
    { cmd: "/brain backup",  desc: "Export a backup of the brain" },
]

export { COMMANDS }

// ── run_command authorization ─────────────────────────────────────────────────
// The rules (what a command's key is, what is read-only or dangerous, what needs a prompt) live on the server (ARI.LLM
// CommandPolicy, shared with the shell tool); commandApproval.ts runs the prompt loop around them.
// Here: the decision a prompt can return, and the global allowlist's load/save.
// Loads the global allowlist from the server (the source of truth, shared by every project and client). Entries an
// older version kept in the desktop app's own store are merged in once, so nothing the user already approved is lost.
async function loadCommandAllowlist(): Promise<string[]> {
    let server: string[] | null = null
    try {
        const res = await apiFetch("/api/v1/admin/commandAllowlist")
        if (res.ok) server = cleanAllowlist((await res.json())?.commands)
    } catch { /* offline or not an admin — fall through to the local store */ }
    let local: string[] = []
    try { local = cleanAllowlist(await env.getCommandAllowlist()) } catch { /* no local store */ }
    if (server === null) return local
    const merged = cleanAllowlist([...server, ...local])
    if (merged.length !== server.length) await saveCommandAllowlist(merged)
    return merged
}

async function saveCommandAllowlist(list: string[]): Promise<boolean> {
    let ok = false
    try {
        const res = await apiFetch("/api/v1/admin/commandAllowlist", {
            method: "PUT", headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ commands: list }),
        })
        ok = res.ok
    } catch { /* reported by the caller */ }
    try { await env.setCommandAllowlist(list) } catch { /* the desktop store is only a mirror */ }
    return ok
}

// Formats a finished command for the model: exit code first, then output, tail-biased on
// truncation since compiler/test errors tend to land at the end.
function formatCommandResult(command: string, res: { code: number; stdout: string; stderr: string; timedOut: boolean }): string {
    const MAX = 6000
    const clip = (s: string) => s.length > MAX ? "…(earlier output truncated)…\n" + s.slice(s.length - MAX) : s
    const parts = [`$ ${command}`, `exit code: ${res.code}${res.timedOut ? " (timed out)" : ""}`]
    if (res.stdout.trim()) parts.push("--- stdout ---\n" + clip(res.stdout.trimEnd()))
    if (res.stderr.trim()) parts.push("--- stderr ---\n" + clip(res.stderr.trimEnd()))
    if (!res.stdout.trim() && !res.stderr.trim()) parts.push("(no output)")
    return parts.join("\n\n")
}

const cmdOverlayStyle: CSSProperties = { position: "fixed", inset: 0, background: "var(--col-app-line-107-background)", display: "flex", alignItems: "center", justifyContent: "center", zIndex: 2000 }
const cmdModalStyle:   CSSProperties = { background: "var(--col-app-line-108-background)", border: "1px solid var(--col-app-line-108-border)", borderRadius: 10, padding: "20px 22px", width: "min(560px, 90vw)", boxShadow: "0 12px 40px var(--col-app-line-108-shadow)", color: "var(--col-app-line-108-text)" }
const cmdTitleStyle:   CSSProperties = { fontSize: 15, fontWeight: 600, marginBottom: 4 }
const cmdSubStyle:     CSSProperties = { fontSize: 12.5, opacity: 0.7, marginBottom: 12 }
const cmdCodeStyle:    CSSProperties = { background: "var(--col-app-line-111-background)", border: "1px solid var(--col-app-line-111-border)", borderRadius: 6, padding: "10px 12px", fontFamily: "ui-monospace, SFMono-Regular, Menlo, monospace", fontSize: 13, whiteSpace: "pre-wrap", wordBreak: "break-all", margin: 0, marginBottom: 16, maxHeight: 160, overflowY: "auto" }
const cmdActionsStyle: CSSProperties = { display: "flex", gap: 8, justifyContent: "flex-end" }
const cmdBtnBase:      CSSProperties = { padding: "7px 14px", borderRadius: 6, fontSize: 13, fontWeight: 500, cursor: "pointer", border: "1px solid transparent" }

// Safety net for the interject split: within the recent tail, drop a userMessage whose content already
// appeared (the optimistic copy + the server-placed copy can both survive a reconcile if timing is odd).
// Older history is untouched, so a genuine repeated message elsewhere in the thread is preserved.
function dedupeRecentUserMessages(items: ThreadItem[]): ThreadItem[] {
    const cut = Math.max(0, items.length - 10)
    const seen = new Set<string>()
    const out: ThreadItem[] = []
    items.forEach((it, i) => {
        if (i >= cut && it.type === "userMessage") {
            const key = it.clientId ?? it.content ?? ""
            if (seen.has(key)) return
            seen.add(key)
        }
        out.push(it)
    })
    return out
}

export default function App() {
    const { threads, load: loadThreads } = useThreads()

    useEffect(() => {
        apiFetch("/api/v1/personas").then(r => r.ok ? r.json() : null).then(d => {
            if (!d) return
            setPersonas(d.personas ?? []); setDefaultPersona(d.defaultId ?? "ari")
        }).catch(() => {})
    }, [])

    // Ari is changing part of her reply while it is on screen (the reflect stage): the old words are struck through, deleted, and the new
    // ones typed in their place, like an author going back over a line. The server waits about as long as this takes before sending the
    // reply as it now reads, so the two never fight over the text.
    const rewritingRef = useRef(false)   // while true, reply text arriving from the stream waits, so it doesn't overwrite the animation
    async function animateRewrite(oldText: string, newText: string, style: string) {
        rewritingRef.current = true
        try { await animateRewriteSteps(oldText, newText, style) } finally { rewritingRef.current = false }
    }
    async function animateRewriteSteps(oldText: string, newText: string, style: string) {
        const sleep = (ms: number) => new Promise(r => setTimeout(r, ms))
        const esc = (t: string) => t.replace(/&/g, "&amp;").replace(/</g, "&lt;")
        const re = /<!--rw-->[\s\S]*?<!--\/rw-->/
        const show = (inner: string) => setItems(prev => {
            for (let i = prev.length - 1; i >= 0; i--) {
                if (prev[i].type !== "ariResponse" || !prev[i].isStreaming) continue
                const content = prev[i].content ?? ""
                const marked = `<!--rw-->${inner}<!--/rw-->`
                const next = re.test(content) ? content.replace(re, () => marked) : content.includes(oldText) ? content.replace(oldText, () => marked) : content
                if (next === content) return prev
                const copy = [...prev]; copy[i] = { ...prev[i], content: next }; return copy
            }
            return prev
        })
        const cursor = '<span class="rw-cur"><i>Ari · reviewing</i></span>'
        const delStep = Math.max(1, Math.ceil(oldText.length / 25))
        const typeStep = Math.max(1, Math.ceil(newText.length / 60))
        const typeNew = async (wrap: (partial: string) => string, ms: number) => {
            for (let j = typeStep; j < newText.length; j += typeStep) { show(wrap(esc(newText.slice(0, j)))); await sleep(ms) }
        }

        if (style === "select") {
            show(`<span class="rw-sel">${esc(oldText)}</span>`); await sleep(850)
            show(""); await typeNew(t => t, 30)
        } else if (style === "suggest") {
            const del = `<span class="rw-del">${esc(oldText)}</span>`
            show(del); await sleep(500)
            await typeNew(t => `${del}<span class="rw-ins">${t}</span><span class="rw-badge">suggested</span>`, 28)
            show(`${del}<span class="rw-ins">${esc(newText)}</span><span class="rw-badge">suggested</span>`); await sleep(1100)
        } else if (style === "retype") {
            show(`~~${oldText}~~`); await sleep(600)
            for (let k = oldText.length - delStep; k > 0; k -= delStep) { show(`~~${oldText.slice(0, k)}~~`); await sleep(24) }
            show(""); await typeNew(t => t, 30)
        } else {
            // cursor (the default): a named second author selects the phrase, deletes it and types the replacement
            show(`<span class="rw-selc">${esc(oldText)}</span>${cursor}`); await sleep(850)
            for (let k = oldText.length - delStep; k > 0; k -= delStep) { show(`<span class="rw-selc">${esc(oldText.slice(0, k))}</span>${cursor}`); await sleep(20) }
            show(cursor)
            await typeNew(t => t + cursor, 32)
            show(esc(newText) + cursor); await sleep(500)
        }
        show(esc(newText))
    }

    // The persona applies from the next reply. With no conversation yet, it is kept until one is made.
    function choosePersona(id: string) {
        if (!activeThread) { setPendingPersona(id); return }
        apiFetch(`/api/v1/threads/${activeThread}/persona`, { method: "PUT", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ personaId: id }) })
            .then(() => loadThreads()).catch(() => {})
    }

    const [activeThread,     setActiveThread]     = useState<string | null>(null)
    const [isInternal,       setIsInternal]        = useState(false)
    const [agentName,        setAgentName]         = useState<string | null>(null)
    const [codeMode,         setCodeMode]          = useState(false)
    const [mode,             setMode]              = useState<AppMode>("idle")
    const [items,            setItems]             = useState<ThreadItem[]>([])
    const [isStreaming,      setIsStreaming]        = useState(false)
    const [isRemembering,    setIsRemembering]      = useState(false)
    const [threadStatus,     setThreadStatus]       = useState<ThreadStatus>("idle")
    const [unreadThreads,    setUnreadThreads]      = useState<Set<string>>(new Set())
    const [personas,         setPersonas]           = useState<{ id: string; name: string; description: string }[]>([])
    const [defaultPersona,   setDefaultPersona]     = useState("ari")
    const [pendingPersona,   setPendingPersona]     = useState<string | null>(null)   // chosen before the conversation exists
    const watchStreamRef = useRef<EventSource | null>(null)
    const [sidebarCollapsed, setSidebarCollapsed]  = useState(isNarrowPortrait)
    const [pendingAttach,    setPendingAttach]      = useState<PendingAttachment[]>([])
    const [threadAttach,     setThreadAttach]       = useState<Attachment[]>([])
    const [toasts,           setToasts]            = useState<{ id: string; msg: string }[]>([])
    const [activeView,       setActiveView]        = useState<"chat" | "projects">("chat")
    const [projects,         setProjects]          = useState<Project[]>([])
    const [selectedProject,  setSelectedProject]   = useState<string | null>(null)
    const [selectedPipeline, setSelectedPipeline]  = useState<string | null>(null)
    const [speechMode,       setSpeechMode]        = useState(false)
    const [speechCaption,    setSpeechCaption]     = useState<string | null>(null)
    const [speechState,      setSpeechState]       = useState<SpeechState>("idle")
    const [speechInCall,     setSpeechInCall]      = useState(false)
    const [speechMuted,      setSpeechMuted]       = useState(false)
    const [speechCallStart,  setSpeechCallStart]   = useState(0)
    const speechLevels = useRef<number[]>(new Array(HUD_BANDS).fill(0))
    const speechMic    = useRef(0)
    const listenerRef = useRef<ListenerHandle | null>(null)
    // Like a smart speaker: idle until she's spoken to (her name, a reply right after she speaks, or speech the
    // awareness gate judges is for her), and back to idle after a few seconds of quiet.
    const speechStateRef = useRef<SpeechState>("idle")
    const lastHeardRef   = useRef(0)
    const setSpeech = (s: SpeechState) => { speechStateRef.current = s; setSpeechState(s) }
    useEffect(() => {
        if (!speechInCall) return
        const id = setInterval(() => {
            if (speechStateRef.current === "listening" && Date.now() - lastHeardRef.current > SPEECH_IDLE_AFTER_MS) setSpeech("idle")
        }, 250)
        return () => clearInterval(id)
    }, [speechInCall])
    const [connState, setConnState] = useState<"connecting" | "connected" | "failed">("connecting")
    const pipelines = usePipelines()

    // ── Auth ──────────────────────────────────────────────────────────────────────
    const [authState,       setAuthState]       = useState<"loading" | "needsLogin" | "needsSetup" | "authed">("loading")
    const [setupStart,      setSetupStart]      = useState<"account" | "model">("account")
    const [authUser,        setAuthUser]        = useState<AuthUser | null>(null)
    const [showPreferences, setShowPreferences] = useState(false)

    useEffect(() => {
        Promise.all([
            fetchMe(),
            fetch("/api/v1/setup/status").then(r => r.json()).catch(() => null) as Promise<{ needsAccount: boolean; setupComplete: boolean; tutorialComplete: boolean } | null>,
        ]).then(([user, setup]) => {
            if (setup?.needsAccount)                                { setSetupStart("account"); setAuthState("needsSetup") }
            else if (user && setup && !setup.setupComplete && user.role === "Admin") { setAuthUser(user); setSetupStart("model"); setAuthState("needsSetup") }
            else if (user) { setAuthUser(user); setAuthState("authed"); if (setup && !setup.tutorialComplete && user.role === "Admin") startTour() }
            else       setAuthState("needsLogin")
            // Signal Desktop that the renderer has something to display — dismiss the splash
            // regardless of whether auth succeeded. Without this, the 15-second fallback fires
            // whenever the token is absent/expired and connectAndInit never runs.
            window.electronBridge?.markReady()
        })
    }, [])

    // Ask about notifications only once someone is signed in, so the server knows whose device it is.
    useEffect(() => { if (authState === "authed") void initPush() }, [authState])

    function handleLoginSuccess(user: AuthUser, token: string) {
        setToken(token)
        setAuthUser(user)
        setAuthState("authed")
    }

    function handleLogout() {
        setAuthState("needsLogin")
        setAuthUser(null)
        setShowPreferences(false)
        globalEsRef.current?.close()
    }

    const stopListening = () => {
        listenerRef.current?.stop()
        listenerRef.current = null
        setSpeechCaption(null)
        setSpeech("idle")
        setSpeechInCall(false)
        setSpeechMuted(false)
    }

    const [safetyMode,     setSafetyMode]     = useState(false)
    const safetyModeRef = useRef(false)

    // run_command confirmation: pending prompt awaiting a deny/allow/whitelist decision, plus the
    // in-memory allowlist (loaded from the persisted store, extended live by "Whitelist").
    // title is set for a server-side tool's approval request (git/github) — one-off, so no "Always allow".
    const [pendingCommand, setPendingCommand] = useState<{ command: string; title?: string; heading?: string; segment?: SegmentInfo; resolve: (d: CommandDecision) => void } | null>(null)
    const shownApprovalRef = useRef<string | null>(null)
    const commandAllowlistRef = useRef<string[]>([])
    // Generic yes/no confirmation (used for destructive file deletes).
    const [pendingConfirm, setPendingConfirm] = useState<{ title: string; body: string; resolve: (ok: boolean) => void } | null>(null)
    // Mirror of `projects` so stable callbacks (the tool socket) can read the latest list — used to
    // send the selected project's instructions to the backend as the project-rules context block.
    const projectsRef = useRef<Project[]>([])

    const [serverVersion,  setServerVersion]  = useState<string | null>(null)
    const [outdated,       setOutdated]       = useState(false)
    const [protocolMismatch, setProtocolMismatch] = useState<number | null>(null)
    // Assume ready until told otherwise, so a slow/failed check never blocks the composer.
    const [serverReady,    setServerReady]    = useState(true)
    const [devMode,        setDevMode]        = useState(false)

    const globalEsRef      = useRef<EventSource | null>(null)
    const abortRef         = useRef<AbortController | null>(null)
    const pendingMsgRef    = useRef<string | null>(null)
    const preSendCountRef  = useRef(0)
    const activeThreadRef  = useRef<string | null>(null)
    const streamingRef      = useRef(false)
    const activeProjectRef  = useRef<string | null>(null)
    const treeInjectedRef   = useRef<Set<string>>(new Set())
    const toolSocketRef     = useRef<WebSocket | null>(null)
    const toolSocketKeyRef  = useRef<string | null>(null)   // threadKey the socket is bound to
    const stopPollRef       = useRef<(() => void) | null>(null)  // stops the active fast-poll loop

    // Keep refs in sync
    useEffect(() => { activeThreadRef.current = activeThread }, [activeThread])
    useEffect(() => { streamingRef.current = isStreaming }, [isStreaming])
    useEffect(() => { safetyModeRef.current = safetyMode }, [safetyMode])

    useEffect(() => {
        loadCommandAllowlist().then(list => { commandAllowlistRef.current = list }).catch(() => {})
    }, [])

    useEffect(() => { projectsRef.current = projects }, [projects])

    // Pin #shell's height to the REAL visible viewport instead of trusting 100dvh alone — some
    // Android WebViews and in-app browsers resize `dvh` unreliably (or late) when the on-screen
    // keyboard opens, which is what left a large dead blank region above the composer instead of
    // the layout shrinking to fit around the keyboard (#168). visualViewport reports the actual
    // visible area directly and fires promptly on keyboard open/close, so mirror it into a CSS
    // custom property #shell reads, with 100dvh as the fallback where visualViewport is unavailable.
    useEffect(() => {
        const vv = window.visualViewport
        if (!vv) return
        const setHeight = () => document.documentElement.style.setProperty("--app-vh", `${vv.height}px`)
        setHeight()
        vv.addEventListener("resize", setHeight)
        return () => vv.removeEventListener("resize", setHeight)
    }, [])

    const heartbeat = useTypingHeartbeat(() => activeThreadRef.current)

    const loadProjects = useCallback(async () => {
        try {
            const res = await apiFetch("/api/v1/projects")
            if (res.ok) setProjects(await res.json())
        } catch { /* ignore */ }
    }, [])

    // ── global event stream ───────────────────────────────
    function openGlobalStream() {
        globalEsRef.current?.close()
        const es = openEventStream(
            (data: AppEvent) => {
                switch (data.type) {
                    case "newThread":
                        loadThreads()
                        break
                    case "projectsChanged":
                        loadProjects()
                        break
                    case "threadBound":
                        // A thread got bound to a project server-side (e.g. Ari called bind_project
                        // mid-conversation) — converge this client onto the same state a manual
                        // project-select would have produced, without the user reopening the thread.
                        void (async () => {
                            await loadProjects()
                            loadThreads()
                            const projectId = data.text || null
                            if (data.threadKey !== activeThreadRef.current) return
                            activeProjectRef.current = projectId
                            setSelectedProject(projectId)
                            if (projectId) {
                                await injectFileTree(data.threadKey, projectId)
                                await openToolSocket(data.threadKey, projectId)
                            } else {
                                toolSocketRef.current?.close(); toolSocketRef.current = null; toolSocketKeyRef.current = null
                            }
                        })()
                        break
                    case "threadUpdated":
                        loadThreads()
                        // Refresh active thread content when it changes (new message, etc.)
                        if (data.threadKey === activeThreadRef.current && !streamingRef.current)
                            loadHistory(data.threadKey).then(hist => setItems(dedupeRecentUserMessages(hist))).catch(() => {})
                        break
                    case "streaming":
                        if (data.threadKey === activeThreadRef.current && !streamingRef.current) {
                            setItems(prev => {
                                for (let i = prev.length - 1; i >= 0; i--) {
                                    if (prev[i].type === "ariResponse" && prev[i].isStreaming) {
                                        const next = [...prev]
                                        next[i] = { ...prev[i], content: data.text ?? "" }
                                        return next
                                    }
                                }
                                return prev
                            })
                        }
                        break
                    case "imageReady":
                        // The image itself reaches the transcript inline, embedded in the response's own
                        // content via the ari-image marker (like every other tool card) — this event only
                        // needs to refresh the thread's attachment list.
                        if (data.threadKey === activeThreadRef.current) refreshThreadAttach(data.threadKey)
                        break
                    case "streamingFinished":
                        loadThreads()
                        if (data.threadKey !== activeThreadRef.current)
                            setUnreadThreads(prev => new Set(prev).add(data.threadKey))
                        playResponseChime()   // issue #63: chime when an Ari response completes
                        if (data.threadKey === activeThreadRef.current) {
                            refreshThreadAttach(data.threadKey)
                            if (!streamingRef.current)
                                loadHistory(data.threadKey).then(hist => setItems(dedupeRecentUserMessages(hist))).catch(() => {})
                        }
                        break
                    case "threadExpired":
                        // Persistent Threads kept it: the sidebar shows it greyed, and a thread being viewed stays on screen.
                        loadThreads()
                        break
                    case "threadDeleted":
                        loadThreads()
                        if (data.threadKey === activeThreadRef.current) {
                            setActiveThread(null); setIsRemembering(false)
                            setMode("idle"); setCodeMode(false); setSpeechMode(false); setItems([])
                        }
                        break
                }
            },
            () => {
                globalEsRef.current?.close(); globalEsRef.current = null
                setTimeout(openGlobalStream, 3000)
            },
        )
        globalEsRef.current = es
    }

    // ── init ─────────────────────────────────────────────
    // Connect to the server, tolerating 503 (still booting) but surfacing a hard failure when the
    // server is unreachable (fetch throws → null) for several attempts, so #68's retry UI can show.
    const connectAndInit = useCallback(async () => {
        setConnState("connecting")
        let failures = 0
        while (true) {
            const res = await apiFetch("/api/v1/threads").catch(() => null)
            if (res?.status === 401) { setAuthState("needsLogin"); return }  // token expired/invalid
            if (res && res.status !== 503) break                              // server ready
            if (res === null && ++failures >= 5) { setConnState("failed"); return }
            if (res !== null) failures = 0                                    // 503: booting — keep waiting
            await new Promise(r => setTimeout(r, 2000))
        }
        await Promise.all([loadThreads(), loadProjects()])
        openGlobalStream()
        setConnState("connected")
        window.electronBridge?.markReady()
        // Check protocol compatibility — only relevant in the Desktop app where the
        // client has a fixed protocol baked in and the server may be a different build.
        if (window.electronBridge) {
            const CLIENT_PROTOCOL = 4
            const infoRes = await apiFetch("/api/v1/info/ready").catch(() => null)
            if (infoRes?.ok) {
                const { protocol: serverProtocol } = await infoRes.json()
                // Servers older than protocol 2 don't return this field — treat as v1.
                const effective = typeof serverProtocol === "number" ? serverProtocol : 1
                if (effective !== CLIENT_PROTOCOL)
                    setProtocolMismatch(effective)
            }
        }
    }, [loadThreads, loadProjects])

    useEffect(() => {
        if (authState !== "authed") return
        connectAndInit()
        // Events drive most updates; this poll also keeps the sidebar's reading / thinking / typing icons current.
        const pollId = setInterval(loadThreads, 3_000)

        // Shows the outdated banner when a newer stable server release exists on GitHub.
        // The server does the GitHub comparison and caches it; we just read the flag.
        async function checkVersion() {
            const res = await apiFetch("/api/v1/info/version").catch(() => null)
            if (!res?.ok) return
            const { serverOutdated, serverVersion: ver } = await res.json()
            setOutdated(!!serverOutdated)
            // Beside the logo goes the version of the server she runs on, on the website and the desktop app alike.
            if (typeof ver === "string" && ver) setServerVersion(ver.replace(/^v/i, ""))
        }

        // Is any model server online? A fresh install has none running by design, so the composer
        // says so rather than accepting a message nothing can answer. Polled often enough that the
        // warning clears shortly after the user starts a server.
        async function checkReady() {
            const res = await apiFetch("/api/v1/info/ready").catch(() => null)
            if (!res?.ok) return
            const { ready, devMode: dev } = await res.json()
            setServerReady(!!ready)
            setDevMode(!!dev)
        }

        checkVersion()
        checkReady()
        const readyPollId   = setInterval(checkReady, 5 * 1000)
        const versionPollId = setInterval(checkVersion, 60 * 1000)

        // When the app comes back to the foreground (minimised → restored, tab switch, etc.),
        // re-sync thread state and reconnect the global SSE if it dropped while backgrounded.
        function handleVisibilityChange() {
            if (document.visibilityState !== "visible") {
                // A tab nobody is looking at gives its streams back. A browser allows six connections to one host, and these
                // would otherwise sit on them and leave the page you open next stuck loading while ARI is typing.
                globalEsRef.current?.close(); globalEsRef.current = null
                watchStreamRef.current?.close(); watchStreamRef.current = null
                return
            }
            loadThreads()
            if (!globalEsRef.current || globalEsRef.current.readyState === EventSource.CLOSED)
                openGlobalStream()
            if (activeThreadRef.current && !watchStreamRef.current) attachWatchRef.current?.(activeThreadRef.current)
            if (activeThreadRef.current && !streamingRef.current)
                loadHistory(activeThreadRef.current)
                    .then(hist => { if (activeThreadRef.current) setItems(dedupeRecentUserMessages(hist)) })
                    .catch(() => {})
        }
        document.addEventListener("visibilitychange", handleVisibilityChange)

        return () => {
            clearInterval(pollId); clearInterval(versionPollId); clearInterval(readyPollId)
            globalEsRef.current?.close()
            document.removeEventListener("visibilitychange", handleVisibilityChange)
        }
    }, [authState, connectAndInit, loadThreads, loadProjects])

    // ── toast ─────────────────────────────────────────────
    const showToast = useCallback((msg: string) => {
        const id = crypto.randomUUID()
        setToasts(t => [...t, { id, msg }])
        setTimeout(() => setToasts(t => t.filter(x => x.id !== id)), 4200)
    }, [])

    // ── activate / reset ──────────────────────────────────
    function activate(instant = false) {
        setMode("active")
        void instant // instant handled via CSS class in Main
    }

    function resetToIdle() {
        setMode("idle")
        setItems([])
        setCodeMode(false)
        setSpeechMode(false)
        stopListening()
    }

    // ── load thread attachments ───────────────────────────
    const refreshThreadAttach = useCallback(async (key: string) => {
        try {
            const res = await apiFetch(`/api/v1/threads/${key}/files`)
            if (res.ok) setThreadAttach(await res.json())
            else setThreadAttach([])
        } catch { setThreadAttach([]) }
    }, [])


    // ── open thread ───────────────────────────────────────
    // ── File system bridge (Electron + Code mode + project localPath) ─────────────

    // The project dropdown: before a conversation starts it only picks the project for the new one; in an open
    // conversation it rebinds that conversation, and the server tells every client (threadBound) to follow.
    const changeProject = useCallback(async (projectId: string | null) => {
        const key = activeThreadRef.current
        if (!key) { setSelectedProject(projectId); return }
        const previous = activeProjectRef.current
        setSelectedProject(projectId)
        const res = await apiFetch(`/api/v1/threads/${encodeURIComponent(key)}/project`, {
            method: "PUT",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ projectId }),
        }).catch(() => null)
        if (!res?.ok) setSelectedProject(previous)
    }, [])

    const injectFileTree = useCallback(async (threadKey: string, projectId: string) => {
        if (!window.electronBridge) return
        if (treeInjectedRef.current.has(threadKey)) return
        const project = projectsRef.current.find(p => p.id === projectId)
        if (!project) return
        const localPath = await env.getLocalPath(projectId)
        if (!localPath) return
        try {
            const dirs: string[] = await window.electronBridge.getShallowTree(localPath, 2)
            const header = `Project root: ${localPath}\nDirectory structure (folders only — use list_directory to explore):\n`
            const content = header + dirs.join("\n")
            // Inject as _fs_skeleton — a systemContext hint, NOT a user-turn attachment.
            // The server reads this name specially and places it in the system prompt rather
            // than prepending it to every user message.
            const res = await apiFetch(`/api/v1/threads/${threadKey}/systemContext`, {
                method: "POST",
                headers: { "Content-Type": "application/json" },
                body: JSON.stringify({ name: "_fs_skeleton", content }),
            })
            if (res.ok) treeInjectedRef.current.add(threadKey)
        } catch (e) { console.error("[FileTree] Error:", e) }
    }, [])

    // Open a WebSocket to /api/v1/client?threadKey=... so the server registers file tools
    // on the active thread. Handles all incoming tool-call messages from the server.
    const openToolSocket = useCallback(async (threadKey: string, projectId: string) => {
        console.warn(`[ToolSocket] openToolSocket called  threadKey=${threadKey}  projectId=${projectId}  currentBound=${toolSocketKeyRef.current ?? "none"}`)

        // Already bound to this thread
        if (toolSocketKeyRef.current === threadKey) {
            console.warn(`[ToolSocket] Already bound to ${threadKey} — skipping`)
            return
        }

        // Close any previous socket
        toolSocketRef.current?.close()
        toolSocketRef.current  = null
        toolSocketKeyRef.current = null

        if (!window.electronBridge) { console.warn("[ToolSocket] No electronBridge — aborting"); return }
        const localPath = await env.getLocalPath(projectId)
        if (!localPath) { console.warn(`[ToolSocket] No local path for project ${projectId} — aborting`); return }

        const wsProto = window.location.protocol === "https:" ? "wss" : "ws"
        const wsUrl = `${wsProto}://${window.location.host}/api/v1/client?threadKey=${encodeURIComponent(threadKey)}`
        console.warn(`[ToolSocket] Opening WebSocket  url=${wsUrl}`)
        const ws = new WebSocket(wsUrl)
        toolSocketRef.current    = ws
        toolSocketKeyRef.current = threadKey

        // Resolves when the server acknowledges the tree (tools are bound and ready)
        let resolveReady: () => void
        const ready = new Promise<void>(r => { resolveReady = r })

        ws.onopen = async () => {
            console.warn(`[ToolSocket] WebSocket open  threadKey=${threadKey}  localPath=${localPath}`)
            try {
                const tree = await window.electronBridge!.getFileTree(localPath)
                console.warn(`[ToolSocket] Sending tree  files=${tree.length}  threadKey=${threadKey}`)
                // Include threadKey so the server rebinds tools to the active web-* thread
                const projectRules = projectsRef.current.find(p => p.id === projectId)?.instructions ?? ""
                ws.send(JSON.stringify({ type: "tree", root: localPath, tree, threadKey, projectRules }))
            } catch (e) {
                console.error("[ToolSocket] Failed to send tree:", e)
                resolveReady!()
            }
        }

        ws.onmessage = async (evt) => {
            let msg: { type: string; callId?: string; args?: string; count?: number }
            try { msg = JSON.parse(evt.data) } catch { return }

            if (msg.type === "tree_ack") {
                console.warn(`[ToolSocket] tree_ack received  count=${msg.count}  threadKey=${threadKey}  tools ready`)
                resolveReady!()
                return
            }

            const { type, callId, args } = msg
            if (!callId) return

            console.warn(`[ToolSocket] ← Tool request  type=${type}  callId=${callId}`)

            // A change to a file outside the project is refused by the desktop app (OUTSIDE_PROJECT) until the owner
            // allows it here — every time, never remembered. Returns "denied" when they say no.
            const outsideAsk = async <T,>(verb: string, target: string, run: (allowOutside: boolean) => Promise<T>): Promise<T | "denied"> => {
                try { return await run(false) }
                catch (e) {
                    if (!(e instanceof Error ? e.message : String(e)).includes("OUTSIDE_PROJECT")) throw e
                    const decision = await new Promise<CommandDecision>(resolve => setPendingCommand({
                        command: target,
                        heading: `${verb} a file outside the project?`,
                        title:   "ARI wants to change a file outside this project's folder. It asks every time.",
                        resolve,
                    }))
                    return decision === "deny" ? "denied" : await run(true)
                }
            }
            const outsideDenied = (target: string) => JSON.stringify({ type: "file_error", callId, error: `The user didn't allow changing ${target}, which is outside the project folder. Don't try again; ask how they'd like to proceed.` })

            // Parse args JSON (all tools send their params as a JSON string in "args").
            // On malformed JSON we MUST still reply — a silent return leaves the backend waiting the
            // full tool timeout (~90s) and the model stuck. Send an error so it can retry cleanly.
            let params: Record<string, string> = {}
            try { if (args) params = JSON.parse(args) }
            catch {
                console.warn(`[ToolSocket] → file_error (bad args JSON)  callId=${callId}`)
                ws.send(JSON.stringify({ type: "file_error", callId, error: "Tool arguments were not valid JSON. Re-issue the call as a single well-formed JSON function call (escape quotes/newlines inside string values)." }))
                return
            }

            // Strip surrounding quotes the model sometimes wraps around path values
            if (params.path) params.path = params.path.replace(/^["']+|["']+$/g, "").trim()

            try {
                let result: string

                if (type === "read_file") {
                    const content = await window.electronBridge!.readFile(localPath, params.path ?? "")
                    const all     = content.split("\n")
                    const total   = all.length

                    // Honour start_line/end_line (1-indexed, inclusive). When neither is given, cap
                    // whole-file reads of large files so a single read can't blow the context window
                    // (a 93 KB file is ~30k tokens). The model is told to read a range or search instead.
                    const rawStart = Number((params as unknown as { start_line?: unknown }).start_line)
                    const rawEnd   = Number((params as unknown as { end_line?: unknown }).end_line)
                    const explicit = Number.isFinite(rawStart) || Number.isFinite(rawEnd)
                    let start = Number.isFinite(rawStart) && rawStart > 0 ? Math.min(Math.trunc(rawStart), total) : 1
                    let end   = Number.isFinite(rawEnd)   && rawEnd   > 0 ? Math.min(Math.trunc(rawEnd),   total) : total
                    if (end < start) end = start

                    const READ_MAX_LINES = 1500
                    const READ_MAX_CHARS = 60000
                    let capped = false
                    if (!explicit && total > 0) {
                        let chars = 0, lim = total
                        for (let i = 0; i < total; i++) {
                            chars += all[i].length + 1
                            if (i + 1 >= READ_MAX_LINES || chars >= READ_MAX_CHARS) { lim = i + 1; break }
                        }
                        if (lim < total) { end = lim; capped = true }
                    }

                    // Number lines from their real position so edit_file line ranges and snippets line up.
                    const slice    = all.slice(start - 1, end)
                    const numbered = slice.map((l, i) => `${String(start + i).padStart(6)}: ${l}`).join("\n")
                    const header   = (start === 1 && end === total)
                        ? `[file: "${params.path}" (${total} lines)]`
                        : `[file: "${params.path}" lines ${start}-${end} of ${total}]`
                    const capNote  = capped
                        ? `\n[File is large (${total} lines) — only the first ${end} are shown. Read a specific range with start_line/end_line, or use search_files to find what you need, rather than reading the whole file.]`
                        : ""
                    result = `${header}\n\`\`\`\n${numbered}\n\`\`\`${capNote}`
                    console.warn(`[ToolSocket] → file_content  callId=${callId}  bytes=${result.length}  lines=${start}-${end}/${total}${capped ? " CAPPED" : ""}`)
                    ws.send(JSON.stringify({ type: "file_content", callId, content: result }))

                } else if (type === "read_bytes") {
                    // Binary read (protocol v3): return the file's raw bytes base64-encoded. The server
                    // decodes them and hands them to the Read tool's decoder (image, notebook, …).
                    const base64 = await window.electronBridge!.readBytes(localPath, params.path ?? "")
                    console.warn(`[ToolSocket] → file_content (read_bytes)  callId=${callId}  b64len=${base64.length}`)
                    ws.send(JSON.stringify({ type: "file_content", callId, content: base64 }))

                } else if (type === "list_directory") {
                    const depth = typeof (params as Record<string, unknown>).depth === "number"
                        ? (params as Record<string, unknown>).depth as number
                        : undefined
                    const entries = await window.electronBridge!.listDirectory(localPath, params.path, depth)
                    const depthNote = depth && depth > 1 ? ` depth=${depth}` : ""
                    result = `[directory: "${params.path ?? "."}${depthNote}"]\n${entries.join("\n")}`
                    console.warn(`[ToolSocket] → file_content (list_directory)  callId=${callId}`)
                    ws.send(JSON.stringify({ type: "file_content", callId, content: result }))

                } else if (type === "search_files") {
                    const ic = String((params as unknown as { ignore_case?: unknown }).ignore_case) === "true"
                        || (params as unknown as { ignore_case?: unknown }).ignore_case === true
                    const matches = await window.electronBridge!.searchFiles(localPath, params.pattern, params.path, params.glob, ic)
                    result = matches.length === 0
                        ? `No matches found for "${params.pattern}".`
                        : `[search: "${params.pattern}"]\n${matches.join("\n")}`
                    console.warn(`[ToolSocket] → file_content (search_files)  callId=${callId}  matches=${matches.length}`)
                    ws.send(JSON.stringify({ type: "file_content", callId, content: result }))

                } else if (type === "edit_file") {
                    // edit_file edits BY LINE NUMBER — a single start_line/end_line/new_string, or a
                    // MultiEdit-style batch via `edits` (each {start_line, end_line, new_string}).
                    const rawEdits = (params as unknown as { edits?: { new_string?: string; start_line?: number; end_line?: number }[] }).edits
                    const editsArr = Array.isArray(rawEdits) && rawEdits.length > 0 ? rawEdits : null
                    if (safetyModeRef.current) {
                        const diff = editsArr
                            ? editsArr.map((e, i) => `--- edit ${i + 1} ---\n${buildSafetyDiff(e.new_string ?? "", e.start_line, e.end_line)}`).join("\n\n")
                            : buildSafetyDiff(
                                params.new_string ?? "",
                                Number((params as unknown as { start_line?: unknown }).start_line) || undefined,
                                Number((params as unknown as { end_line?: unknown }).end_line) || undefined)
                        console.warn(`[ToolSocket] → file_content (edit_file BLOCKED by safety)  callId=${callId}`)
                        ws.send(JSON.stringify({ type: "file_error", callId, error: `SAFETY MODE — file was NOT modified. Do not call edit_file or write_file again. Respond to the user now: tell them safety mode is on, show the proposed changes as a code block, and say they can disable safety mode (shield icon) to apply them.\n\nProposed diff for ${params.path}:\n\n${diff}` }))
                    } else {
                        const sl = Number((params as unknown as { start_line?: unknown }).start_line)
                        const el = Number((params as unknown as { end_line?: unknown }).end_line)
                        const res = await outsideAsk("Edit", params.path ?? "", allowOutside => window.electronBridge!.editFile(localPath, params.path, params.new_string, {
                            edits: editsArr ?? undefined,
                            startLine: Number.isFinite(sl) ? sl : undefined,
                            endLine:   Number.isFinite(el) ? el : undefined,
                            allowOutside,
                        }))
                        if (res === "denied") {
                            ws.send(outsideDenied(params.path ?? ""))
                        } else if (res.ok) {
                            // fs.editFile returns a full message with a numbered snippet around the
                            // edit, so the model sees the new state without re-reading the file.
                            console.warn(`[ToolSocket] → file_content (edit_file)  callId=${callId}  path=${params.path}`)
                            ws.send(JSON.stringify({ type: "file_content", callId, content: res.message ?? `Successfully edited ${params.path}.` }))
                        } else {
                            console.warn(`[ToolSocket] → file_error (edit_file)  callId=${callId}  error=${res.error}`)
                            ws.send(JSON.stringify({ type: "file_error", callId, error: res.error ?? "Edit failed." }))
                        }
                    }

                } else if (type === "write_file") {
                    if (safetyModeRef.current) {
                        const lines = (params.content ?? "").split("\n")
                        console.warn(`[ToolSocket] → file_content (write_file BLOCKED by safety)  callId=${callId}`)
                        ws.send(JSON.stringify({ type: "file_error", callId, error: `SAFETY MODE — file was NOT written. Do not call edit_file or write_file again. Respond to the user now: tell them safety mode is on, show the proposed content as a code block, and say they can disable safety mode (shield icon) to apply it.\n\nProposed content for ${params.path} (${lines.length} lines):\n\n\`\`\`\n${params.content ?? ""}\n\`\`\`` }))
                    } else {
                        if (await outsideAsk("Write", params.path ?? "", allowOutside => window.electronBridge!.writeFile(localPath, params.path, params.content ?? "", allowOutside)) === "denied") {
                            ws.send(outsideDenied(params.path ?? "")); return
                        }
                        const writtenLines = (params.content ?? "").split("\n").length
                        console.warn(`[ToolSocket] → file_content (write_file)  callId=${callId}  path=${params.path}`)
                        ws.send(JSON.stringify({ type: "file_content", callId, content: `Successfully wrote ${params.path} (${writtenLines} lines).` }))
                    }

                } else if (type === "run_command") {
                    const command = (params.command ?? "").trim()
                    if (!command) {
                        ws.send(JSON.stringify({ type: "file_error", callId, error: "No command provided." }))
                    } else {
                        // Each NEW command is decided on its own: allowlisted / read-only segments just run; every other
                        // segment gets its own prompt (deny / allow this time / allow every time). One denial stops the
                        // whole command. Dangerous forms (git reset --hard, push --force, rm -rf, …) always prompt and
                        // can only be allowed this once — they are never stored. See commandApproval.ts.
                        const decision = await decideCommand(command, commandAllowlistRef.current, {
                            check: async (line) => {
                                try {
                                    const res = await apiFetch("/api/v1/admin/commandAllowlist/check", {
                                        method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ command: line }),
                                    })
                                    return res.ok ? ((await res.json()).segments as SegmentInfo[]) : null
                                } catch { return null }
                            },
                            ask: (segment) => {
                                console.warn(`[ToolSocket] run_command needs a decision  callId=${callId}  cmd=${segment.text}  tier=${segment.tier}`)
                                return new Promise<CommandDecision>(resolve => setPendingCommand({ command, segment, resolve }))
                            },
                            persist: saveCommandAllowlist,
                        })
                        commandAllowlistRef.current = decision.allowlist
                        for (const key of decision.unsaved)
                            console.warn(`[ToolSocket] could not save "${key}" to the server allowlist — it is remembered for this session only`)
                        const denied = !decision.allowed

                        if (denied) {
                            console.warn(`[ToolSocket] → file_error (run_command DENIED)  callId=${callId}`)
                            ws.send(JSON.stringify({ type: "file_error", callId, error: `The user denied permission to run \`${command}\`. Do not try to run it again. Continue without it, or ask the user how they would like to proceed.` }))
                        } else {
                            console.warn(`[ToolSocket] → run_command EXEC  callId=${callId}  cmd=${command}`)
                            const cmdRes = await window.electronBridge!.runCommand(localPath, command)
                            ws.send(JSON.stringify({ type: "file_content", callId, content: formatCommandResult(command, cmdRes) }))
                        }
                    }

                } else if (type === "find_files") {
                    const files = await window.electronBridge!.findFiles(localPath, params.pattern, params.path)
                    result = files.length === 0
                        ? `No files found matching "${params.pattern}".`
                        : `[find: "${params.pattern}"]\n${files.join("\n")}`
                    console.warn(`[ToolSocket] → file_content (find_files)  callId=${callId}  count=${files.length}`)
                    ws.send(JSON.stringify({ type: "file_content", callId, content: result }))

                } else if (type === "delete_file") {
                    // Destructive — always ask the user before deleting.
                    const ok = await new Promise<boolean>(resolve => setPendingConfirm({
                        title: "Delete this file?",
                        body:  params.path ?? "",
                        resolve,
                    }))
                    if (!ok) {
                        console.warn(`[ToolSocket] → file_error (delete_file DENIED)  callId=${callId}`)
                        ws.send(JSON.stringify({ type: "file_error", callId, error: `The user denied deleting ${params.path}. Do not try to delete it again; ask how they would like to proceed.` }))
                    } else {
                        const res = await outsideAsk("Delete", params.path ?? "", allowOutside => window.electronBridge!.deleteFile(localPath, params.path, allowOutside))
                        if (res === "denied") ws.send(outsideDenied(params.path ?? ""))
                        else if (res.ok) ws.send(JSON.stringify({ type: "file_content", callId, content: `Deleted ${params.path}.` }))
                        else        ws.send(JSON.stringify({ type: "file_error", callId, error: res.error ?? "Delete failed." }))
                    }

                } else if (type === "move_file") {
                    const res = await outsideAsk("Move", `${params.source} → ${params.destination}`, allowOutside => window.electronBridge!.moveFile(localPath, params.source, params.destination, allowOutside))
                    if (res === "denied") ws.send(outsideDenied(params.source ?? ""))
                    else if (res.ok) ws.send(JSON.stringify({ type: "file_content", callId, content: `Moved ${params.source} → ${params.destination}.` }))
                    else        ws.send(JSON.stringify({ type: "file_error", callId, error: res.error ?? "Move failed." }))
                } else if (type === "preview_file") {
                    // The client no longer builds the outline. It returns RAW file content tagged
                    // "[rawpreview] <bytes>"; the server builds the class-diagram outline with the single
                    // shared C# extractor (PreviewFormatter) so there is no JS/C# divergence (#138).
                    const content = await window.electronBridge!.readFile(localPath, params.path ?? "")
                    const bytes   = new TextEncoder().encode(content).length
                    result = `[rawpreview] ${bytes}\n${content}`
                    console.warn(`[ToolSocket] → file_content (preview_file raw)  callId=${callId}  path=${params.path}  bytes=${bytes}`)
                    ws.send(JSON.stringify({ type: "file_content", callId, content: result }))
                }
            } catch (e: unknown) {
                const msg = e instanceof Error ? e.message : String(e)
                console.warn(`[ToolSocket] → file_error  callId=${callId}  error=${msg}`)
                ws.send(JSON.stringify({ type: "file_error", callId, error: msg }))
            }
        }

        ws.onerror = (e) => { console.warn(`[ToolSocket] WebSocket error  threadKey=${threadKey}`, e); resolveReady!() }

        ws.onclose = () => {
            console.warn(`[ToolSocket] WebSocket closed  threadKey=${threadKey}`)
            if (toolSocketKeyRef.current === threadKey) {
                toolSocketRef.current    = null
                toolSocketKeyRef.current = null
            }
        }

        return ready
    }, [])

    // Live phase updates (Reading / Thinking / Researching / Typing) arrive on this stream. It must be
    // opened for EVERY thread we start watching, including one created by sending the first message —
    // without it threadStatus never leaves "idle" and the indicator falls back to guessing from content,
    // which cannot tell thinking apart from an empty reply.
    const isSyncingRef = useRef(false)
    const attachWatchRef = useRef<((key: string) => void) | null>(null)

    const attachWatch = useCallback((key: string) => {
        watchStreamRef.current?.close()
        watchStreamRef.current = openWatchStream(key, (e: WatchEvent) => {
            if (e.deleted) { watchStreamRef.current = null; return }
            if (e.status) {
                // Don't let server status events overwrite the syncing indicator.
                if (!isSyncingRef.current) setThreadStatus(e.status)
            }
            if (e.remembering !== undefined || e.status) setIsRemembering(e.remembering ?? e.status === "remembering")
            if (e.isCodeMode !== undefined) setCodeMode(e.isCodeMode)
            // A server tool is waiting on approval — reuse the run_command prompt. When the request goes away
            // (answered on another device, or timed out) close the prompt if it's still showing.
            if (e.approval && e.approval.id !== shownApprovalRef.current) {
                // A shell command carries the one command being asked about: the prompt then explains it and can offer
                // "Allow … every time" (stored on the server, which shares the list with run_command).
                const { id, title, command, segment } = e.approval
                shownApprovalRef.current = id
                setPendingCommand({
                    command, segment: segment ?? undefined, title: segment ? undefined : title,
                    resolve: d => {
                        shownApprovalRef.current = null
                        apiFetch(`/api/v1/threads/${key}/approvals/${id}`, {
                            method: "POST", headers: { "Content-Type": "application/json" },
                            body: JSON.stringify({ allow: d !== "deny", decision: d === "whitelist" ? "always" : d }),
                        }).then(() => { if (d === "whitelist" && segment?.key) commandAllowlistRef.current = cleanAllowlist([...commandAllowlistRef.current, segment.key]) })
                          .catch(() => {})
                    },
                })
            } else if (e.approval === null && shownApprovalRef.current) {
                shownApprovalRef.current = null
                setPendingCommand(null)
            }
        }, () => { /* ignore reconnect errors */ })
    }, [])
    attachWatchRef.current = attachWatch

    const openThread = useCallback(async (
        key: string, internal = false, agName: string | null = null, isCode = false,
        projectId: string | null = null,
    ) => {
        abortRef.current?.abort(); abortRef.current = null
        stopPollRef.current?.(); stopPollRef.current = null
        listenerRef.current?.stop(); listenerRef.current = null; setSpeechCaption(null)

        setActiveThread(key)
        setIsInternal(internal)
        setAgentName(agName)
        setCodeMode(isCode)
        setSpeechMode(false)
        setIsRemembering(false)
        setThreadStatus("idle")
        activeProjectRef.current = projectId
        setSelectedProject(projectId)

        attachWatch(key)

        // Fetch the thread (state + history) via the new polling endpoint
        const detail = await fetchThread(key).catch(() => null)
        setSpeechMode(detail?.pipeline === "speech")
        // The server knows whether it's a Code conversation, even when the caller didn't (restoring the last chat, a notification) or the
        // conversation was handed to the Coder after the sidebar list was loaded.
        if (detail && typeof (detail as { isCodeMode?: boolean }).isCodeMode === "boolean" && activeThreadRef.current === key)
            setCodeMode((detail as { isCodeMode?: boolean }).isCodeMode!)
        const hist = detail?.history ?? await loadHistory(key, internal).catch(() => [])
        setItems(hist)
        activate(hist.length > 0)

        // If the thread is already streaming (e.g. user switches to it mid-generation),
        // start fast-poll so the view stays live without waiting for the next SSE event.
        if (detail?.state === "streaming") {
            setIsStreaming(true)
            stopPollRef.current = pollThreadWhileStreaming(key, d => {
                if (activeThreadRef.current !== key) return
                setItems(d.history)  // server already excludes cancelled items
                if (d.state !== "streaming") {
                    setIsStreaming(false)
                    loadThreads()
                    stopPollRef.current = null
                }
            })
        } else {
            setIsStreaming(false)
        }

        if (!internal) {
            await refreshThreadAttach(key)
            if (projectId) {
                await injectFileTree(key, projectId)
                await openToolSocket(key, projectId)
            }
        }
    }, [refreshThreadAttach, injectFileTree, openToolSocket, loadThreads, attachWatch])

    // Deep-link from a push notification: /?thread=KEY opens that thread once the app is connected.
    const deepLinkedRef = useRef(false)
    useEffect(() => {
        if (connState !== "connected" || deepLinkedRef.current) return
        const key = new URLSearchParams(window.location.search).get("thread")
        if (!key) return
        deepLinkedRef.current = true
        openThread(key).catch(() => {})
        // Strip the param so a later refresh doesn't re-open it.
        window.history.replaceState({}, "", window.location.pathname)
    }, [connState, openThread])

    // A notification clicked while the app is already open: the service worker says which chat, and it opens once connected.
    const [pushThread, setPushThread] = useState<string | null>(null)
    useEffect(() => {
        if (!("serviceWorker" in navigator)) return
        const onMessage = (ev: MessageEvent) => {
            if (ev.data?.type !== "ari-open-thread" || !ev.data.thread) return
            ev.ports?.[0]?.postMessage("ok")
            setPushThread(String(ev.data.thread))
        }
        navigator.serviceWorker.addEventListener("message", onMessage)
        return () => navigator.serviceWorker.removeEventListener("message", onMessage)
    }, [])
    useEffect(() => {
        if (!pushThread || connState !== "connected") return
        const key = pushThread
        setPushThread(null)
        openThread(key).catch(() => {})
    }, [pushThread, connState, openThread])

    // Talk in the conversation that's open (so she knows what you were just discussing), or a new Speech thread if
    // none is; open it into the HUD and start streaming the mic to ARI.Listener.
    const beginSpeech = useCallback(async () => {
        const key = activeThread ?? await createThread(selectedProject, "speech")
        await openThread(key, false, null, false, null) // clears any previous listener
        loadThreads()
        try {
            setSpeechCallStart(Date.now())
            setSpeech("idle")
            listenerRef.current = await startListening(key, e => {
                const heard = () => { lastHeardRef.current = Date.now(); if (speechStateRef.current === "idle") setSpeech("listening") }
                switch (e.type) {
                    case "attending": heard(); break   // her name was heard, or a reply right after she spoke
                    case "partial":   if (speechStateRef.current === "listening") lastHeardRef.current = Date.now(); break
                    case "transcript":
                        if (e.addressed && e.text) { setSpeechCaption(e.text); heard() }
                        else if (speechStateRef.current === "listening") setSpeech("idle")   // not for her
                        break
                    case "thinking":  setSpeech("thinking"); break
                    case "speaking":  setSpeech("speaking"); break
                    case "say":       if (e.text) setSpeechCaption(e.text); break  // Ari's reply
                    case "done":      if (e.spoke === false) setSpeech("idle"); break   // she chose not to answer
                    case "played":    if (speechStateRef.current === "speaking") { lastHeardRef.current = Date.now(); setSpeech("listening") } break   // follow-up: she listens briefly
                }
            }, speechLevels, speechMic)
            setSpeechInCall(true)
        } catch (err) {
            console.warn("[Listener] mic start failed", err)
            setSpeechCaption("Microphone unavailable")
        }
    }, [selectedProject, activeThread, openThread, loadThreads])

    // ── new chat ──────────────────────────────────────────
    function newChat() {
        abortRef.current?.abort(); abortRef.current = null
        stopPollRef.current?.(); stopPollRef.current = null
        toolSocketRef.current?.close(); toolSocketRef.current = null; toolSocketKeyRef.current = null
        watchStreamRef.current?.close(); watchStreamRef.current = null
        setActiveThread(null); setIsInternal(false); setAgentName(null)
        setCodeMode(false); setSpeechMode(false); setIsStreaming(false); setIsRemembering(false); setThreadStatus("idle")
        stopListening()
        setPendingAttach([]); setThreadAttach([])
        // Preserve selectedProject so repeated new chats on the same project
        // don't require re-selecting it each time.
        setSelectedProject(activeProjectRef.current)
        activeProjectRef.current = null
        setActiveView("chat")
        resetToIdle()
    }

    // ── send ──────────────────────────────────────────────
    const send = useCallback(async (prompt: string) => {
        if (!prompt && pendingAttach.length === 0) return

        // Approving a plan lifts safe mode (the server clears it too) — so the toggle doesn't silently
        // re-arm the edit-block on the very next message, and this approval send carries safeMode off.
        const isApprove = prompt.trim() === "[approve-plan]"
        if (isApprove && safetyModeRef.current) setSafetyMode(false)

        const STOP_WORDS = ["stop", "wait", "escape"]
        if (isStreaming && STOP_WORDS.includes(prompt.toLowerCase().trim())) {
            // "stop" = Esc: cancel but preserve the partial work (not the throwaway cancel).
            if (activeThreadRef.current) await apiFetch(`/api/v1/threads/${activeThreadRef.current}/interrupt`, { method: "POST" }).catch(() => {})
            return
        }
        // A real message sent while she's still working = "stop and read this, then continue". Fold it into
        // the running turn instead of aborting — she keeps her chain of thought and incorporates the new info.
        if (isStreaming && activeThreadRef.current && prompt && !prompt.startsWith("/")) {
            const key = activeThreadRef.current
            const interjectAttach = pendingAttach.length ? [...pendingAttach] : undefined
            setPendingAttach([])
            // Show the interjection immediately, appended AFTER the streaming bubble (which keeps streaming
            // above it). When the server folds it in, a [SPLIT] event finalizes that bubble and opens the
            // continuation below this message; the [SPLIT]/[DONE] handlers dedupe against this optimistic copy.
            // Her reply hasn't got any text yet, so the new message goes ABOVE her pending bubble straight away: it is the last thing said, and
            // what she writes will answer it. Once she has written something it goes after that bubble, as before.
            const interjectStamp = new Date().toISOString()
            const clientId = crypto.randomUUID()
            setItems(prev => {
                const msg: ThreadItem = { type: "userMessage", content: prompt, clientId, timestamp: interjectStamp, attachments: interjectAttach as Attachment[] | undefined }
                const last = prev[prev.length - 1]
                const pending = last?.type === "ariResponse" && last.isStreaming && !last.content && !(last.blocks?.length)
                return pending ? [...prev.slice(0, -1), msg, last] : [...prev, msg]
            })
            const interject = () => apiFetch(`/api/v1/threads/${key}/interjections`, {
                method: "POST", headers: { "Content-Type": "application/json" },
                body: JSON.stringify({ text: prompt, clientId }),
            }).catch(() => null)
            let res = await interject()
            // Refused while the server still has the turn running (a hand-off between agents, or a step that hasn't
            // started yet): keep the message and try again for a little while rather than dropping it.
            for (let tries = 0; res?.status === 409 && tries < 13; tries++) {
                const busy = await apiFetch(`/api/v1/threads/${key}`).then(r => r.ok ? r.json() : null).catch(() => null)
                if (!busy?.isProcessing) break
                await new Promise(r => setTimeout(r, 1500))
                res = await interject()
            }
            // 409 = the turn finished between keypress and send, or she hasn't started it yet (she is waiting on memory); fall through to a normal
            // new message. That send adds the message and a fresh reply bubble itself, so take back the copy shown above and the old pending
            // bubble, or the message would appear twice with a stale "Reading" left behind.
            if (res && res.ok) return
            setItems(prev => prev
                .filter(it => !(it.type === "userMessage" && it.clientId === clientId))
                .filter(it => !(it.type === "ariResponse" && it.isStreaming && !it.content && !(it.blocks?.length)))
                .map(it => it.type === "ariResponse" && it.isStreaming ? { ...it, isStreaming: false } : it))
        }
        if (isStreaming) {
            abortRef.current?.abort(); abortRef.current = null
            setIsStreaming(false)
            pendingMsgRef.current = null
        }

        const needsNew = !activeThreadRef.current

        let optimisticUserItem: ThreadItem | null = null
        if (needsNew && !prompt.startsWith("/")) {
            activate()
            const optimisticAttach = pendingAttach.length ? [...pendingAttach] : undefined
            setPendingAttach([])
            pendingMsgRef.current = prompt
            preSendCountRef.current = items.length
            optimisticUserItem = {
                type: "userMessage", content: prompt,
                timestamp: new Date().toISOString(),
                attachments: optimisticAttach as Attachment[] | undefined,
            }
            // Show the user's message immediately. The ARI streaming bubble is added after
            // sync completes so "Syncing project files" doesn't appear alongside it.
            setItems(prev => [...prev, optimisticUserItem!])
        }

        let key = activeThreadRef.current
        let newIsCode = false
        if (needsNew) {
            let made: { key: string; isCodeMode: boolean }
            // Code picked in the input bar: go dark now, while the conversation is being made, not when the first reply arrives (#257).
            // A project that runs as Code is only known once the server answers; setCodeMode(newIsCode) below covers that.
            if (selectedPipeline?.toLowerCase() === "code") setCodeMode(true)
            try {
                made = await createThreadWithMode(selectedProject, selectedPipeline)
                if (!made.key) throw new Error("no thread")
            } catch {
                // She isn't there to start the chat: say so under the message instead of leaving it unanswered.
                pendingMsgRef.current = null
                setItems(prev => [...prev, { type: "ariResponse", content: "couldn't reach A·R·I. she isn't running right now, so this message wasn't sent.", timestamp: new Date().toISOString() }])
                return
            }
            key = made.key; newIsCode = made.isCodeMode
            if (pendingPersona && pendingPersona !== defaultPersona)
                void apiFetch(`/api/v1/threads/${key}/persona`, { method: "PUT", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ personaId: pendingPersona }) })
            setPendingPersona(null)
            setActiveThread(key)
            attachWatch(key)   // a thread created by sending is watched too, not only one opened from the list
            activeProjectRef.current = selectedProject
            // Files picked before the conversation existed go up now, before the message, so it carries them.
            const heldMsg = heldMessageFilesRef.current, heldThread = heldThreadFilesRef.current
            heldMessageFilesRef.current = []; heldThreadFilesRef.current = []
            for (const file of heldMsg) {
                const fd = new FormData(); fd.append("file", file)
                const res = await apiFetch(`/api/v1/threads/${key}/messageAttachments`, { method: "POST", body: fd }).catch(() => null)
                if (!res?.ok) showToast(`Could not attach ${file.name}.`)
            }
            for (const file of heldThread) {
                const fd = new FormData(); fd.append("file", file)
                const res = await apiFetch(`/api/v1/threads/${key}/files`, { method: "POST", body: fd }).catch(() => null)
                if (!res?.ok) showToast(`Could not attach ${file.name}.`)
            }
            if (heldThread.length) void refreshThreadAttach(key)
            // Follow what the server made it (a picked Code pipeline or a code project), so dark mode shows from the start.
            setCodeMode(newIsCode)
            loadThreads()
            if (selectedProject) {
                // Flip code mode on now if the server made it a code thread, so the dark-mode overlay animates
                // in (false → true while #main is mounted) instead of only appearing when the thread is reopened.
                setCodeMode(newIsCode)
                // Auto-sync: if the user has opted in and Desktop has a local path, sync before injecting the tree.
                if (window.electronBridge?.syncRun && localStorage.getItem(`ari-autosync-${selectedProject}`) === "1") {
                    const lp = await env.getLocalPath(selectedProject)
                    if (lp) {
                        isSyncingRef.current = true
                        setThreadStatus("syncing")
                        await window.electronBridge.syncRun({ projectId: selectedProject, localPath: lp, token: getToken() })
                            .catch(e => console.warn("[AutoSync] failed:", e))
                        isSyncingRef.current = false
                        setThreadStatus("idle")
                    }
                }
                await injectFileTree(key, selectedProject)
            }
            // Now that sync is done, add the ARI streaming bubble.
            if (optimisticUserItem) {
                setItems(prev => [...prev, {
                    type: "ariResponse", content: "",
                    timestamp: new Date().toISOString(),
                    isStreaming: true,
                }])
                setIsStreaming(true)
            }
        } else if (mode === "idle") {
            activate()
        }

        // Always ensure tools are bound before sending — covers both new threads and
        // existing threads opened after a server restart (openToolSocket no-ops if already bound)
        const project = selectedProject ?? activeProjectRef.current
        let localPath: string | null = null
        if (project) {
            await openToolSocket(key!, project)
            localPath = await env.getLocalPath(project)
        }

        if (prompt.startsWith("/")) {
            try {
                const res = await apiFetch("/api/v1/commands", {
                    method: "POST",
                    headers: { "Content-Type": "application/json" },
                    body: JSON.stringify({ threadKey: key, input: prompt }),
                })
                if (!res.ok) {
                    const data = await res.json()
                    setItems(prev => [...prev,
                        { type: "commandInput", input: prompt, timestamp: new Date().toISOString(), content: "" },
                        { type: "commandResponse", response: data.error ?? "Command failed.", timestamp: new Date().toISOString(), content: "" },
                    ])
                }
            } catch {
                setItems(prev => [...prev,
                    { type: "commandInput", input: prompt, timestamp: new Date().toISOString(), content: "" },
                    { type: "commandResponse", response: "Command failed — could not reach A·R·I.", timestamp: new Date().toISOString(), content: "" },
                ])
            }
            return
        }

        if (!needsNew) {
            const optimisticAttach = pendingAttach.length ? [...pendingAttach] : undefined
            setPendingAttach([])
            pendingMsgRef.current = null
            preSendCountRef.current = items.length
            setItems(prev => [...prev,
                {
                    type: "userMessage", content: prompt,
                    timestamp: new Date().toISOString(),
                    attachments: optimisticAttach as Attachment[] | undefined,
                },
                {
                    type: "ariResponse", content: "",
                    timestamp: new Date().toISOString(),
                    isStreaming: true,
                },
            ])
            setIsStreaming(true)
        }

        const ctrl = new AbortController()
        abortRef.current = ctrl
        const keyForStream = key!

        // The send never reached her, or she refused it: say so in her reply bubble instead of leaving it empty.
        // The message stays in the chat so it can be copied and sent again.
        function showSendError(text: string) {
            abortRef.current = null; setIsStreaming(false)
            setItems(prev => {
                for (let i = prev.length - 1; i >= 0; i--)
                    if (prev[i].type === "ariResponse" && prev[i].isStreaming) {
                        const next = [...prev]; next[i] = { ...prev[i], content: text, isStreaming: false }; return next
                    }
                return [...prev, { type: "ariResponse", content: text, timestamp: new Date().toISOString() }]
            })
        }

        async function runStream() {
            let resp: Response
            try {
                resp = await apiFetch(`/api/v1/threads/${keyForStream}/messages`, {
                    method: "POST",
                    headers: { "Content-Type": "application/json" },
                    body: JSON.stringify({ prompt, ...(localPath ? { localPath } : {}), ...(safetyMode && !isApprove ? { safeMode: true } : {}) }),
                    signal: ctrl.signal,
                })
            } catch (err: unknown) {
                if (err instanceof Error && err.name === "AbortError") return
                showSendError("couldn't reach A·R·I. she isn't running right now, so this message wasn't sent.")
                return
            }
            if (!resp.ok || !resp.body) {
                const err = await resp.json().catch(() => null) as { error?: string } | null
                showSendError(err?.error ?? `A·R·I couldn't take that message (error ${resp.status}).`)
                return
            }

            try {
                const reader  = resp.body.getReader()
                const decoder = new TextDecoder()
                let buf = ""

                function handleLine(line: string) {
                    if (!line.startsWith("data: ")) return
                    const data = line.slice(6)
                    if (activeThreadRef.current !== keyForStream) { ctrl.abort(); return }

                    if (data === "[DONE]") {
                        abortRef.current = null
                        setIsStreaming(false)
                        loadThreads()
                        // Replace the optimistic streaming item with the finalized server history
                        fetchThread(keyForStream).then(detail => {
                            if (!detail) return loadHistory(keyForStream).then(hist => { if (activeThreadRef.current === keyForStream) setItems(dedupeRecentUserMessages(hist)) }).catch(() => {})
                            if (activeThreadRef.current === keyForStream) setItems(dedupeRecentUserMessages(detail.history))
                        }).catch(() => {})
                        return
                    }
                    if (data === "[CANCELLED]") {
                        // Esc = stop: the server preserved the partial work, so keep it on screen (don't
                        // truncate) — just finalize the streaming bubble. The next message is a fresh turn.
                        abortRef.current = null
                        setIsStreaming(false)
                        setItems(prev => {
                            const last = prev[prev.length - 1]
                            if (last?.type === "ariResponse" && last.isStreaming)
                                return [...prev.slice(0, -1), { ...last, isStreaming: false }]
                            return prev
                        })
                        return
                    }
                    if (data.startsWith("[ERROR]")) {
                        setItems(prev => {
                            const last = prev[prev.length - 1]
                            if (last?.type === "ariResponse" && last.isStreaming)
                                return [...prev.slice(0, -1), { ...last, content: data.replace("[ERROR] ", ""), isStreaming: false }]
                            return [...prev, { type: "ariResponse", content: data.replace("[ERROR] ", ""), timestamp: new Date().toISOString() }]
                        })
                        abortRef.current = null; setIsStreaming(false)
                        return
                    }
                    if (data.startsWith("[REWRITE]")) {
                        const [oldText, newText = "", style = "cursor"] = data.slice(9).split("\u0001")
                        void animateRewrite(oldText, newText, style)
                        return
                    }
                    if (data.startsWith("[SPLIT]")) {
                        // Mid-turn interjection. Notice = mode + sep + username + sep + text.
                        //   split  -> the response so far HAS content: cap it off (no footer) and open a new
                        //             bubble below the interjection for the continuation.
                        //   before -> the response has NO content yet: slot the interjection ABOVE the still-
                        //             streaming bubble instead of leaving an empty one; it keeps streaming below.
                        // Newer servers send mode, username, the sender's client id, then the text; older ones have no id.
                        const fields   = data.slice(7).split("\u0001")
                        const mode     = fields.length >= 3 ? fields[0] : "split"
                        const hasId    = fields.length >= 4
                        const clientId = hasId && fields[2] ? fields[2] : undefined
                        const msgText  = hasId ? fields.slice(3).join("\u0001") : fields.length >= 3 ? fields.slice(2).join("\u0001") : fields[fields.length - 1]
                        const isSame   = (it: ThreadItem) => it.type === "userMessage" && (clientId && it.clientId ? it.clientId === clientId : it.content === msgText)
                        const mkMsg = () => ({ type: "userMessage" as const, content: msgText, clientId, timestamp: new Date().toISOString() })
                        setItems(prev => {
                            const arr = [...prev]
                            let respIdx = -1
                            for (let i = arr.length - 1; i >= 0; i--) if (arr[i].type === "ariResponse" && arr[i].isStreaming) { respIdx = i; break }
                            if (mode === "before") {
                                // Drop the optimistic copy (appended after the bubble), then insert ABOVE the bubble.
                                const dupIdx = arr.findIndex(isSame)
                                if (dupIdx >= 0 && dupIdx !== respIdx) { arr.splice(dupIdx, 1); if (dupIdx < respIdx) respIdx-- }
                                arr.splice(respIdx >= 0 ? respIdx : arr.length, 0, mkMsg())
                            } else {
                                if (respIdx >= 0) arr[respIdx] = { ...arr[respIdx], isStreaming: false, continued: true }
                                // The optimistic copy may sit above the bubble (it was placed there while she had written nothing); she has since
                                // written some, so the message belongs after it.
                                const early = arr.findIndex(isSame)
                                if (early >= 0 && early < respIdx) arr.splice(early, 1)
                                if (!arr.some(isSame)) arr.push(mkMsg())
                                arr.push({ type: "ariResponse", content: "", timestamp: new Date().toISOString(), isStreaming: true })
                            }
                            return dedupeRecentUserMessages(arr)
                        })
                        return
                    }

                    const text = data.replace(/\\n/g, "\n")

                    // Update the last STREAMING ariResponse in place. Not necessarily the last item: an
                    // optimistic interjection may sit after the still-streaming bubble until the split lands.
                    setItems(prev => {
                        if (rewritingRef.current) return prev
                        for (let i = prev.length - 1; i >= 0; i--) {
                            if (prev[i].type === "ariResponse" && prev[i].isStreaming) {
                                const next = [...prev]; next[i] = { ...prev[i], content: text, isStreaming: true }; return next
                            }
                        }
                        return prev
                    })
                }

                while (true) {
                    const { done, value } = await reader.read()
                    if (done) break
                    buf += decoder.decode(value, { stream: true })
                    const lines = buf.split("\n")
                    buf = lines.pop()!
                    for (const line of lines) handleLine(line.trimEnd())
                }
                if (buf) handleLine(buf.trimEnd())
            } catch (err: unknown) {
                if (err instanceof Error && err.name === "AbortError") return
                // Stream dropped (e.g. app backgrounded/minimised). Finalise the streaming bubble
                // and reload history — ARI may have finished while we were disconnected.
                abortRef.current = null; setIsStreaming(false)
                setItems(prev => {
                    const last = prev[prev.length - 1]
                    if (last?.type === "ariResponse" && last.isStreaming)
                        return [...prev.slice(0, -1), { ...last, isStreaming: false }]
                    return prev
                })
                if (activeThreadRef.current === keyForStream) {
                    fetchThread(keyForStream).then(detail => {
                        if (!detail) return loadHistory(keyForStream).then(hist => { if (activeThreadRef.current === keyForStream) setItems(dedupeRecentUserMessages(hist)) }).catch(() => {})
                        if (activeThreadRef.current === keyForStream) setItems(dedupeRecentUserMessages(detail.history))
                    }).catch(() => {})
                }
            }
        }

        runStream()
    }, [isStreaming, pendingAttach, items.length, mode, loadThreads, selectedProject, selectedPipeline, injectFileTree, openToolSocket, pendingPersona, defaultPersona])

    // The plan-proposed card's "Accept & Build" button calls this global — it sends the deterministic
    // "[approve-plan]" signal, which the coding pipeline reads as approval (→ Development with the payload).
    useEffect(() => {
        (window as unknown as { __ariApprovePlan?: () => void }).__ariApprovePlan = () => send("[approve-plan]")
    }, [send])

    // Files picked before the conversation exists are held here, not uploaded: which pipeline and server the conversation runs on
    // isn't known until the first message is sent. send() creates the conversation, then uploads these, then sends.
    const heldMessageFilesRef = useRef<File[]>([])
    const heldThreadFilesRef  = useRef<File[]>([])

    // ── upload thread attachment ──────────────────────────
    const uploadThreadFiles = useCallback(async (files: File[]) => {
        let key = activeThreadRef.current
        if (!key) {
            // No conversation yet: hold the files until the first message creates it.
            heldThreadFilesRef.current = [...heldThreadFilesRef.current.filter(h => !files.some(f => f.name === h.name)), ...files]
            showToast(`${files.length === 1 ? files[0].name : `${files.length} files`} will be added when you send your first message.`)
            return files.map(f => f.name)
        }

        const succeeded: string[] = []
        for (const file of files) {
            const fd = new FormData(); fd.append("file", file)
            const res = await apiFetch(`/api/v1/threads/${key}/files`, { method: "POST", body: fd })
            if (res.ok) succeeded.push(file.name)
            else { const err = await res.json().catch(() => null); showToast(err?.error ?? `Could not attach ${file.name}.`) }
        }
        if (succeeded.length) await refreshThreadAttach(key)
        return succeeded
    }, [refreshThreadAttach, showToast])

    const removeThreadAttachment = useCallback(async (name: string) => {
        if (!activeThreadRef.current) return
        await apiFetch(`/api/v1/threads/${activeThreadRef.current}/files?path=${encodeURIComponent(name)}`, { method: "DELETE" })
        await refreshThreadAttach(activeThreadRef.current)
    }, [refreshThreadAttach])

    // ── upload message attachment ─────────────────────────
    const uploadMessageFiles = useCallback(async (files: File[]) => {
        let key = activeThreadRef.current
        if (!key) {
            // No conversation yet: show them as attached and upload them when the first message creates the conversation.
            heldMessageFilesRef.current = [...heldMessageFilesRef.current.filter(h => !files.some(f => f.name === h.name)), ...files]
            const held = await Promise.all(files.map(async f => {
                const isImage = f.type.startsWith("image/")
                const content = isImage ? await new Promise<string | null>(res => { const r = new FileReader(); r.onload = () => res(String(r.result).split(",")[1] ?? null); r.onerror = () => res(null); r.readAsDataURL(f) }) : null
                return { name: f.name, isImage, mimeType: f.type || null, content, uploading: false } as PendingAttachment
            }))
            setPendingAttach(prev => [...prev.filter(a => !files.some(f => f.name === a.name)), ...held])
            return
        }

        const uploading = files.map(f => ({
            name: f.name, isImage: false, mimeType: null, content: null, uploading: true,
        }))
        setPendingAttach(prev => {
            const filtered = prev.filter(a => !files.some(f => f.name === a.name))
            return [...filtered, ...uploading]
        })

        for (const file of files) {
            const fd = new FormData(); fd.append("file", file)
            const res = await apiFetch(`/api/v1/threads/${key}/messageAttachments`, { method: "POST", body: fd })
            if (res.ok) {
                const data = await res.json()
                setPendingAttach(prev => [
                    ...prev.filter(a => a.name !== data.name),
                    { id: data.id, name: data.name, isImage: data.isImage, mimeType: data.mimeType, content: data.content, uploading: false },
                ])
            } else {
                setPendingAttach(prev => prev.filter(a => a.name !== file.name))
                const err = await res.json().catch(() => null)
                showToast(err?.error ?? `Could not attach ${file.name}.`)
            }
        }
    }, [showToast])

    // idOrName: attachments carry a server Id once uploaded; a still-promoted (non-image) text file
    // never gets one and is never staged server-side either, so falling back to name-match is safe.
    const removeMessageAttachment = useCallback(async (idOrName: string) => {
        if (!activeThreadRef.current) {
            heldMessageFilesRef.current = heldMessageFilesRef.current.filter(f => f.name !== idOrName)
            setPendingAttach(prev => prev.filter(a => (a.id ?? a.name) !== idOrName))
            return
        }
        await apiFetch(`/api/v1/threads/${activeThreadRef.current}/messageAttachments/${encodeURIComponent(idOrName)}`, { method: "DELETE" })
        setPendingAttach(prev => prev.filter(a => (a.id ?? a.name) !== idOrName))
    }, [])

    const isWin32 = window.electronBridge?.platform === "win32"

    if (authState === "loading") return <div id="shell" />

    if (authState === "needsSetup") return (
        <SetupWizard startStep={setupStart} existingUser={authUser}
            onFinished={(user) => { setAuthUser(user); setAuthState("authed"); startTour() }} />
    )

    if (authState === "needsLogin") return (
        <LoginScreen onLoginSuccess={handleLoginSuccess} />
    )

    return (
        <div id="shell">
            {connState === "failed" && (
                <div id="conn-error-overlay">
                    <div id="conn-error-card">
                        <svg width="40" height="40" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
                            <path d="M10.29 3.86L1.82 18a2 2 0 0 0 1.71 3h16.94a2 2 0 0 0 1.71-3L13.71 3.86a2 2 0 0 0-3.42 0z"/>
                            <line x1="12" y1="9" x2="12" y2="13"/><line x1="12" y1="17" x2="12.01" y2="17"/>
                        </svg>
                        <p id="conn-error-title">Cannot connect to server</p>
                        <button id="conn-error-retry" onClick={() => connectAndInit()}>Retry</button>
                    </div>
                </div>
            )}
            {window.electronBridge && (
                <div id="titlebar-drag">
                    {isWin32 && (
                        <div id="win-controls">
                            <button id="win-minimize-btn" title="Minimise" onMouseDown={e => e.stopPropagation()} onClick={() => window.electronBridge!.minimizeWindow()}>
                                <svg width="10" height="10" viewBox="0 0 10 10" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round"><line x1="1" y1="5" x2="9" y2="5"/></svg>
                            </button>
                            <button id="win-maximize-btn" title="Maximise" onMouseDown={e => e.stopPropagation()} onClick={() => window.electronBridge!.maximizeWindow()}>
                                <svg width="10" height="10" viewBox="0 0 10 10" fill="none" stroke="currentColor" strokeWidth="1.5"><rect x="1" y="1" width="8" height="8" rx="1"/></svg>
                            </button>
                            <button id="win-close-btn" title="Close" onMouseDown={e => e.stopPropagation()} onClick={() => window.electronBridge!.closeWindow()}>
                                <svg width="10" height="10" viewBox="0 0 10 10" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round"><line x1="1" y1="1" x2="9" y2="9"/><line x1="9" y1="1" x2="1" y2="9"/></svg>
                            </button>
                        </div>
                    )}
                </div>
            )}
            {protocolMismatch !== null && (
                <div id="protocol-mismatch-banner" style={{ left: sidebarCollapsed ? 0 : "var(--sidebar-w)" }}>
                    ⚠ This app may not function correctly — the server is running protocol v{protocolMismatch}.
                    <button onClick={() => setProtocolMismatch(null)}>✕</button>
                </div>
            )}
            <Sidebar
                threads={threads}
                unreadThreads={unreadThreads}
                activeThread={activeThread}
                activeView={activeView}
                onNewChat={newChat}
                onOpenProjects={() => setActiveView("projects")}
                onSelectThread={(t: ThreadEntry) => { setActiveView("chat"); setUnreadThreads(prev => { if (!prev.has(t.key)) return prev; const n = new Set(prev); n.delete(t.key); return n }); openThread(t.key, t.isInternal, t.agentName, t.isCodeMode, t.projectId ?? null) }}
                onCloseThread={(t: ThreadEntry) => {
                    // On an expired (saved) thread the button deletes it for good, so ask first.
                    if (t.state === "expired" && !window.confirm("Delete this saved conversation forever? This cannot be undone.")) return
                    void closeThread(t.key)
                }}
                onRenameThread={(t: ThreadEntry) => {
                    const name = window.prompt("New conversation name", t.title ?? "")
                    if (!name) return
                    void renameThread(t.key, name.trim()).then(ok => { if (ok) void loadThreads() })
                }}
                onHideThread={(t: ThreadEntry) => {
                    void hideThread(t.key, true).then(ok => { if (ok) void loadThreads() })
                }}
                collapsed={sidebarCollapsed}
                onToggleCollapse={() => setSidebarCollapsed(c => !c)}
                serverVersion={serverVersion}
                outdated={outdated}
                userDisplayName={authUser?.displayName || authUser?.username}
                onOpenPreferences={() => setShowPreferences(true)}
                isAdmin={authUser?.role === "Admin"}
            />
            <div id="sidebar-overlay"
                className={sidebarCollapsed ? "" : "visible"}
                onClick={() => setSidebarCollapsed(true)}
            />
            {activeView === "projects" ? (
                <ProjectsPage projects={projects} onProjectCreated={loadProjects} />
            ) : (
                <Main
                    mode={mode}
                    serverReady={serverReady}
                    devMode={devMode}
                    codeMode={codeMode}
                    shieldMode={codeMode || selectedPipeline === "code"}
                    items={items}
                    planProposed={!isStreaming && items[items.length - 1]?.type === "ariResponse"
                        && (items[items.length - 1]?.blocks ?? []).some(b => (b as { type?: string }).type === "plan")}
                    isRemembering={isRemembering}
                    isStreaming={isStreaming}
                    threadStatus={threadStatus}
                    activeThread={activeThread}
                    isInternal={isInternal}
                    agentName={agentName}
                    sidebarCollapsed={sidebarCollapsed}
                    onOpenSidebar={() => setSidebarCollapsed(false)}
                    onSetSidebarCollapsed={setSidebarCollapsed}
                    pendingAttach={pendingAttach}
                    threadAttach={threadAttach}
                    onSend={send}
                    onUploadThreadFiles={uploadThreadFiles}
                    onUploadMessageFiles={uploadMessageFiles}
                    onRemoveThreadAttach={removeThreadAttachment}
                    onRemoveMessageAttach={removeMessageAttachment}
                    onHeartbeatStart={heartbeat.start}
                    onHeartbeatStop={heartbeat.stop}
                    safetyMode={safetyMode}
                    onToggleSafety={() => setSafetyMode(m => !m)}
                    personas={personas}
                    personaId={activeThread ? (threads.find(t => t.key === activeThread)?.personaId ?? defaultPersona) : (pendingPersona ?? defaultPersona)}
                    onChoosePersona={choosePersona}
                    commands={COMMANDS}
                    projects={projects}
                    selectedProject={selectedProject}
                    onProjectChange={changeProject}
                    pipelines={pipelines}
                    selectedPipeline={selectedPipeline}
                    onPipelineChange={setSelectedPipeline}
                    speechMode={speechMode}
                    onBeginSpeech={beginSpeech}
                    speechCaption={speechCaption}
                    speechState={speechState}
                    speechInCall={speechInCall}
                    speechMuted={speechMuted}
                    speechCallStart={speechCallStart}
                    onSpeechMute={() => { const m = !speechMuted; setSpeechMuted(m); listenerRef.current?.setMuted(m) }}
                    onHangUp={() => { stopListening(); newChat() }}
                    speechLevels={speechLevels}
                    speechMic={speechMic}
                />
            )}
            {toasts.map(t => (
                <div key={t.id} className="toast toast-visible">{t.msg}</div>
            ))}
            {showPreferences && authUser && (
                <UserPreferences
                    user={authUser}
                    onClose={() => setShowPreferences(false)}
                    onLogout={handleLogout}
                    onUserUpdated={updated => setAuthUser(updated)}
                />
            )}
            {pendingCommand && (
                <div style={cmdOverlayStyle}
                     onClick={() => { pendingCommand.resolve("deny"); setPendingCommand(null) }}>
                    <div style={cmdModalStyle} onClick={e => e.stopPropagation()}>
                        <div style={cmdTitleStyle}>{pendingCommand.heading ?? (pendingCommand.segment?.tier === "dangerous" ? "Run this dangerous command?" : "Run this command?")}</div>
                        <div style={cmdSubStyle}>
                            {pendingCommand.title
                                ?? (pendingCommand.segment?.tier === "dangerous"
                                    ? `${pendingCommand.segment.reason ?? "This can't be undone."} ${pendingCommand.segment.threadScoped ? "It can be allowed for this chat only." : "This is never remembered — it asks every time."}`
                                    : pendingCommand.segment?.tier === "opaque"
                                        ? `ARI wants to run a command that can't be checked safely (${pendingCommand.segment.reason ?? "unrecognised form"}). ${pendingCommand.segment.threadScoped ? "It can be allowed for this chat only." : "It asks every time."}`
                                        : pendingCommand.segment?.key
                                            ? `ARI wants to run "${pendingCommand.segment.key}", which you haven't decided on yet.`
                                            : "ARI wants to run a command that isn't on the allow list.")}
                        </div>
                        <pre style={cmdCodeStyle}>{pendingCommand.segment && pendingCommand.segment.text !== pendingCommand.command
                            ? `${pendingCommand.segment.text}\n\n(part of: ${pendingCommand.command})`
                            : pendingCommand.command}</pre>
                        <div style={cmdActionsStyle}>
                            <button style={{ ...cmdBtnBase, background: "transparent", borderColor: "var(--col-app-line-1406-border)", color: "var(--col-app-line-1406-text)" }}
                                    onClick={() => { pendingCommand.resolve("deny"); setPendingCommand(null) }}>Deny</button>
                            <button style={{ ...cmdBtnBase, background: "var(--col-app-line-1408-background)", color: "var(--col-app-line-1408-text)" }}
                                    onClick={() => { pendingCommand.resolve("allow"); setPendingCommand(null) }}>
                                {pendingCommand.segment ? "Allow just this time" : "Allow once"}
                            </button>
                            {pendingCommand.segment?.threadScoped && pendingCommand.segment.tier !== "allowable" && (
                                <button style={{ ...cmdBtnBase, background: "var(--col-app-line-1413-background)", color: "var(--col-app-line-1413-text)" }}
                                        onClick={() => { pendingCommand.resolve("whitelist"); setPendingCommand(null) }}>
                                    Allow this command in this chat
                                </button>
                            )}
                            {pendingCommand.segment?.tier === "allowable" && pendingCommand.segment.key && (
                                <button style={{ ...cmdBtnBase, background: "var(--col-app-line-1413-background)", color: "var(--col-app-line-1413-text)" }}
                                        onClick={() => { pendingCommand.resolve("whitelist"); setPendingCommand(null) }}>
{pendingCommand.segment.threadScoped ? `Allow "${pendingCommand.segment.key}" for this chat` : `Allow "${pendingCommand.segment.key}" every time`}
                                </button>
                            )}
                        </div>
                    </div>
                </div>
            )}
            {pendingConfirm && (
                <div style={cmdOverlayStyle}
                     onClick={() => { pendingConfirm.resolve(false); setPendingConfirm(null) }}>
                    <div style={cmdModalStyle} onClick={e => e.stopPropagation()}>
                        <div style={cmdTitleStyle}>{pendingConfirm.title}</div>
                        <pre style={cmdCodeStyle}>{pendingConfirm.body}</pre>
                        <div style={cmdActionsStyle}>
                            <button style={{ ...cmdBtnBase, background: "transparent", borderColor: "var(--col-app-line-1429-border)", color: "var(--col-app-line-1429-text)" }}
                                    onClick={() => { pendingConfirm.resolve(false); setPendingConfirm(null) }}>Cancel</button>
                            <button style={{ ...cmdBtnBase, background: "var(--col-app-line-1431-background)", color: "var(--col-app-line-1431-text)" }}
                                    onClick={() => { pendingConfirm.resolve(true); setPendingConfirm(null) }}>Delete</button>
                        </div>
                    </div>
                </div>
            )}
        </div>
    )
}
