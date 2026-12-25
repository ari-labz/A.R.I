// Asks a program on this computer, such as the Unity editor, on the server's behalf. It goes through the desktop app's command runner,
// so app versions that are already installed can do it. The address is checked first because it ends up on a command line.
const ADDRESS = /^[a-z_]{1,40}(\?[A-Za-z0-9%=&._~-]*)?$/
const REFUSED = 7
const TIMED_OUT = 28

export function localRequestCommand(port: string, path: string): string | null {
    const number = Number(port)
    if (!/^\d{4,5}$/.test(port) || number <= 1024 || number > 65535 || !ADDRESS.test(path)) return null
    return `curl -sS -m 45 "http://127.0.0.1:${port}/${path}"`
}

export function localRequestError(port: string, code: number, stderr: string): string {
    if (code === REFUSED) return `Nothing is listening on port ${port} on the user's computer.`
    if (code === TIMED_OUT) return `The program on port ${port} on the user's computer didn't answer in time.`
    return `The request to port ${port} on the user's computer failed: ${stderr.trim() || `exit code ${code}`}`
}
