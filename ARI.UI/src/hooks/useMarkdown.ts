import { marked } from "marked"
import hljs from "highlight.js"
import "highlight.js/styles/vs2015.css"

marked.setOptions({ breaks: true, gfm: true })

const COPY_ICON = `<svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="9" y="9" width="13" height="13" rx="2"/><path d="M5 15H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h9a2 2 0 0 1 2 2v1"/></svg>`
const CHECK_ICON = `<svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round"><polyline points="20 6 9 17 4 12"/></svg>`

const TOOL_START_RE = /<!--ari-tool-start:([^:]+):([^>]*?)-->/g
const TOOL_DONE_RE  = /<!--ari-tool-done:([^:]+):([^>]*?)-->/g
const TOOL_END_RE   = /<!--ari-tool-end:([^:]+):([^>]*?)-->/g
const TOOL_ERROR_RE = /<!--ari-tool-error:([^:]+):([^:]*):([^>]*?)-->/g
const TOOL_MODE_RE  = /<!--ari-tool-mode:([^:]+):([^>]*?)-->/g
const FILE_RE       = /<!--ari-file:([^:]+):([^>]*?)-->/g
const IMAGE_RE      = /<!--ari-image:([^:]+):([^>]+?)-->/g
const VISUAL_RE     = /<!--ari-visual:([^:]+):([^>]+?)-->/g
const BROWSER_RE    = /<!--ari-browser:([^>]+?)-->/g

// Shared by the streaming render and the typed-block render, so both match.
function renderFileMarkers(s: string): string {
    return s.replace(FILE_RE, (_, threadKey, rawPath) => {
        const path = decodeMarkerLabel(rawPath)
        const name = path.split("/").pop() || path
        const ext  = (name.includes(".") ? name.split(".").pop()! : "file").toUpperCase().slice(0, 4)
        const href = `/api/v1/threads/${encodeURIComponent(threadKey)}/files/content?path=${encodeURIComponent(path)}`
        if (/\.(mp4|webm|mov)$/i.test(name))
            return `\n\n<div class="tool-card tool-card--video"><video class="tool-card-video" src="${escHtml(href)}" controls playsinline loop preload="metadata"></video>`
                 + `<div class="tool-card-video-row"><a class="tool-card-video-dl" href="${escHtml(href)}" download="${escHtml(name)}">${escHtml(name)}</a>`
                 + `<button class="tool-card-video-open" type="button" data-video-src="${escHtml(href)}" data-video-name="${escHtml(name)}">Full screen</button></div></div>\n\n`
        if (/\.(png|jpe?g|gif|webp)$/i.test(name))
            return `\n\n<div class="tool-card tool-card--image" data-image-src="${escHtml(href)}" data-image-name="${escHtml(name)}">`
                 + `<img class="tool-card-image-thumb" src="${escHtml(href)}" alt="${escHtml(name)}" />`
                 + `<span>${escHtml(name)}</span></div>\n\n`
        return `\n\n<a class="file-card file-card--download" href="${href}" download="${escHtml(name)}" title="Download ${escHtml(name)}">`
             + `<span class="file-card-icon">${escHtml(ext)}</span>`
             + `<span class="file-card-name">${escHtml(name)}</span>`
             + `<span class="file-card-dl" aria-hidden="true"></span></a>\n\n`
    })
}

function escHtml(s: string): string {
    return s.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;")
}

const GLOBE_SVG = '<svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="9"/><path d="M3 12h18M12 3a14 14 0 0 1 0 18M12 3a14 14 0 0 0 0 18"/></svg>'
const BROWSER_RUN_RE = /(?:<!--ari-browser:[^>]+?-->\s*)+/g
function renderBrowserMarkers(s: string): string {
    return s.replace(BROWSER_RUN_RE, run => {
        const steps = [...run.matchAll(BROWSER_RE)].map(m => decodeMarkerLabel(m[1]).trim()).filter(Boolean)
        const text = escHtml(steps.join(" · "))
        return `\n\n<div class="browser-card" role="button" tabindex="0" data-open-browser title="${text}"><span class="bc-ico" aria-hidden="true">${GLOBE_SVG}</span>`
            + `<span class="bc-text"><b>Browser</b>${text}</span><span class="bc-go">Open ›</span></div>\n\n`
    })
}

const EDIT_WINDOW_RE = /<!--ari-(?:edit|review):[^>]*?-->/g
function hideEditMarkers(s: string): string { return s.replace(EDIT_WINDOW_RE, "") }

function renderVisualMarkers(s: string): string {
    return s.replace(VISUAL_RE, (_, threadKey, filename) => {
        const src = `/api/v1/threads/${encodeURIComponent(threadKey)}/files/content?path=${encodeURIComponent(filename)}`
        const title = filename.replace(/\.[a-z0-9]+$/i, "").replace(/[-_]+/g, " ")
        return `\n\n<div class="ari-visual-card" role="button" tabindex="0" data-visual-src="${escHtml(src)}" data-visual-name="${escHtml(filename)}" title="Open beside the chat">`
             + `<span class="ari-visual-card-icon">▣</span><span class="ari-visual-card-name">${escHtml(title)}</span><span class="ari-visual-card-open">open</span></div>\n\n`
    })
}

function renderImageMarkers(s: string): string {
    return s.replace(IMAGE_RE, (_, threadKey, filename) => {
        const src = `/api/v1/threads/${encodeURIComponent(threadKey)}/scratchpad/${encodeURIComponent(filename)}`
        return `\n\n<div class="tool-card tool-card--image" data-image-src="${escHtml(src)}" data-image-name="${escHtml(filename)}">`
             + `<img class="tool-card-image-thumb" src="${escHtml(src)}" alt="${escHtml(filename)}" />`
             + `<span>${escHtml(filename)}</span>`
             + `</div>\n\n`
    })
}

// One viewer shared by every picture and video card: full size, with a download.
let lightboxReady = false
export function ensureImageLightbox() {
    if (lightboxReady) return
    lightboxReady = true
    const overlay = document.createElement("div")
    overlay.id = "ari-lightbox"
    overlay.innerHTML = `<div class="lb-bar"><span class="lb-name"></span><a class="lb-download" download>Download</a><button class="lb-close" type="button">Close</button></div><div class="lb-stage"></div>`
    document.body.appendChild(overlay)
    const stage = overlay.querySelector(".lb-stage") as HTMLElement
    const name = overlay.querySelector(".lb-name") as HTMLElement
    const download = overlay.querySelector(".lb-download") as HTMLAnchorElement

    const close = () => {
        overlay.classList.remove("open")
        stage.innerHTML = ""
    }
    const open = (src: string, fileName: string, isVideo: boolean) => {
        stage.innerHTML = ""
        const media = document.createElement(isVideo ? "video" : "img") as HTMLImageElement | HTMLVideoElement
        media.src = src
        if (media instanceof HTMLVideoElement) {
            media.controls = true
            media.autoplay = true
            media.loop = true
            media.playsInline = true
        }
        stage.appendChild(media)
        name.textContent = fileName
        download.href = src
        download.download = fileName
        overlay.classList.add("open")
    }

    // Clicking the dark space around the picture closes it; clicking the picture itself does not.
    overlay.addEventListener("click", e => {
        if (e.target === overlay || e.target === stage || (e.target as Element).closest(".lb-close")) close()
    })
    document.addEventListener("keydown", e => {
        if (e.key === "Escape" && overlay.classList.contains("open")) close()
    })
    document.addEventListener("click", e => {
        const target = e.target as Element
        const image = target.closest(".tool-card--image") as HTMLElement | null
        if (image?.dataset.imageSrc) {
            open(image.dataset.imageSrc, image.dataset.imageName ?? "image", false)
            return
        }
        const video = target.closest(".tool-card-video-open") as HTMLElement | null
        if (video?.dataset.videoSrc)
            open(video.dataset.videoSrc, video.dataset.videoName ?? "video", true)
    })
}

function decodeMarkerLabel(s: string): string {
    return s
        .replace(/&#45;&#45;/g, "--")
        .replace(/∶/g, ":")
        .replace(/¦/g, "|")
        .replace(/&gt;/g, ">")
}

// Encoded so it survives the marker and JSON transport.
function decodePatch(encoded: string): string {
    if (!encoded) return ""
    try { return atob(encoded) } catch { return "" }
}

const TOOL_VERBS: Record<string, { active: string; done: string }> = {
    read_file:      { active: "Reading",    done: "Read" },
    preview_file:   { active: "Previewing", done: "Previewed" },
    list_directory: { active: "Listing",    done: "Listed" },
    search_files:   { active: "Searching",  done: "Searched" },
    edit_file:      { active: "Editing",    done: "Edited" },
    write_file:     { active: "Writing",    done: "Written" },
    run_command:    { active: "Running",    done: "Ran" },
    git:            { active: "Running git", done: "Ran git" },
    find_files:     { active: "Finding",    done: "Found" },
    delete_file:    { active: "Deleting",   done: "Deleted" },
    move_file:      { active: "Moving",     done: "Moved" },
    revert_file:    { active: "Reverting",  done: "Reverted" },
    spawn_coder:    { active: "Delegating", done: "Delegated" },
    spawn_agent:    { active: "Spawning Agent:", done: "Spawned Agent:" },
    discord_close_dm: { active: "Closing DM with", done: "Closed DM with" },
    build_project:  { active: "Building",   done: "Built" },
}

function parseDiffLabel(rawLabel: string): { fileLabel: string; added: number; removed: number; patch: string } | null {
    const parts = rawLabel.split("|")
    if (parts.length < 2) return null
    const fileLabel = parts[0]
    let added = 0, removed = 0, encoded = ""
    if (parts[1]?.startsWith("+") && parts[2]?.startsWith("-")) {
        added   = parseInt(parts[1].slice(1)) || 0
        removed = parseInt(parts[2].slice(1)) || 0
        encoded = parts[3] ?? ""
    } else if (parts[1]?.startsWith("+")) {
        added   = parseInt(parts[1].slice(1)) || 0
        encoded = parts[2] ?? ""
    } else {
        return null
    }
    let patch = ""
    if (encoded) { try { patch = atob(encoded) } catch { /* ignore */ } }
    return { fileLabel, added, removed, patch }
}

const TOOL_CALL_XML_RE = /<tool_call>[\s\S]*?<\/tool_call>|<tool_call>[\s\S]*$|<\/function[^>]*>|<function=[^>]*>[\s\S]*?<\/function[^>]*>|<function=[^>]*>[\s\S]*$|<parameter=[^>]*>[\s\S]*?<\/parameter>|<\/parameter>/g

function preprocessToolCards(content: string, msgIndex = 0): string {
    content = content.replace(TOOL_CALL_XML_RE, "")

    // Otherwise a card would merge into the paragraph around it.
    content = content.replace(/[ \t]*\n?[ \t]*(<div class="tool-use">[\s\S]*?<\/div>)[ \t]*\n?[ \t]*/g, "\n\n$1\n\n")

    // A queue, so edits to the same file keep their order.
    const diffQueue: Array<{ key: string; added: number; removed: number; patch: string }> = []
    let normalized = content.replace(TOOL_END_RE, (full, name, rawLabel) => {
        const parsed = parseDiffLabel(rawLabel)
        if (!parsed) return full
        diffQueue.push({ key: `${name}:${parsed.fileLabel}`, added: parsed.added, removed: parsed.removed, patch: parsed.patch })
        return `<!--ari-tool-end:${name}:${parsed.fileLabel}-->`
    })

    // A multiset, so several calls to the same file each match.
    const doneCount  = new Map<string, number>()
    const errorCount = new Map<string, number>()
    const BATCH_END = "<!--ari-batch-end-->"
    const ERROR_RE_G = new RegExp(TOOL_ERROR_RE.source, "g")
    for (const m of normalized.matchAll(ERROR_RE_G)) {
        const k = `${m[1]}:${m[2]}`
        errorCount.set(k, (errorCount.get(k) ?? 0) + 1)
    }
    const END_RE_G = new RegExp(TOOL_END_RE.source, "g")
    for (const m of normalized.matchAll(END_RE_G)) {
        const after = m.index! + m[0].length
        if (normalized.indexOf(BATCH_END, after) < 0) continue
        const k = `${m[1]}:${m[2]}`
        doneCount.set(k, (doneCount.get(k) ?? 0) + 1)
    }

    // So several edits to the same file get unique badge ids.
    const occurrence = new Map<string, number>()

    let out = normalized.split(BATCH_END).join("")
    out = out.replace(TOOL_END_RE, "")
    out = out.replace(TOOL_DONE_RE, (_, name, rawLabel) => {
        const web = webCardFromMarker(name, rawLabel, true)
        if (web) return web
        const held = heldCardFromMarker(name, rawLabel, "done")
        if (held) return held
        const verbs = TOOL_VERBS[name] ?? { active: name, done: name }
        const label = decodeMarkerLabel(rawLabel)
        return `\n\n<div class="tool-card tool-card--done"><span>${verbs.done} ${escHtml(label)}</span></div>\n\n`
    })
    // The Accept and Amend actions live in the composer.
    out = out.split("<!--ari-plan-proposed-->").join(
        `\n\n<div class="tool-card tool-card--plan"><span>Ari proposed a plan</span></div>\n\n`)

    // Only the typed-block path can render the diff and its buttons.
    out = out.replace(/<!--ari-persona-edit:[^>]*?-->/g,
        `\n\n<div class="tool-card tool-card--plan"><span>Ari proposed a persona change</span></div>\n\n`)

    out = renderFileMarkers(out)
    out = renderBrowserMarkers(renderVisualMarkers(renderImageMarkers(hideEditMarkers(out))))

    // An info card, not an error.
    out = out.replace(TOOL_MODE_RE, (_, _name, rawLabel) => {
        const label = decodeMarkerLabel(rawLabel)
        return `\n\n<div class="tool-card tool-card--mode"><span>${escHtml(label)}</span></div>\n\n`
    })
    out = out.replace(TOOL_ERROR_RE, (_, name, rawFile, rawMsg) => {
        const web = webCardFromMarker(name, rawFile, true, true)
        if (web) return web
        const held = heldCardFromMarker(name, rawFile, "error")
        if (held) return held
        const verbs = TOOL_VERBS[name] ?? { active: name, done: name }
        const file  = decodeMarkerLabel(rawFile)
        const msg   = decodeMarkerLabel(rawMsg)
        return `\n\n<div class="tool-card tool-card--error"><span>${verbs.active} ${escHtml(file)}</span><span class="tool-card-error-msg">${escHtml(msg)}</span></div>\n\n`
    })
    out = out.replace(TOOL_START_RE, (_, name, label) => {
        const file      = decodeMarkerLabel(label)
        const cleanFile = file.replace(/\|\+\d+(?:\|-\d+)?$/, "")
        // The server replaces the start marker with the done one.
        if (name === "search_web" || name === "fetch_page")
            return webCardFromMarker(name, label, false)!
        const verbs = TOOL_VERBS[name] ?? { active: name, done: name }
        const key   = `${name}:${cleanFile}`
        const occ   = occurrence.get(key) ?? 0
        occurrence.set(key, occ + 1)
        const badgeKey = `${key}:${msgIndex}:${occ}`
        // The error card renders at the error point instead.
        const errRemaining = errorCount.get(key) ?? 0
        if (errRemaining > 0) {
            errorCount.set(key, errRemaining - 1)
            return ""
        }
        const held = heldCardFromMarker(name, label, "active")
        if (held) return held
        const remaining = doneCount.get(key) ?? 0
        if (remaining > 0) {
            doneCount.set(key, remaining - 1)
            // Keeps order for edits to the same file.
            const idx = diffQueue.findIndex(item => item.key === key)
            const diff = idx >= 0 ? diffQueue.splice(idx, 1)[0] : null
            if (diff) {
                const addBadge = diff.added   > 0 ? `<span class="diff-badge diff-badge--add" data-target="${diff.added}" data-dir="up" data-badge-id="${badgeKey}:add">+<span class="badge-digits">0</span></span>`   : ""
                const delBadge = diff.removed > 0 ? `<span class="diff-badge diff-badge--del" data-target="${diff.removed}" data-dir="down" data-badge-id="${badgeKey}:del">-<span class="badge-digits">0</span></span>` : ""
                const badges = `<span class="diff-badges">${addBadge}${delBadge}</span>`
                if (diff.patch) {
                    const lines = diff.patch.split("\n").map(l => {
                        if (l.startsWith("+")) return `<div class="diff-line diff-line--add">${escHtml(l)}</div>`
                        if (l.startsWith("-")) return `<div class="diff-line diff-line--del">${escHtml(l)}</div>`
                        return `<div class="diff-line">${escHtml(l)}</div>`
                    }).join("")
                    return `\n\n<details class="tool-card tool-card--done tool-card--diff"><summary><span>${verbs.done} ${escHtml(cleanFile)}</span>${badges}</summary><div class="tool-card-diff">${lines}</div></details>\n\n`
                }
                // Too large to encode, but still expandable.
                return `\n\n<details class="tool-card tool-card--done tool-card--diff"><summary><span>${verbs.done} ${escHtml(cleanFile)}</span>${badges}</summary><div class="tool-card-diff tool-card-diff--too-large">Diff is too large to display</div></details>\n\n`
            }
            return `\n\n<div class="tool-card tool-card--done"><span>${verbs.done} ${escHtml(cleanFile)}</span></div>\n\n`
        }
        const countMatch = label.match(/\|\+(\d+)(?:\|-(\d+))?$/)
        const addCount = countMatch ? parseInt(countMatch[1]) : 0
        const delCount = countMatch ? parseInt(countMatch[2] ?? "0") : 0
        const addBadgeLive = addCount > 0 ? `<span class="diff-badge diff-badge--add" data-target="${addCount}" data-dir="up" data-badge-id="${badgeKey}:add">+<span class="badge-digits">0</span></span>` : ""
        const delBadgeLive = delCount > 0 ? `<span class="diff-badge diff-badge--del" data-target="${delCount}" data-dir="down" data-badge-id="${badgeKey}:del">-<span class="badge-digits">0</span></span>` : ""
        const liveBadges = (addBadgeLive || delBadgeLive) ? `<span class="diff-badges">${addBadgeLive}${delBadgeLive}</span>` : `<div class="typing-dots"><b></b><b></b><b></b></div>`
        return `\n\n<div class="tool-card tool-card--active"><span>${verbs.active} ${escHtml(cleanFile)}</span>${liveBadges}</div>\n\n`
    })
    return out
}

const CARD_VERBS: Record<string, { active: string; done: string }> = {
    reading:    { active: "Reading",    done: "Read" },
    previewing: { active: "Previewing", done: "Previewed" },
    reverting:  { active: "Reverting",  done: "Reverted" },
    listing:    { active: "Listing",    done: "Listed" },
    searching:  { active: "Searching",  done: "Searched" },
    finding:    { active: "Finding",    done: "Found" },
    running:    { active: "Running",    done: "Ran" },
    git:        { active: "Running git", done: "Ran git" },
    deleting:   { active: "Deleting",   done: "Deleted" },
    moving:     { active: "Moving",     done: "Moved" },
    delegating: { active: "Delegating", done: "Delegated" },
    startingAgent:  { active: "Spawning Agent:", done: "Spawned Agent:" },
    closingDm:      { active: "Closing DM with", done: "Closed DM with" },
    building:   { active: "Building",   done: "Built" },
    editing:    { active: "Editing",    done: "Edited" },
    writing:    { active: "Writing",    done: "Written" },
}

type PersonaProposalStatus = "pending" | "approved" | "rejected" | "stale"

// 0 streaming, 1 complete, 2 error, 3 cancelled.
type BlockLike = {
    type: string
    state?: number
    text?: string
    fileName?: string
    path?: string
    pattern?: string
    command?: string
    task?: string
    project?: string
    added?: number
    removed?: number
    patch?: string
    label?: string
    blocks?: BlockLike[]
    proposalId?: string
    reason?: string
    oldText?: string
    newText?: string
    status?: PersonaProposalStatus
    query?: string
    results?: number
    enginesDown?: number
    nothingRelevant?: boolean
    url?: string
    title?: string
    name?: string
    wait?: boolean
    replied?: boolean
    count?: number
    partial?: boolean
    report?: string
}

function hostOf(url: string): string {
    try { return new URL(url).hostname.replace(/^www\./, "") } catch { return "" }
}

const SEARCH_ICON =
    `<svg class="tool-card-icon" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" ` +
    `stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><circle cx="11" cy="11" r="8"/>` +
    `<path d="m21 21-4.35-4.35"/></svg>`

function trimLink(url: string, max = 46): string {
    const s = url.replace(/^https?:\/\//i, "").replace(/^www\./i, "").replace(/\/+$/, "")
    return s.length > max ? `${s.slice(0, max - 1)}…` : s
}

export function webSearchCardHtml(query: string, done: boolean, down: number, none: boolean, err = false): string {
    const q    = escHtml(query)
    const dots = `<div class="typing-dots"><b></b><b></b><b></b></div>`
    if (err)   return `\n\n<div class="tool-card tool-card--error tool-card--web">${SEARCH_ICON}<span>Search failed ${q}</span></div>\n\n`
    if (!done) return `\n\n<div class="tool-card tool-card--active tool-card--web">${SEARCH_ICON}<span>Searching ${q}</span>${dots}</div>\n\n`
    if (none)  return `\n\n<div class="tool-card tool-card--done tool-card--web tool-card--empty">${SEARCH_ICON}<span>Searched ${q} · nothing relevant</span></div>\n\n`
    const cls  = down > 0 ? "tool-card--done tool-card--web tool-card--degraded" : "tool-card--done tool-card--web"
    const tail = down > 0 ? ` · ${down} engine${down === 1 ? "" : "s"} rate limited` : ""
    return `\n\n<div class="tool-card ${cls}">${SEARCH_ICON}<span>Searched ${q}${tail}</span></div>\n\n`
}

export function browsingCardHtml(url: string, _title: string, done: boolean, err = false): string {
    const host = hostOf(url)
    // No third-party favicon service is called.
    const icon = host.length > 0
        // A hidden image still takes up its box.
        ? `<img class="tool-card-favicon" src="https://${escHtml(host)}/favicon.ico" alt="" onerror="this.remove()" />`
        : ""
    const link = escHtml(trimLink(url))
    const dots = `<div class="typing-dots"><b></b><b></b><b></b></div>`
    if (err)   return `\n\n<div class="tool-card tool-card--error tool-card--web"><span>Couldn't read</span>${icon}<span>${link}</span></div>\n\n`
    if (!done) return `\n\n<div class="tool-card tool-card--active tool-card--web"><span>Reading</span>${icon}<span>${link}</span>${dots}</div>\n\n`
    return `\n\n<div class="tool-card tool-card--done tool-card--web"><span>Read</span>${icon}<span>${link}</span></div>\n\n`
}

export function parseWebLabel(raw: string): { head: string; results: number; down: number; none: boolean; title: string } {
    const parts = raw.replace(/&#45;&#45;/g, "--").replace(/&gt;/g, ">").split("|")
    const out = { head: parts[0] ?? "", results: 0, down: 0, none: false, title: "" }
    for (const p of parts.slice(1)) {
        if      (p.startsWith("n="))    out.results = parseInt(p.slice(2)) || 0
        else if (p.startsWith("down=")) out.down    = parseInt(p.slice(5)) || 0
        else if (p.startsWith("t="))    out.title   = p.slice(2)
        else if (p === "none")          out.none    = true
    }
    return out
}

function webCardFromMarker(name: string, rawLabel: string, done: boolean, err = false): string | null {
    if (name !== "search_web" && name !== "fetch_page") return null
    const p = parseWebLabel(rawLabel)
    return name === "search_web"
        ? webSearchCardHtml(p.head, done, p.down, p.none, err)
        : browsingCardHtml(p.head, p.title, done, err)
}


type CardState = "active" | "done" | "error"
const DOTS = `<div class="typing-dots"><b></b><b></b><b></b></div>`

function decodeB64Utf8(s: string): string {
    if (!s) return ""
    try { return new TextDecoder().decode(Uint8Array.from(atob(s), c => c.charCodeAt(0))) } catch { return "" }
}

function agentWaitCardHtml(titles: string, count: number, state: CardState, partial: boolean, report: string): string {
    const t = escHtml(titles)
    if (state === "active") return `<div class="tool-card tool-card--active"><span>Waiting For: ${t}</span>${DOTS}</div>`
    if (state === "error")  return `<div class="tool-card tool-card--error"><span>Waiting For: ${t}</span></div>`
    const text = partial ? `Stopped waiting for ${t}` : `${count > 1 ? "Agents" : "Agent"} ${t} complete`
    if (!report) return `<div class="tool-card tool-card--done"><span>${text}</span></div>`
    const body = marked.parse(report, { async: false }) as string
    return `<details class="tool-card tool-card--done tool-card--report"><summary><span>${text}</span></summary><div class="tool-card-report">${body}</div></details>`
}

function dmCardHtml(rawName: string, wait: boolean, replied: boolean, state: CardState): string {
    const n = escHtml(rawName)
    if (state === "active") return `<div class="tool-card tool-card--active"><span>${wait ? `Waiting For: ${n}'s reply` : `Messaging ${n}`}</span>${DOTS}</div>`
    if (state === "error")  return `<div class="tool-card tool-card--error"><span>Couldn't message ${n}</span></div>`
    const text = !wait ? `Messaged ${n}` : replied ? `${n} replied` : `Messaged ${n} · no reply yet`
    return `<div class="tool-card tool-card--done"><span>${text}</span></div>`
}

function heldCardFromMarker(name: string, rawLabel: string, state: CardState): string | null {
    if (name !== "wait_for_agent" && name !== "discord_dm_user") return null
    const parts = rawLabel.split("|")
    const head  = decodeMarkerLabel(parts[0] ?? "")
    if (name === "discord_dm_user")
        return `\n\n${dmCardHtml(head, parts.includes("wait"), parts.includes("replied"), state)}\n\n`
    const n = parts.find(p => p.startsWith("n="))
    const r = parts.find(p => p.startsWith("r="))
    return `\n\n${agentWaitCardHtml(head, n ? parseInt(n.slice(2)) || 1 : 1, state, parts.includes("p"), decodeB64Utf8(r?.slice(2) ?? ""))}\n\n`
}

function diffBadges(added = 0, removed = 0): string {
    const a = added   > 0 ? `<span class="diff-badge diff-badge--add" data-target="${added}" data-dir="up" data-static="1">+<span class="badge-digits">${added}</span></span>`   : ""
    const d = removed > 0 ? `<span class="diff-badge diff-badge--del" data-target="${removed}" data-dir="down" data-static="1">-<span class="badge-digits">${removed}</span></span>` : ""
    return (a || d) ? `<span class="diff-badges">${a}${d}</span>` : ""
}

function wordDiffHtml(oldLine: string, newLine: string): { del: string; add: string } {
    // So punctuation and spaces are their own tokens.
    const tokenise = (s: string) => s.match(/\S+|\s+/g) ?? []
    const a = tokenise(oldLine)
    const b = tokenise(newLine)

    // O(mn), but persona lines are short.
    const m = a.length, n = b.length
    const dp: number[][] = Array.from({ length: m + 1 }, () => new Array(n + 1).fill(0))
    for (let i = m - 1; i >= 0; i--)
        for (let j = n - 1; j >= 0; j--)
            dp[i][j] = a[i] === b[j] ? 1 + dp[i+1][j+1] : Math.max(dp[i+1][j], dp[i][j+1])

    type Op = { kind: "same" | "del" | "add"; tok: string }
    const ops: Op[] = []
    let i = 0, j = 0
    while (i < m || j < n) {
        if (i < m && j < n && a[i] === b[j]) {
            ops.push({ kind: "same", tok: a[i] })
            i++
            j++
        }
        else if (j < n && (i >= m || dp[i][j+1] >= dp[i+1][j])) {
            ops.push({ kind: "add", tok: b[j] })
            j++
        }
        else {
            ops.push({ kind: "del", tok: a[i] })
            i++
        }
    }

    const render = (side: "del" | "add") =>
        ops.filter(o => o.kind === "same" || o.kind === side)
           .map(o => o.kind === "same"
               ? escHtml(o.tok)
               : `<mark class="diff-word diff-word--${side}">${escHtml(o.tok)}</mark>`)
           .join("")

    return { del: render("del"), add: render("add") }
}

function personaEditHtml(block: BlockLike): string {
    const status = block.status ?? "pending"
    const id     = block.proposalId ?? ""

    const oldLines = (block.oldText ?? "").split("\n")
    const newLines = (block.newText ?? "").split("\n")

    let diffHtml = ""
    const maxLen = Math.max(oldLines.length, newLines.length)
    for (let i = 0; i < maxLen; i++) {
        const o = oldLines[i] ?? ""
        const n = newLines[i] ?? ""
        if (i < oldLines.length && i < newLines.length && o !== n) {
            const { del, add } = wordDiffHtml(o, n)
            diffHtml += `<div class="diff-line diff-line--del">- ${del}</div>`
            diffHtml += `<div class="diff-line diff-line--add">+ ${add}</div>`
        } else if (i < oldLines.length) {
            diffHtml += `<div class="diff-line diff-line--del">- ${escHtml(o)}</div>`
        } else {
            diffHtml += `<div class="diff-line diff-line--add">+ ${escHtml(n)}</div>`
        }
    }

    const diff = diffHtml

    const decision = status === "pending"
        ? `<div class="persona-edit-actions">
               <button class="persona-edit-btn persona-edit-approve" data-persona-approve="${escHtml(id)}">Approve &amp; update persona</button>
               <button class="persona-edit-btn persona-edit-reject" data-persona-reject="${escHtml(id)}">Reject</button>
           </div>`
        : `<div class="persona-edit-status persona-edit-status--${escHtml(status)}">${
               status === "approved" ? "Applied to her persona — live from her next message."
             : status === "rejected" ? "Rejected — persona unchanged."
             : "Out of date: the persona changed since this was proposed."
           }</div>`

    return `\n\n<div class="persona-edit persona-edit--${escHtml(status)}">
        <div class="persona-edit-head">Ari wants to change her persona</div>
        ${block.reason ? `<div class="persona-edit-reason">${escHtml(block.reason)}</div>` : ""}
        <div class="persona-edit-diff">${diff}</div>
        ${decision}
    </div>\n\n`
}

export function renderBlockHtml(block: BlockLike): string {
    const done = (block.state ?? 0) === 1
    const err  = (block.state ?? 0) === 2

    if (block.type === "text")     return marked.parse(renderBrowserMarkers(renderVisualMarkers(renderImageMarkers(renderFileMarkers(hideEditMarkers(block.text ?? ""))))), { async: false }) as string
    // Reasoning shows in the thought block, not inline.
    if (block.type === "thinking") return ""

    if (block.type === "plan")
        return `\n\n<div class="tool-card tool-card--plan"><span>Ari proposed a plan</span></div>\n\n`
    if (block.type === "mode")
        return `\n\n<div class="tool-card tool-card--mode"><span>${escHtml(block.text ?? "")}</span></div>\n\n`

    // It is a decision about this conversation, so it carries its own buttons.
    if (block.type === "personaEdit") return personaEditHtml(block)

    if (block.type === "subthread") {
        const inner = (block.blocks ?? []).map(renderBlockHtml).filter(h => h.trim().length > 0)
            .map(h => `<div class="block-seg">${h}</div>`).join("")
        return `<details class="subthread" open><summary class="subthread-head">${escHtml(block.label ?? "")}</summary><div class="subthread-body">${inner}</div></details>`
    }

    // So a card cannot change shape when the response finishes.
    if (block.type === "webSearching")
        return webSearchCardHtml(block.query ?? "", done, block.enginesDown ?? 0,
                                 block.nothingRelevant ?? false, err)
    if (block.type === "browsing")
        return browsingCardHtml(block.url ?? "", block.title ?? "", done, err)

    const state: CardState = err ? "error" : done ? "done" : "active"
    if (block.type === "waitingOnAgent")
        return agentWaitCardHtml(decodeMarkerLabel(block.task ?? ""), block.count ?? 1, state, block.partial ?? false, decodeB64Utf8(block.report ?? ""))
    if (block.type === "messagingUser")
        return dmCardHtml(decodeMarkerLabel(block.name ?? ""), block.wait ?? false, block.replied ?? false, state)

    const verbs = CARD_VERBS[block.type] ?? { active: block.type, done: block.type }
    const label = decodeMarkerLabel(block.fileName ?? block.path ?? block.pattern ?? block.command ?? block.task ?? block.project ?? block.name ?? "")

    if (block.type === "editing" || block.type === "writing") {
        const badges = diffBadges(block.added, block.removed)
        const cls = err ? "tool-card--error" : done ? "tool-card--done tool-card--diff" : "tool-card--active"
        if (done && block.added != null && (block.added > 0 || (block.removed ?? 0) > 0)) {
            const patch = decodePatch(block.patch ?? "")
            const body = patch
                ? patch.split("\n").map(l =>
                    l.startsWith("+") ? `<div class="diff-line diff-line--add">${escHtml(l)}</div>`
                    : l.startsWith("-") ? `<div class="diff-line diff-line--del">${escHtml(l)}</div>`
                    : `<div class="diff-line">${escHtml(l)}</div>`).join("")
                : `<div class="tool-card-diff--too-large">Diff is too large to display</div>`
            return `<details class="tool-card ${cls}"><summary><span>${verbs.done} ${escHtml(label)}</span>${badges}</summary><div class="tool-card-diff">${body}</div></details>`
        }
        const verb = err ? verbs.active : done ? verbs.done : verbs.active
        return `<div class="tool-card ${cls}"><span>${verb} ${escHtml(label)}</span>${badges}</div>`
    }

    const cls = err ? "tool-card--error" : done ? "tool-card--done" : "tool-card--active"
    const verb = err ? verbs.active : done ? verbs.done : verbs.active
    return `<div class="tool-card ${cls}"><span>${verb} ${escHtml(label)}</span></div>`
}

// So the code-block background and header CSS apply.
function wrapCodeBlocks(root: HTMLElement) {
    root.querySelectorAll("pre").forEach(pre => {
        if (pre.parentElement?.classList.contains("code-block")) return
        const wrapper = document.createElement("div")
        wrapper.className = "code-block"
        pre.parentNode!.insertBefore(wrapper, pre)
        wrapper.appendChild(pre)
    })
}

export function renderMd(content: string, msgIndex = 0): string {
    const html = marked.parse(preprocessToolCards(content ?? "", msgIndex), { async: false }) as string
    const tmp = document.createElement("div")
    tmp.innerHTML = html
    wrapCodeBlocks(tmp)
    return tmp.innerHTML
}

export function attachCopyButtons(el: HTMLElement) {
    el.querySelectorAll<HTMLElement>(".code-block").forEach(wrapper => {
        if (wrapper.querySelector(".code-header")) return
        const pre = wrapper.querySelector("pre")
        if (!pre) return

        const codeEl = pre.querySelector("code")
        const langClass = codeEl?.className.match(/language-(\S+)/)
        const lang = langClass ? langClass[1] : ""

        if (codeEl && lang) hljs.highlightElement(codeEl)

        const header = document.createElement("div")
        header.className = "code-header"

        const langSpan = document.createElement("span")
        langSpan.className = "code-lang"
        langSpan.textContent = lang || "code"

        const btn = document.createElement("button")
        btn.className = "code-copy-btn"
        btn.title = "Copy code"
        btn.innerHTML = COPY_ICON
        btn.addEventListener("click", () => {
            const text = codeEl?.innerText ?? pre.innerText
            navigator.clipboard.writeText(text).then(() => {
                btn.innerHTML = CHECK_ICON
                btn.classList.add("copied")
                setTimeout(() => {
                    btn.innerHTML = COPY_ICON
                    btn.classList.remove("copied")
                }, 2000)
            })
        })

        header.appendChild(langSpan)
        header.appendChild(btn)
        wrapper.insertBefore(header, pre)
    })
}

function splitHtmlSegments(html: string): Array<{ isCard: boolean; html: string }> {
    const tmp = document.createElement("div")
    tmp.innerHTML = html
    const result: Array<{ isCard: boolean; html: string }> = []
    let textBuf = ""
    for (const node of Array.from(tmp.childNodes)) {
        if (node.nodeType === Node.ELEMENT_NODE) {
            const el = node as HTMLElement
            if (el.classList.contains("tool-card")) {
                if (textBuf.trim()) {
                    result.push({ isCard: false, html: textBuf })
                    textBuf = ""
                }
                result.push({ isCard: true, html: el.outerHTML })
                continue
            }
            textBuf += el.outerHTML
        } else {
            textBuf += node.textContent ?? ""
        }
    }
    if (textBuf.trim()) result.push({ isCard: false, html: textBuf })
    return result
}

// A reply is redrawn many times while it streams. Rebuilding it would reload its pictures each time, and a picture has no height until it
// has loaded, so the whole chat would shrink and jump. Parts whose HTML is the same as last time therefore stay exactly as they are.
interface Segment { isCard: boolean; html: string; className: string }
const sourceOf = new WeakMap<Node, string>()
const MEDIA = "img,video,iframe"

function nodeSource(node: Node): string {
    return node instanceof Element ? node.outerHTML : `${node.nodeType}:${node.textContent}`
}

// Copy buttons and code headers are added before the source is compared against, so they never make a part look changed.
function finished(node: Node, source: string): Node {
    const holder = document.createElement("div")
    holder.appendChild(document.importNode(node, true))
    wrapCodeBlocks(holder)
    attachCopyButtons(holder)
    const ready = holder.firstChild!
    sourceOf.set(ready, source)
    return ready
}

// How many items match at the start and at the end, so only the middle needs work.
function commonEnds(before: string[], after: string[]): [number, number] {
    const most = Math.min(before.length, after.length)
    let start = 0, end = 0
    while (start < most && before[start] === after[start]) start++
    while (end < most - start && before[before.length - 1 - end] === after[after.length - 1 - end]) end++
    return [start, end]
}

function patchHtml(host: HTMLElement, html: string) {
    // A template is inert: nothing in it loads until it is really used.
    const template = document.createElement("template")
    template.innerHTML = html
    const before = Array.from(host.childNodes), after = Array.from(template.content.childNodes)
    const sources = after.map(nodeSource)
    const [start, end] = commonEnds(before.map(n => sourceOf.get(n) ?? ""), sources)
    const old = before.slice(start, before.length - end)
    const middle = after.slice(start, after.length - end).map((node, i) => {
        const source = sources[start + i]
        const at = node instanceof Element && (node.matches(MEDIA) || node.querySelector(MEDIA)) ? old.findIndex(o => sourceOf.get(o) === source) : -1
        return at >= 0 ? old.splice(at, 1)[0] : finished(node, source)
    })
    for (const node of old) host.removeChild(node)
    let next: Node | null = start > 0 ? before[start - 1].nextSibling : host.firstChild
    for (const node of middle) {
        if (node === next) next = next.nextSibling
        else host.insertBefore(node, next)
    }
}

function patchSegments(host: HTMLElement, segments: Segment[]) {
    const before = Array.from(host.children) as HTMLElement[]
    const key = (s: Segment) => `${s.isCard}|${s.html}`
    const [start, end] = commonEnds(before.map(n => sourceOf.get(n) ?? ""), segments.map(key))
    const old = before.slice(start, before.length - end)
    const after = end > 0 ? before[before.length - end] : null
    const drawn = segments.slice(start, segments.length - end).map(segment => {
        // The same part, grown or changed: patched inside.
        const same = old[0] && (sourceOf.get(old[0]) ?? "").startsWith(`${segment.isCard}|`)
        const div = same ? old.shift()! : document.createElement("div")
        if (!same) host.insertBefore(div, old[0] ?? after)
        patchHtml(div, segment.html)
        sourceOf.set(div, key(segment))
        return div
    })
    for (const node of old) node.remove()
    const all = [...before.slice(0, start), ...drawn, ...before.slice(before.length - end)]
    all.forEach((div, i) => { if (div.className !== segments[i].className) div.className = segments[i].className })
}

// Whether the bubble holds separate parts or plain HTML. Going from one to the other starts afresh.
const drawnAs = new WeakMap<HTMLElement, "segments" | "html">()
function drawAs(el: HTMLElement, kind: "segments" | "html", className: string) {
    if (drawnAs.get(el) !== kind) el.innerHTML = ""
    drawnAs.set(el, kind)
    if (el.className !== className) el.className = className
}

export function setBubbleMd(el: HTMLElement, content: string, msgIndex = 0, baseClass = "bubble") {
    const html = renderMd(content, msgIndex)
    const parts = splitHtmlSegments(html)
    if (parts.some(s => s.isCard)) {
        drawAs(el, "segments", "blocks-container")
        patchSegments(el, parts.map(s => ({ ...s, className: s.isCard ? "block-seg-tool" : "bubble block-seg" })))
    } else {
        drawAs(el, "html", baseClass)
        patchHtml(el, html)
    }
}

export function setBubbleBlocks(el: HTMLElement, blocks: BlockLike[], baseClass = "bubble") {
    const visible = blocks.filter(b => (b as { isVisible?: boolean }).isVisible !== false)
    const hasCards = visible.some(b => b.type !== "text" && b.type !== "thinking")
    const segments = visible.map(b => ({ isCard: b.type !== "text", html: renderBlockHtml(b) })).filter(s => s.html.trim())
    drawAs(el, "segments", hasCards ? "blocks-container" : baseClass)
    patchSegments(el, segments.map(s => ({ ...s, className: !hasCards ? "block-seg" : s.isCard ? "block-seg-tool" : "bubble block-seg" })))
}
