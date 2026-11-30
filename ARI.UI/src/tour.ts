// The engine is plain JS (public/js/tour.js) because the control panel uses it too.
export function startTour(): void {
    const w = window as unknown as { ariTour?: { start: () => void } }
    w.ariTour?.start()
}
