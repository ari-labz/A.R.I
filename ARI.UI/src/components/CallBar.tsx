interface Props {
    state:    "idle" | "listening" | "thinking" | "speaking"
    caption:  string | null
    muted:    boolean
    onMute:   () => void
    onHangUp: () => void
}

const LABELS = { idle: "On a call", listening: "Listening…", thinking: "Thinking…", speaking: "Speaking" }

// A call in a chat whose code and plans need to stay in view.
export default function CallBar({ state, caption, muted, onMute, onHangUp }: Props) {
    return (
        <div className="call-bar" role="group" aria-label="Voice call">
            <i className={muted ? "" : state} aria-hidden="true" />
            <p role="status"><b>{muted ? "Muted" : LABELS[state]}</b>{caption && <span>{caption}</span>}</p>
            <button className={muted ? "active" : ""} aria-pressed={muted} onClick={onMute}>{muted ? "Unmute" : "Mute"}</button>
            <button className="call-bar-end" onClick={onHangUp}>Hang up</button>
        </div>
    )
}
