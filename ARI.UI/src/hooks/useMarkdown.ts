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

// Turns deliver_file markers into a hover-to-download card. Shared by the streaming render
// (preprocessToolCards) and the finished-blocks render (renderBlockHtml text blocks), so the card
// doesn't vanish when a reply finishes and switches from raw content to typed blocks.
function renderFileMarkers(s: string): string {
    return s.replace(FILE_RE, (_, threadKey, rawPath) => {
        const path = decodeMarkerLabel(rawPath)
        const name = path.split("/").pop() || path
        const ext  = (name.includes(".") ? name.split(".").pop()! : "file").toUpperCase().slice(0, 4)
        const href = `/api/v1/threads/${encodeURIComponent(threadKey)}/files/content?path=${encodeURIComponent(path)}`
        // A delivered video plays in the reply, with a link to save it.
        if (/\.(mp4|webm|mov)$/i.test(name))
            return `\n\n<div class="tool-card tool-card--video"><video class="tool-card-video" src="${escHtml(href)}" controls playsinline loop preload="metadata"></video>`
                 + `<a class="tool-card-video-dl" href="${escHtml(href)}" download="${escHtml(name)}">${escHtml(name)}</a></div>\n\n`
        // A delivered picture is shown as one (same card as present_image), still downloadable from the lightbox (#258).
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

// A browser step: a one-line card that opens the pane beside the chat (useBrowserSession listens for data-open-browser).
const GLOBE_SVG = '<svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="9"/><path d="M3 12h18M12 3a14 14 0 0 1 0 18M12 3a14 14 0 0 0 0 18"/></svg>'
// Steps that follow one another become one card ("opened shop.html · read the page · looked at the page"), not a stack of them.
const BROWSER_RUN_RE = /(?:<!--ari-browser:[^>]+?-->\s*)+/g
function renderBrowserMarkers(s: string): string {
    return s.replace(BROWSER_RUN_RE, run => {
        const steps = [...run.matchAll(BROWSER_RE)].map(m => decodeMarkerLabel(m[1]).trim()).filter(Boolean)
        const text = escHtml(steps.join(" · "))
        return `\n\n<div class="browser-card" role="button" tabindex="0" data-open-browser title="${text}"><span class="bc-ico" aria-hidden="true">${GLOBE_SVG}</span>`
            + `<span class="bc-text"><b>Browser</b>${text}</span><span class="bc-go">Open ›</span></div>\n\n`
    })
}

// A visual Ari drew (show_visual): a card in the message; the page itself opens in a window beside the chat (see EditWindows).
// An edit window's data rides in the text as a marker; the window is drawn beside the chat, so the text shows nothing.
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
        const src = `/api/v1/threads/${encodeURIComponent(threadKey)}/files/content?path=${encodeURIComponent(filename)}`
        return `\n\n<div class="tool-card tool-card--image" data-image-src="${escHtml(src)}" data-image-name="${escHtml(filename)}">`
             + `<img class="tool-card-image-thumb" src="${escHtml(src)}" alt="${escHtml(filename)}" />`
             + `<span>${escHtml(filename)}</span>`
             + `</div>\n\n`
    })
}

// Global lightbox — one shared overlay, opened by clicking any .tool-card--image.
// Attached once on first use.
let _lightboxSetup = false
export function ensureImageLightbox() {
    if (_lightboxSetup) return
    _lightboxSetup = true
    const overlay = document.createElement("div")
    overlay.id = "ari-lightbox"
    overlay.style.cssText = "display:none;position:fixed;inset:0;background:var(--col-markdown-viewer-line-56-background);z-index:9999;cursor:zoom-out;align-items:center;justify-content:center;"
    const img = document.createElement("img")
    img.style.cssText = "max-width:90vw;max-height:90vh;border-radius:6px;box-shadow:0 8px 40px var(--col-markdown-viewer-line-58-shadow);"
    overlay.appendChild(img)
    overlay.addEventListener("click", () => { overlay.style.display = "none" })
    document.body.appendChild(overlay)

    document.addEventListener("click", e => {
        const card = (e.target as Element).closest(".tool-card--image")
        if (!card) return
        const src = (card as HTMLElement).dataset.imageSrc
        if (!src) return
        img.src = src
        overlay.style.display = "flex"
    })
}

// Reverses the marker-grammar escaping applied server-side (RunCommandMarker & friends), which neutralise
// the delimiter chars ':' '>' '|' '--' so they don't break the <!--ari-tool-…--> grammar. Without this a
// reloaded command chip shows "git diff &#45;&#45;stat" / "grep ¦ sed" instead of "git diff --stat".
function decodeMarkerLabel(s: string): string {
    return s
        .replace(/&#45;&#45;/g, "--")
        .replace(/∶/g, ":")
        .replace(/¦/g, "|")
        .replace(/&gt;/g, ">")
}

// Decodes a base64 diff patch (server encodes it so it survives the marker/JSON transport). Returns "" on
// bad input so callers fall back to the "too large" placeholder rather than rendering garbage.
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

// Strips leftover <tool_call>/<function=...>/<parameter=...> XML that the fallback
// parser leaves behind when it can only partially consume a text-format tool call.
const TOOL_CALL_XML_RE = /<tool_call>[\s\S]*?<\/tool_call>|<tool_call>[\s\S]*$|<\/function[^>]*>|<function=[^>]*>[\s\S]*?<\/function[^>]*>|<function=[^>]*>[\s\S]*$|<parameter=[^>]*>[\s\S]*?<\/parameter>|<\/parameter>/g

function preprocessToolCards(content: string, msgIndex = 0): string {
    content = content.replace(TOOL_CALL_XML_RE, "")

    // Isolate raw tool-use div cards as their own block (blank line before/after). Otherwise a card sitting
    // directly against prose (e.g. "...`File.cs`.<div class=\"tool-use\">…") makes `marked` treat the whole
    // prose line as a raw HTML block and skip inline markdown — so `code` shows literal backticks (issue #69).
    content = content.replace(/[ \t]*\n?[ \t]*(<div class="tool-use">[\s\S]*?<\/div>)[ \t]*\n?[ \t]*/g, "\n\n$1\n\n")

    // Step 1: collect diff data from enriched end markers as an ordered queue.
    // Using a queue (not a map) so multiple edits to the same file each get their own data,
    // matched in order with start markers.
    const diffQueue: Array<{ key: string; added: number; removed: number; patch: string }> = []
    let normalized = content.replace(TOOL_END_RE, (full, name, rawLabel) => {
        const parsed = parseDiffLabel(rawLabel)
        if (!parsed) return full
        diffQueue.push({ key: `${name}:${parsed.fileLabel}`, added: parsed.added, removed: parsed.removed, patch: parsed.patch })
        return `<!--ari-tool-end:${name}:${parsed.fileLabel}-->`
    })

    // Step 2: count done/error signals per key (multiset) so multiple calls to the same file each match.
    const doneCount  = new Map<string, number>()
    const errorCount = new Map<string, number>()
    const BATCH_END = "<!--ari-batch-end-->"
    const ERROR_RE_G = new RegExp(TOOL_ERROR_RE.source, "g")
    for (const m of normalized.matchAll(ERROR_RE_G)) {
        const k = `${m[1]}:${m[2]}`
        errorCount.set(k, (errorCount.get(k) ?? 0) + 1)
    }
    // A tool card finalizes (→ "done") as soon as its batch completes — i.e. its end marker is followed
    // by a batch-end marker. We deliberately do NOT also require content after the batch-end: that made a
    // card linger on "Editing…" until the model resumed talking (very visible with long edits) and left the
    // last card stuck forever when a turn ended right after an edit.
    const END_RE_G = new RegExp(TOOL_END_RE.source, "g")
    for (const m of normalized.matchAll(END_RE_G)) {
        const after = m.index! + m[0].length
        if (normalized.indexOf(BATCH_END, after) < 0) continue
        const k = `${m[1]}:${m[2]}`
        doneCount.set(k, (doneCount.get(k) ?? 0) + 1)
    }

    // Occurrence counter so multiple edits to the same file get unique badge IDs.
    const occurrence = new Map<string, number>()

    let out = normalized.split(BATCH_END).join("")
    out = out.replace(TOOL_END_RE, "")
    // Self-contained done markers (one marker = one finished card; no start/end pairing needed).
    out = out.replace(TOOL_DONE_RE, (_, name, rawLabel) => {
        const web = webCardFromMarker(name, rawLabel, true)
        if (web) return web
        const held = heldCardFromMarker(name, rawLabel, "done")
        if (held) return held
        const verbs = TOOL_VERBS[name] ?? { active: name, done: name }
        const label = decodeMarkerLabel(rawLabel)
        return `\n\n<div class="tool-card tool-card--done"><span>${verbs.done} ${escHtml(label)}</span></div>\n\n`
    })
    // Plan proposed: a subtle chip in the transcript; the Accept/Amend actions live in the composer.
    out = out.split("<!--ari-plan-proposed-->").join(
        `\n\n<div class="tool-card tool-card--plan"><span>Ari proposed a plan</span></div>\n\n`)

    // Persona edit: only the typed-block path can render the diff and its buttons (the marker carries just
    // an id). In the raw-string path — history export, any client rendering content rather than blocks —
    // leave a plain chip rather than a stray HTML comment.
    out = out.replace(/<!--ari-persona-edit:[^>]*?-->/g,
        `\n\n<div class="tool-card tool-card--plan"><span>Ari proposed a persona change</span></div>\n\n`)

    // Delivered file: a download card ARI emitted with deliver_file. Also applied in the finished-blocks
    // path (renderBlockHtml) so the card survives after streaming — the marker rides in a text block there.
    out = renderFileMarkers(out)
    out = renderBrowserMarkers(renderVisualMarkers(renderImageMarkers(hideEditMarkers(out))))

    // Mode switch (replan): a light-blue info card, NOT an error.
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
        // Web cards need no start/done reconciliation: the server replaces the start marker with the done
        // marker in place, so only one of the two is ever present. A start marker means still running.
        if (name === "search_web" || name === "fetch_page")
            return webCardFromMarker(name, label, false)!
        const verbs = TOOL_VERBS[name] ?? { active: name, done: name }
        const key   = `${name}:${cleanFile}`
        const occ   = occurrence.get(key) ?? 0
        occurrence.set(key, occ + 1)
        const badgeKey = `${key}:${msgIndex}:${occ}`
        // If there's a matching error, suppress the start card — the error card renders at the error position.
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
            // Dequeue the first diff entry matching this key (preserves order for same-file edits).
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
                // Has diff stats but no patch — too large to encode. Still expandable.
                return `\n\n<details class="tool-card tool-card--done tool-card--diff"><summary><span>${verbs.done} ${escHtml(cleanFile)}</span>${badges}</summary><div class="tool-card-diff tool-card-diff--too-large">Diff is too large to display</div></details>\n\n`
            }
            return `\n\n<div class="tool-card tool-card--done"><span>${verbs.done} ${escHtml(cleanFile)}</span></div>\n\n`
        }
        // Parse optional counts from start marker label (e.g. "File.cs|+12|-5")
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

// Present/past verb pairs for the non-diff cards (extends TOOL_VERBS with the orchestration cards).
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

// State enum: 0=streaming, 1=complete, 2=error, 3=cancelled.
type BlockLike = {
    type: string; state?: number
    text?: string; fileName?: string; path?: string; pattern?: string; command?: string
    task?: string; project?: string; added?: number; removed?: number; patch?: string
    label?: string; blocks?: BlockLike[]
    proposalId?: string; reason?: string; oldText?: string; newText?: string; status?: string
    query?: string; results?: number; enginesDown?: number; nothingRelevant?: boolean
    url?: string; title?: string
    name?: string; wait?: boolean; replied?: boolean; count?: number; partial?: boolean; report?: string
}

function hostOf(url: string): string {
    try { return new URL(url).hostname.replace(/^www\./, "") } catch { return "" }
}

// Both render paths build these: the typed-block path once a response is parsed into blocks, and the
// raw-marker path used while a reply is still streaming. Keeping one builder per card means a streaming
// card and a finished card cannot drift apart.
const SEARCH_ICON =
    `<svg class="tool-card-icon" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" ` +
    `stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><circle cx="11" cy="11" r="8"/>` +
    `<path d="m21 21-4.35-4.35"/></svg>`

// The link as you would read it aloud: no scheme, no www, no trailing slash, cut to fit one line.
function trimLink(url: string, max = 46): string {
    const s = url.replace(/^https?:\/\//i, "").replace(/^www\./i, "").replace(/\/+$/, "")
    return s.length > max ? `${s.slice(0, max - 1)}…` : s
}

export function webSearchCardHtml(query: string, done: boolean, down: number, none: boolean, err = false): string {
    const q    = escHtml(query)
    const dots = `<div class="typing-dots"><b></b><b></b><b></b></div>`
    if (err)   return `\n\n<div class="tool-card tool-card--error tool-card--web">${SEARCH_ICON}<span>Search failed ${q}</span></div>\n\n`
    if (!done) return `\n\n<div class="tool-card tool-card--active tool-card--web">${SEARCH_ICON}<span>Searching ${q}</span>${dots}</div>\n\n`
    // The two exceptional outcomes still say so — a search that found nothing and a rate limited one are
    // the whole reason the gate exists, and silently showing "Searched X" would hide both.
    if (none)  return `\n\n<div class="tool-card tool-card--done tool-card--web tool-card--empty">${SEARCH_ICON}<span>Searched ${q} · nothing relevant</span></div>\n\n`
    const cls  = down > 0 ? "tool-card--done tool-card--web tool-card--degraded" : "tool-card--done tool-card--web"
    const tail = down > 0 ? ` · ${down} engine${down === 1 ? "" : "s"} rate limited` : ""
    return `\n\n<div class="tool-card ${cls}">${SEARCH_ICON}<span>Searched ${q}${tail}</span></div>\n\n`
}

export function browsingCardHtml(url: string, _title: string, done: boolean, err = false): string {
    const host = hostOf(url)
    // The site's own favicon, matching the Sources block — no third-party favicon service is called.
    const icon = host.length > 0
        // Removed rather than hidden on failure: a hidden image still occupies its box, leaving a hole
        // where the icon would be and knocking the label out of line with the cards around it.
        ? `<img class="tool-card-favicon" src="https://${escHtml(host)}/favicon.ico" alt="" onerror="this.remove()" />`
        : ""
    const link = escHtml(trimLink(url))
    const dots = `<div class="typing-dots"><b></b><b></b><b></b></div>`
    if (err)   return `\n\n<div class="tool-card tool-card--error tool-card--web"><span>Couldn't read</span>${icon}<span>${link}</span></div>\n\n`
    if (!done) return `\n\n<div class="tool-card tool-card--active tool-card--web"><span>Reading</span>${icon}<span>${link}</span>${dots}</div>\n\n`
    return `\n\n<div class="tool-card tool-card--done tool-card--web"><span>Read</span>${icon}<span>${link}</span></div>\n\n`
}

// Labels carry their extras pipe-encoded: "query|n=7|down=3|none" and "url|t=Title".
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


// The cards for tools that hold a reply open (wait_for_agent, discord_dm_user with a wait) read as sentences
// rather than "verb label", so both render paths build them here. A finished agent card opens to show the
// agents' reports.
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

// A proposed persona change: the reason, the before/after, and — while it is still pending — the two
// buttons that are the only thing standing between the proposal and her actual persona file.
// Word-level LCS diff — returns spans with only the changed tokens highlighted.
function wordDiffHtml(oldLine: string, newLine: string): { del: string; add: string } {
    // Tokenise by word boundaries so punctuation and spaces are their own tokens.
    const tokenise = (s: string) => s.match(/\S+|\s+/g) ?? []
    const a = tokenise(oldLine)
    const b = tokenise(newLine)

    // Classic LCS via DP — O(mn) but persona lines are short.
    const m = a.length, n = b.length
    const dp: number[][] = Array.from({ length: m + 1 }, () => new Array(n + 1).fill(0))
    for (let i = m - 1; i >= 0; i--)
        for (let j = n - 1; j >= 0; j--)
            dp[i][j] = a[i] === b[j] ? 1 + dp[i+1][j+1] : Math.max(dp[i+1][j], dp[i][j+1])

    // Walk the LCS table to build diff ops.
    type Op = { kind: "same" | "del" | "add"; tok: string }
    const ops: Op[] = []
    let i = 0, j = 0
    while (i < m || j < n) {
        if (i < m && j < n && a[i] === b[j])     { ops.push({ kind: "same", tok: a[i] }); i++; j++ }
        else if (j < n && (i >= m || dp[i][j+1] >= dp[i+1][j])) { ops.push({ kind: "add", tok: b[j] }); j++ }
        else                                       { ops.push({ kind: "del", tok: a[i] }); i++ }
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

    // Pair up lines where both sides have content for word-level diff; fall back to full-line otherwise.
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

// Renders ONE typed ContentBlock to HTML. Text blocks become markdown; cards become their tool-card markup
// straight from typed fields (no marker pairing) so each block is a self-contained DOM segment.
export function renderBlockHtml(block: BlockLike): string {
    const done = (block.state ?? 0) === 1
    const err  = (block.state ?? 0) === 2

    if (block.type === "text")     return marked.parse(renderBrowserMarkers(renderVisualMarkers(renderImageMarkers(renderFileMarkers(hideEditMarkers(block.text ?? ""))))), { async: false }) as string
    if (block.type === "thinking") return ""   // reasoning is shown via the thought-block, not inline

    // Plan proposed: a subtle non-interactive chip in the transcript — the Accept/Amend actions live in the
    // composer, so there is only ever ONE action surface.
    if (block.type === "plan")
        return `\n\n<div class="tool-card tool-card--plan"><span>Ari proposed a plan</span></div>\n\n`
    if (block.type === "mode")
        return `\n\n<div class="tool-card tool-card--mode"><span>${escHtml(block.text ?? "")}</span></div>\n\n`

    // Persona edit: the one card that carries its own decision, because it is a decision about this reply
    // and belongs beside it — not in the composer, where it would read as a reply to the next message.
    if (block.type === "personaEdit") return personaEditHtml(block)

    // Subthread anchor: a child thread rendered inline. Default-expanded and, when open, styled to look like
    // the blocks simply belong to the parent (no bubble chrome) — collapsing hides them behind the label.
    if (block.type === "subthread") {
        const inner = (block.blocks ?? []).map(renderBlockHtml).filter(h => h.trim().length > 0)
            .map(h => `<div class="block-seg">${h}</div>`).join("")
        return `<details class="subthread" open><summary class="subthread-head">${escHtml(block.label ?? "")}</summary><div class="subthread-body">${inner}</div></details>`
    }

    // Web cards: same builders as the streaming marker path above, so a card cannot change shape the
    // moment a reply finishes and its blocks arrive.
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

// Wraps every bare <pre> in a .code-block div so the code-block background/header CSS applies. Shared by
// the streaming render and the finished-blocks render — without it a code block loses its background the
// moment streaming ends and the typed-blocks path takes over.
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
                setTimeout(() => { btn.innerHTML = COPY_ICON; btn.classList.remove("copied") }, 2000)
            })
        })

        header.appendChild(langSpan)
        header.appendChild(btn)
        wrapper.insertBefore(header, pre)
    })
}

// Splits already-rendered HTML into alternating text/card segments by examining top-level DOM children.
// Tool-card elements (div or details with class "tool-card") become card segments; everything else is
// accumulated into text segments. Used to give each card its own separate row outside the text bubble.
function splitHtmlSegments(html: string): Array<{ isCard: boolean; html: string }> {
    const tmp = document.createElement("div")
    tmp.innerHTML = html
    const result: Array<{ isCard: boolean; html: string }> = []
    let textBuf = ""
    for (const node of Array.from(tmp.childNodes)) {
        if (node.nodeType === Node.ELEMENT_NODE) {
            const el = node as HTMLElement
            if (el.classList.contains("tool-card")) {
                if (textBuf.trim()) { result.push({ isCard: false, html: textBuf }); textBuf = "" }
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

function applySegments(el: HTMLElement, segs: Array<{ isCard: boolean; html: string }>) {
    el.className = "blocks-container"
    el.innerHTML = ""
    for (const seg of segs) {
        const div = document.createElement("div")
        div.className = seg.isCard ? "block-seg-tool" : "bubble block-seg"
        div.innerHTML = seg.html
        el.appendChild(div)
    }
}

export function setBubbleMd(el: HTMLElement, content: string, msgIndex = 0, baseClass = "bubble") {
    const html = renderMd(content, msgIndex)
    const segs = splitHtmlSegments(html)
    if (segs.some(s => s.isCard)) {
        applySegments(el, segs)
    } else {
        el.className = baseClass
        el.innerHTML = html
    }
    attachCopyButtons(el)
}

// Renders a Response's typed block list — tool cards get their own row outside the text bubble so the
// thread reads like a timeline: card → card → text, not one blob with everything inside one bubble.
export function setBubbleBlocks(el: HTMLElement, blocks: BlockLike[], baseClass = "bubble") {
    const visible = blocks.filter(b => (b as { isVisible?: boolean }).isVisible !== false)
    const hasCards = visible.some(b => b.type !== "text" && b.type !== "thinking")

    el.innerHTML = ""
    if (!hasCards) {
        el.className = baseClass
        for (const b of visible) {
            const html = renderBlockHtml(b)
            if (!html.trim()) continue
            const seg = document.createElement("div")
            seg.className = "block-seg"
            seg.innerHTML = html
            el.appendChild(seg)
        }
        wrapCodeBlocks(el)
        attachCopyButtons(el)
        return
    }

    el.className = "blocks-container"
    for (const b of visible) {
        const html = renderBlockHtml(b)
        if (!html.trim()) continue
        const div = document.createElement("div")
        div.className = (b.type === "text") ? "bubble block-seg" : "block-seg-tool"
        div.innerHTML = html
        el.appendChild(div)
    }
    wrapCodeBlocks(el)
    attachCopyButtons(el)
}
