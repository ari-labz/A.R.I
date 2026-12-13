import { createRoot } from "react-dom/client"
import { flushSync } from "react-dom"
import Messages from "../../ARI.UI/src/components/Messages"

// Pictures arrive a moment after they are put on the page, as they do when e2ee.js has to fetch and decrypt them first.
const canvas = document.createElement("canvas")
canvas.width = canvas.height = 320
canvas.getContext("2d")!.fillRect(0, 0, 320, 320)
const PICTURE = canvas.toDataURL("image/png")
let loads = 0
const seen = new WeakSet<HTMLImageElement>()
const load = (img: HTMLImageElement) => {
    if (seen.has(img) || !img.getAttribute("src")?.startsWith("/api/")) return
    seen.add(img)
    loads++
    setTimeout(() => img.setAttribute("src", PICTURE), 40)
}
new MutationObserver(records => records.forEach(r => r.addedNodes.forEach(n => {
    if (n instanceof HTMLImageElement) load(n)
    else if (n instanceof Element) n.querySelectorAll("img").forEach(load)
}))).observe(document, { subtree: true, childList: true })
window.fetch = async () => new Response("[]", { status: 200, headers: { "Content-Type": "application/json" } })

const wait = (ms: number) => new Promise(r => setTimeout(r, ms))
// Just after the browser has drawn a frame, so only what the reader really sees is measured.
const shown = () => new Promise(r => requestAnimationFrame(() => setTimeout(r)))
const words = (n: number) => Array(n).fill("Some ordinary words that fill a line or two of the reply, so that it has some height.").join("\n\n")
const picture = (name: string) => `<!--ari-image:t1:${name}.png-->`
const CODE = "```js\nconst a = 1\n```"

const host = document.getElementById("main")!
host.style.cssText = "display:block;height:600px"
let root = createRoot(host)
let list: HTMLElement

// New objects every time, as they are when they come from the server.
const reply = (text: string, at: number, streaming = false, extra: object[] = []) => ({
    type: "ariResponse", timestamp: `2026-01-01T10:00:0${at}Z`, content: text, isStreaming: streaming, blocks: [...extra, { type: "text", text }],
})
const draw = (items: object[], processing = false) => {
    flushSync(() => root.render(<Messages items={items as never} isRemembering={false} activeThread="t1" processing={processing} />))
    list = document.getElementById("messages")!
    list.style.cssText = "height:600px;max-height:600px;transition:none"
}
const restart = () => { root.unmount(); root = createRoot(host) }
const scrollUp = async (by: number) => { list.scrollTop = list.scrollHeight - list.clientHeight - by; await wait(120) }

// The line at the top of the reader's screen. What matters is where it is, not the scroll number.
const reading = () => {
    const edge = list.getBoundingClientRect().top
    const line = [...list.querySelectorAll("p")].find(p => p.getBoundingClientRect().top >= edge)!
    return { line, top: line.getBoundingClientRect().top }
}

async function check(name: string, run: () => Promise<[boolean, string]>) {
    restart()
    const [ok, detail] = await run()
    return { name, ok, detail }
}

async function stays(before: object[], steps: object[][], up: number): Promise<[boolean, string]> {
    draw(before, true)
    await wait(400)
    await scrollUp(up)
    const { line, top } = reading()
    let furthest = 0
    for (const items of steps) {
        draw(items, true)
        for (let frame = 0; frame < 5; frame++) {
            await shown()
            furthest = Math.max(furthest, line.isConnected ? Math.abs(line.getBoundingClientRect().top - top) : 9999)
        }
    }
    await wait(300)
    furthest = Math.max(furthest, Math.abs(line.getBoundingClientRect().top - top))
    return [furthest <= 2, `moved ${Math.round(furthest)}px at most`]
}

const typing = (text: string) => Array.from({ length: 15 }, (_, i) => [reply(words(14), 1), reply(`${text}\n\n${"word ".repeat(i + 2)}`, 2, true)])

;(window as unknown as { runTests: () => Promise<object[]> }).runTests = async () => [
    await check("stays put while a reply with pictures is typed", () => {
        const text = `${picture("a")}\n\n${picture("b")}\n\n${words(12)}`
        return stays([reply(words(14), 1), reply(text, 2, true)], typing(text), 300)
    }),
    await check("stays put when older pictures are redrawn", () => {
        const old = `${words(3)}\n\n${picture("a")}\n\n${words(12)}`
        return stays([reply(old, 1), reply(words(6), 2, true)], Array.from({ length: 10 }, (_, i) => [reply(old, 1), reply(`${words(6)}\n\n${"word ".repeat(i)}`, 2, true)]), 500)
    }),
    await check("stays put when a picture appears higher up", () => {
        const after = `${picture("new")}\n\n${words(30)}`
        return stays([reply(words(14), 1), reply(words(30), 2)], [[reply(words(14), 1), reply(after, 2)]], 120)
    }),
    await check("stays put when a tool card is added higher up", () => {
        const text = `${picture("a")}\n\n${words(12)}`
        const card = (state: number) => [{ type: "reading", path: "notes.md", state }]
        return stays([reply(words(8), 1), reply(text, 2, true)], [[reply(words(8), 1), reply(text, 2, true, card(0))], [reply(words(8), 1), reply(text, 2, true, card(1))]], 150)
    }),
    await check("follows the reply at the bottom, pictures included", async () => {
        draw([reply(words(14), 1)])
        await wait(200)
        for (let i = 0; i < 8; i++) { draw([reply(words(14), 1), reply(`${words(i)}\n\n${i > 4 ? picture("late") : ""}`, 2, true)], true); await wait(60) }
        await wait(300)
        const gap = list.scrollHeight - list.clientHeight - list.scrollTop
        return [gap <= 2, `${Math.round(gap)}px from the bottom`]
    }),
    await check("a picture loads once, however often its reply is redrawn", async () => {
        loads = 0
        const text = `${words(2)}\n\n${picture("a")}`
        for (let i = 0; i < 10; i++) { draw([reply(`${text}\n\n${"word ".repeat(i + 1)}`, 1, true)], true); await wait(30) }
        return [loads === 1, `loaded ${loads} time(s)`]
    }),
    await check("what is drawn bit by bit matches what is drawn at once", async () => {
        const full = `${words(1)}\n\n${CODE}\n\n- one\n- two\n\n${picture("a")}\n\n| a | b |\n|---|---|\n| 1 | 2 |\n\nThe **end**.`
        for (let n = 5; n < full.length; n += 7) draw([reply(full.slice(0, n), 1, true)], true)
        const card = [{ type: "reading", path: "notes.md", state: 1 }]
        draw([reply(full, 1, false, card)])
        await wait(100)
        const grown = list.querySelector(".blocks-container")!.outerHTML
        restart()
        draw([reply(full, 1, false, card)])
        await wait(100)
        const fresh = list.querySelector(".blocks-container")!.outerHTML
        return [grown === fresh && list.querySelectorAll(".code-block").length === 1, grown === fresh ? "same" : `different: ${grown.length} and ${fresh.length} characters`]
    }),
]
