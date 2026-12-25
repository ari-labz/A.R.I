import { beforeEach, expect, mock, test } from "bun:test"

const sent: string[] = []
mock.module("../src/auth", () => ({ apiFetch: (url: string) => { sent.push(url); return Promise.resolve(new Response()) } }))
const page = { visibilityState: "visible" }
const listeners: Record<string, () => void> = {}
Object.assign(globalThis, { document: page, window: { addEventListener: (n: string, f: () => void) => { listeners[n] = f }, removeEventListener: () => {} } })
const { cameBack, followInput, markSeen } = await import("../src/seen")

const real = Date.now
let active: string | null = "a"
followInput(() => active)
const minutesLater = (m: number) => { Date.now = () => real() + m * 60_000 }

beforeEach(() => { minutesLater(0); page.visibilityState = "visible"; active = "a"; listeners.keydown(); sent.length = 0 })

test("a reply on a screen in use is seen", () => {
    markSeen("a")
    expect(sent).toEqual(["/api/v1/threads/a/seen"])
})

test("a screen nobody has touched for a while hasn't seen it, until they touch it", () => {
    minutesLater(3)
    markSeen("a")
    expect(sent).toEqual([])
    listeners.pointermove()
    listeners.pointermove()
    expect(sent).toEqual(["/api/v1/threads/a/seen"])
})

test("a hidden screen hasn't seen it, until the app comes back", () => {
    page.visibilityState = "hidden"
    markSeen("a")
    expect(sent).toEqual([])
    page.visibilityState = "visible"
    cameBack("a")
    expect(sent).toEqual(["/api/v1/threads/a/seen"])
})

test("coming back to another chat doesn't mark the first one", () => {
    minutesLater(3)
    markSeen("a")
    active = "b"
    listeners.keydown()
    expect(sent).toEqual([])
})
