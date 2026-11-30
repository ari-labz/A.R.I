import notifySrc from "./assets/notification.mp3"

const audio = new Audio(notifySrc)
audio.preload = "auto"
audio.volume = 0.5

// Browsers only allow audio after a gesture, and that permission expires.
let unlocked = false
function unlock(): void {
    if (unlocked) return
    audio.muted = true
    audio.play().then(() => {
        audio.pause()
        audio.currentTime = 0
        audio.muted = false
        unlocked = true
        removeUnlockListeners()
    }).catch(() => { audio.muted = false })
}
function removeUnlockListeners(): void {
    window.removeEventListener("pointerdown", unlock)
    window.removeEventListener("keydown", unlock)
}
window.addEventListener("pointerdown", unlock)
window.addEventListener("keydown", unlock)

export function playResponseChime(): void {
    try {
        audio.currentTime = 0
        void audio.play().catch(err => {
            // So it isn't a silent failure.
            console.warn("[notify] chime blocked:", err?.name ?? err)
        })
    } catch (err) {
        console.warn("[notify] chime error:", err)
    }
}
