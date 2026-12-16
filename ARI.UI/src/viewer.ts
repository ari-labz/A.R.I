// One full-screen viewer for every picture: Ari's picture cards, pictures in your own messages and the thread panel's
// thumbnails all open here. ← and → step through the chat's pictures in order; zoom with the wheel, a pinch, a double
// click or the buttons, and drag to move around when zoomed in.

interface Item { src: string; name: string; video: boolean; from: Element | null }

const MAX_ZOOM = 6
const SWIPE = 60

const ICON: Record<string, string> = {
    back:  '<path d="M15 18l-6-6 6-6"/>',
    next:  '<path d="M9 18l6-6-6-6"/>',
    down:  '<path d="M12 4v11m0 0l-4-4m4 4l4-4M5 20h14"/>',
    plus:  '<path d="M12 5v14M5 12h14"/>',
    minus: '<path d="M5 12h14"/>',
    fit:   '<path d="M4 9V4h5M20 9V4h-5M4 15v5h5M20 15v5h-5"/>',
    chat:  '<path d="M5 5h14v10H9l-4 4z"/>',
}
const svg = (n: string) => `<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">${ICON[n]}</svg>`

// A picture's own address, not the local blob public/e2ee.js shows it from once loaded.
function addressOf(img: HTMLImageElement): string {
    return img.getAttribute("data-ari-src") ?? (img as HTMLImageElement & { __ariHref?: string }).__ariHref ?? img.src
}

// Every picture in the chat, top to bottom.
function chatPictures(): Item[] {
    return [...document.querySelectorAll(".tool-card--image, img.msg-image")].map(el => el instanceof HTMLImageElement
        ? { src: addressOf(el), name: el.alt || "picture", video: false, from: el }
        : { src: (el as HTMLElement).dataset.imageSrc ?? "", name: (el as HTMLElement).dataset.imageName ?? "picture", video: false, from: el })
        .filter(i => i.src)
}

function fileName(src: string) {
    const url = new URL(src, location.href)
    return (url.searchParams.get("path") ?? decodeURIComponent(url.pathname)).split("/").pop() ?? ""
}
// The thread panel and the chat reach the same file by different addresses, so a matching file name counts too.
const same = (a: string, b: string) => new URL(a, location.href).href === new URL(b, location.href).href || fileName(a) === fileName(b)

let root: HTMLElement | null = null
let items: Item[] = []
let at = 0
let zoom = 1, fit = 1, x = 0, y = 0, w = 1, h = 1
let returnFocus: HTMLElement | null = null

function el<T extends HTMLElement>(sel: string) { return root!.querySelector(sel) as T }

function build() {
    root = document.createElement("div")
    root.id = "ari-viewer"
    root.setAttribute("role", "dialog")
    root.setAttribute("aria-modal", "true")
    root.innerHTML = `
      <div class="av-bar">
        <button class="av-btn" data-act="close" aria-label="Back to the chat">${svg("back")}<span>Back</span></button>
        <div class="av-title"><b></b><small></small></div>
        <button class="av-btn" data-act="find" title="Show in chat" aria-label="Show in chat">${svg("chat")}</button>
        <a class="av-btn" data-act="save" title="Download" aria-label="Download">${svg("down")}<span>Download</span></a>
      </div>
      <div class="av-stage"></div>
      <button class="av-nav av-prev" data-act="prev" aria-label="Previous picture">${svg("back")}</button>
      <button class="av-nav av-next" data-act="next" aria-label="Next picture">${svg("next")}</button>
      <div class="av-zoom">
        <button class="av-btn" data-act="out" aria-label="Zoom out">${svg("minus")}</button><span class="av-pct">Fit</span>
        <button class="av-btn" data-act="in" aria-label="Zoom in">${svg("plus")}</button>
        <button class="av-btn" data-act="fit" aria-label="Fit to screen">${svg("fit")}</button>
      </div>
      <div class="av-strip"></div>`
    document.body.appendChild(root)

    root.addEventListener("click", e => {
        const act = (e.target as Element).closest("[data-act]") as HTMLElement | null
        const thumb = (e.target as Element).closest(".av-strip button") as HTMLElement | null
        if (thumb) show(Number(thumb.dataset.i))
        switch (act?.dataset.act) {
            case "close": close(); break
            case "prev": show(at - 1); break
            case "next": show(at + 1); break
            case "in": zoomBy(1.5); break
            case "out": zoomBy(1 / 1.5); break
            case "fit": zoom = fit; place(); break
            case "find": {
                const from = items[at].from
                close()
                from?.scrollIntoView({ block: "center", behavior: "smooth" })
            }
        }
    })
    new ResizeObserver(() => { if (root?.classList.contains("open")) measure(zoom <= fit + 1e-6) }).observe(el(".av-stage"))
    gestures(el(".av-stage"))
}

function show(i: number) {
    const n = items.length
    at = (i % n + n) % n
    const it = items[at]
    const stage = el(".av-stage")
    stage.innerHTML = ""
    const media = document.createElement(it.video ? "video" : "img") as HTMLImageElement | HTMLVideoElement
    // public/e2ee.js loads a picture from data-ari-src (sealed, kept encrypted between visits); videos keep their address.
    if (media instanceof HTMLVideoElement || /^(blob|data):/.test(it.src))
        media.src = it.src
    else
        media.setAttribute("data-ari-src", it.src)
    if (media instanceof HTMLVideoElement) {
        Object.assign(media, { controls: true, autoplay: true, loop: true, playsInline: true })
        media.className = "av-video"
    } else {
        media.alt = it.name
        media.draggable = false
        media.onload = () => { w = media.naturalWidth || 1; h = media.naturalHeight || 1; measure(true) }
    }
    stage.appendChild(media)
    el(".av-title b").textContent = it.name
    el(".av-title small").textContent = n > 1 ? `${at + 1} of ${n}` : ""
    const save = el<HTMLAnchorElement>("[data-act=save]")
    save.href = it.src
    save.download = it.name
    for (const s of [".av-prev", ".av-next"]) el(s).hidden = n < 2
    el("[data-act=find]").hidden = !it.from?.isConnected
    el(".av-zoom").hidden = it.video
    const strip = el(".av-strip")
    strip.hidden = n < 2
    strip.querySelectorAll("button").forEach((b, j) => b.classList.toggle("on", j === at))
    strip.querySelector(".on")?.scrollIntoView({ inline: "center", block: "nearest" })
}

function open(list: Item[], i: number) {
    if (!root) build()
    returnFocus = document.activeElement as HTMLElement | null
    items = list
    el(".av-strip").innerHTML = list.map((it, j) => `<button data-i="${j}" aria-label="Picture ${j + 1}"><img data-ari-src="${encodeURI(decodeURI(it.src)).replace(/"/g, "%22")}" alt=""></button>`).join("")
    root!.classList.add("open")
    document.documentElement.classList.add("av-open")
    show(i)
    el<HTMLButtonElement>("[data-act=close]").focus({ preventScroll: true })
}

function close() {
    if (!root) return
    root.classList.remove("open")
    document.documentElement.classList.remove("av-open")
    el(".av-stage").innerHTML = ""
    returnFocus?.focus?.({ preventScroll: true })
}

function measure(reset: boolean) {
    const r = el(".av-stage").getBoundingClientRect()
    fit = Math.min(1, (r.width - 24) / w, (r.height - 24) / h)
    if (reset || zoom < fit) zoom = fit
    place(true)
}

function place(center = false) {
    const img = el(".av-stage").querySelector("img")
    if (!img) return
    const r = el(".av-stage").getBoundingClientRect()
    const pw = w * zoom, ph = h * zoom
    if (center) { x = (r.width - pw) / 2; y = (r.height - ph) / 2 }
    x = pw <= r.width ? (r.width - pw) / 2 : Math.min(0, Math.max(r.width - pw, x))
    y = ph <= r.height ? (r.height - ph) / 2 : Math.min(0, Math.max(r.height - ph, y))
    img.style.width = `${w}px`
    img.style.transform = `translate(${x}px, ${y}px) scale(${zoom})`
    el(".av-pct").textContent = zoom <= fit + 1e-6 ? "Fit" : `${Math.round(zoom * 100)}%`
    el(".av-stage").classList.toggle("zoomed", zoom > fit + 1e-6)
}

function zoomBy(f: number, cx?: number, cy?: number) {
    const r = el(".av-stage").getBoundingClientRect()
    cx ??= r.width / 2
    cy ??= r.height / 2
    const z = Math.min(MAX_ZOOM, Math.max(fit, zoom * f))
    x = cx - (cx - x) * z / zoom
    y = cy - (cy - y) * z / zoom
    zoom = z
    place()
}

function gestures(stage: HTMLElement) {
    const down = new Map<number, PointerEvent>()
    let pinch = 0, moved = 0, startX = 0, startAt = 0, lastTap = 0
    stage.addEventListener("wheel", e => {
        e.preventDefault()
        const r = stage.getBoundingClientRect()
        zoomBy(Math.exp(-e.deltaY * 0.0018), e.clientX - r.left, e.clientY - r.top)
    }, { passive: false })
    stage.addEventListener("pointerdown", e => {
        if ((e.target as Element).closest("video")) return
        stage.setPointerCapture(e.pointerId)
        down.set(e.pointerId, e)
        moved = 0; startX = e.clientX; startAt = Date.now()
    })
    stage.addEventListener("pointermove", e => {
        const last = down.get(e.pointerId)
        if (!last) return
        down.set(e.pointerId, e)
        const r = stage.getBoundingClientRect()
        if (down.size === 2) {
            const [a, b] = [...down.values()]
            const d = Math.hypot(a.clientX - b.clientX, a.clientY - b.clientY)
            if (pinch) zoomBy(d / pinch, (a.clientX + b.clientX) / 2 - r.left, (a.clientY + b.clientY) / 2 - r.top)
            pinch = d; moved = 99
            return
        }
        const dx = e.clientX - last.clientX, dy = e.clientY - last.clientY
        moved += Math.abs(dx) + Math.abs(dy)
        if (zoom > fit + 1e-6) { x += dx; y += dy; place() }
    })
    const up = (e: PointerEvent) => {
        if (!down.delete(e.pointerId)) return
        pinch = 0
        const dx = e.clientX - startX
        // A quick sideways swipe on an unzoomed picture moves to the next one.
        if (zoom <= fit + 1e-6 && Math.abs(dx) > SWIPE && Date.now() - startAt < 600) { show(at + (dx < 0 ? 1 : -1)); return }
        if (moved > 6) return
        const now = Date.now()
        if (now - lastTap < 300) {
            const r = stage.getBoundingClientRect()
            if (zoom > fit + 1e-6) { zoom = fit; place(true) } else zoomBy(2.5, e.clientX - r.left, e.clientY - r.top)
            lastTap = 0
        } else lastTap = now
    }
    stage.addEventListener("pointerup", up)
    stage.addEventListener("pointercancel", up)
}

let ready = false
export function ensureViewer() {
    if (ready) return
    ready = true
    document.addEventListener("keydown", e => {
        if (!root?.classList.contains("open")) return
        const keys: Record<string, () => void> = {
            Escape: close, ArrowLeft: () => show(at - 1), ArrowRight: () => show(at + 1),
            "+": () => zoomBy(1.5), "=": () => zoomBy(1.5), "-": () => zoomBy(1 / 1.5), "0": () => { zoom = fit; place() },
        }
        if (keys[e.key]) { e.preventDefault(); keys[e.key]() }
    })
    document.addEventListener("click", e => {
        const t = e.target as Element
        if (root?.contains(t)) return
        const video = t.closest(".tool-card-video-open") as HTMLElement | null
        if (video?.dataset.videoSrc) {
            open([{ src: video.dataset.videoSrc, name: video.dataset.videoName ?? "video", video: true, from: video }], 0)
            return
        }
        const card = t.closest(".tool-card--image, img.msg-image, .attachment-thumb-wrap") as HTMLElement | null
        if (!card) return
        const img = card instanceof HTMLImageElement ? card : card.querySelector("img")
        const src = card.dataset.imageSrc ?? (img ? addressOf(img) : undefined)
        if (!src) return
        const list = chatPictures()
        let i = list.findIndex(it => same(it.src, src))
        // A file in the thread panel that isn't shown in the chat joins the end of the list.
        if (i < 0) {
            list.push({ src, name: card.title || card.querySelector("img")?.alt || "picture", video: false, from: null })
            i = list.length - 1
        }
        open(list, i)
    })
}
