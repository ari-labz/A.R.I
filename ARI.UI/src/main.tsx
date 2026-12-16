import { StrictMode } from "react"
import { createRoot } from "react-dom/client"
import App from "./App"
import { startVisuals } from "./visuals"
import { startMediaFallback } from "./mediaFallback"

startVisuals()
startMediaFallback()
createRoot(document.getElementById("root")!).render(
    <StrictMode>
        <App />
    </StrictMode>
)

