import { useEffect, useRef } from "react"
import { createHudFace } from "ari-hud"
import { startRinging } from "../ring"

interface Props {
    name:      string
    onAnswer:  () => void
    onDecline: () => void
}

export default function IncomingCall({ name, onAnswer, onDecline }: Props) {
    const canvasRef = useRef<HTMLCanvasElement>(null)
    const answerRef = useRef<HTMLButtonElement>(null)

    useEffect(() => startRinging(), [])
    useEffect(() => {
        answerRef.current?.focus()
        if (!canvasRef.current) return
        const face = createHudFace(canvasRef.current, { draggable: false })
        face.setState("listening")
        face.resize()
        return () => face.dispose()
    }, [])

    return (
        <div className="incoming-call" role="alertdialog" aria-modal="true" aria-label={`${name} is calling`}>
            <canvas ref={canvasRef} className="incoming-face" aria-hidden="true" />
            <p><b>{name}</b> is calling</p>
            <div>
                <button className="incoming-decline" onClick={onDecline}>Decline</button>
                <button className="incoming-answer" ref={answerRef} onClick={onAnswer}>Answer</button>
            </div>
        </div>
    )
}
