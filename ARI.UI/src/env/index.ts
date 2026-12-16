export interface EditOptions {
  startLine?: number
  endLine?: number
  edits?: { new_string?: string; start_line?: number; end_line?: number }[]
  // The owner allowed this change to a file outside the project.
  allowOutside?: boolean
}

export interface AriEnvironment {
  isDesktop: boolean
  readFile(root: string, path: string): Promise<string>
  writeFile(root: string, path: string, content: string, allowOutside?: boolean): Promise<void>
  listDirectory(root: string, dirPath?: string, depth?: number): Promise<string[]>
  searchFiles(root: string, pattern: string, searchPath?: string, glob?: string, ignoreCase?: boolean): Promise<string[]>
  editFile(root: string, filePath: string, newString: string, options?: EditOptions): Promise<{ ok: boolean; error?: string; message?: string }>
  runCommand(root: string, command: string): Promise<{ code: number; stdout: string; stderr: string; timedOut: boolean }>
  getCommandAllowlist(): Promise<string[]>
  setCommandAllowlist(list: string[]): Promise<void>
  findFiles(root: string, pattern: string, searchPath?: string): Promise<string[]>
  deleteFile(root: string, filePath: string, allowOutside?: boolean): Promise<{ ok: boolean; error?: string }>
  moveFile(root: string, source: string, destination: string, allowOutside?: boolean): Promise<{ ok: boolean; error?: string }>
  pickFolder(): Promise<string | null>
  getFileTree(root: string): Promise<string[]>
  getShallowTree(root: string, depth?: number): Promise<string[]>
  getEndpoint(): string
  setEndpoint(url: string): void
  getLocalPath(projectId: string): Promise<string | null>
  setLocalPath(projectId: string, path: string | null): Promise<void>
  getVersion(): Promise<string | null>
}

declare global {
  // The server version this build belongs to (vite.config.ts reads it from manifest.json).
  const __ARI_VERSION__: string

  interface Window {
    // public/e2ee.js: encrypted sign-in and this device's sealed /api traffic.
    ARIE2EE: {
      ready: Promise<void>
      active: boolean
      login(username: string, password: string, isDesktop: boolean, deviceHint: string): Promise<{ token: string; sessionId: string; role: "Admin" | "Guest"; displayName: string; mustChangePassword: boolean }>
      makeVerifier(password: string): Promise<{ salt: string; verifier: string }>
      reauth(username: string, password: string): Promise<{ challengeId: string; a: string; proof: string }>
      clear(): Promise<void>
      // Drops a closed chat's pictures from this device's encrypted picture store.
      forgetMedia(threadKey: string): Promise<void>
    }
    electronBridge?: {
      platform: string
      readFile(root: string, path: string): Promise<string>
      readBytes(root: string, path: string): Promise<string>
      writeFile(root: string, path: string, content: string, allowOutside?: boolean): Promise<void>
      listDirectory(root: string, dirPath?: string, depth?: number): Promise<string[]>
      searchFiles(root: string, pattern: string, searchPath?: string, glob?: string, ignoreCase?: boolean): Promise<string[]>
      editFile(root: string, filePath: string, newString: string, options?: EditOptions): Promise<{ ok: boolean; error?: string; message?: string }>
      runCommand(root: string, command: string): Promise<{ code: number; stdout: string; stderr: string; timedOut: boolean }>
      getCommandAllowlist(): Promise<string[]>
      setCommandAllowlist(list: string[]): Promise<void>
      findFiles(root: string, pattern: string, searchPath?: string): Promise<string[]>
      deleteFile(root: string, filePath: string, allowOutside?: boolean): Promise<{ ok: boolean; error?: string }>
      moveFile(root: string, source: string, destination: string, allowOutside?: boolean): Promise<{ ok: boolean; error?: string }>
      pickFolder(): Promise<string | null>
      getFileTree(root: string): Promise<string[]>
      getShallowTree(root: string, depth?: number): Promise<string[]>
      getEndpoint(): string
      setEndpoint(url: string): void
      moveWindowBy(dx: number, dy: number): void
      closeWindow(): void
      minimizeWindow(): void
      maximizeWindow(): void
      markReady(): void
      getLocalPath(projectId: string): Promise<string | null>
      setLocalPath(projectId: string, path: string | null): Promise<void>
      getVersion(): Promise<string>
      // Desktop keeps a long-lived JWT across restarts.
      getToken?(): string | null
      setToken?(token: string): void
      clearToken?(): void
      syncStatus?(args: { projectId: string; localPath: string; token: string | null }): Promise<unknown>
      syncRun?(args:    { projectId: string; localPath: string; token: string | null }): Promise<unknown>
      syncWatch?(args:  { projectId: string; localPath: string; on: boolean }): Promise<boolean>
      onSyncChanged?(callback: (data: unknown) => void): () => void
    }
  }
}

const browserEnv: AriEnvironment = {
  isDesktop:     false,
  readFile:      () => Promise.reject(new Error("No local filesystem in browser")),
  writeFile:     () => Promise.reject(new Error("No local filesystem in browser")),
  listDirectory:  () => Promise.reject(new Error("No local filesystem in browser")),
  getShallowTree: () => Promise.resolve([]),
  searchFiles:   () => Promise.reject(new Error("No local filesystem in browser")),
  editFile:      () => Promise.reject(new Error("No local filesystem in browser")),
  runCommand:          () => Promise.reject(new Error("No local shell in browser")),
  getCommandAllowlist: () => Promise.resolve([]),
  setCommandAllowlist: () => Promise.resolve(),
  findFiles:            () => Promise.reject(new Error("No local filesystem in browser")),
  deleteFile:           () => Promise.reject(new Error("No local filesystem in browser")),
  moveFile:             () => Promise.reject(new Error("No local filesystem in browser")),
  pickFolder:    () => Promise.resolve(null),
  getFileTree:   () => Promise.resolve([]),
  getEndpoint:   () => "",
  setEndpoint:   () => {},
  getLocalPath:  () => Promise.resolve(null),
  setLocalPath:  () => Promise.resolve(),
  getVersion:    () => Promise.resolve(null),
}

const electronEnv: AriEnvironment = {
  isDesktop:     true,
  readFile:      (root, path)                        => window.electronBridge!.readFile(root, path),
  writeFile:     (root, path, content)               => window.electronBridge!.writeFile(root, path, content),
  listDirectory:  (root, dirPath, depth)              => window.electronBridge!.listDirectory(root, dirPath, depth),
  searchFiles:   (root, pattern, searchPath, glob, ignoreCase) => window.electronBridge!.searchFiles(root, pattern, searchPath, glob, ignoreCase),
  editFile:      (root, filePath, newStr, options) => window.electronBridge!.editFile(root, filePath, newStr, options),
  runCommand:          (root, command)               => window.electronBridge!.runCommand(root, command),
  getCommandAllowlist: ()                            => window.electronBridge!.getCommandAllowlist(),
  setCommandAllowlist: (list)                        => window.electronBridge!.setCommandAllowlist(list),
  findFiles:            (root, pattern, searchPath)  => window.electronBridge!.findFiles(root, pattern, searchPath),
  deleteFile:           (root, filePath)             => window.electronBridge!.deleteFile(root, filePath),
  moveFile:             (root, source, destination)  => window.electronBridge!.moveFile(root, source, destination),
  pickFolder:    ()                                  => window.electronBridge!.pickFolder(),
  getFileTree:    (root)                              => window.electronBridge!.getFileTree(root),
  getShallowTree: (root, depth)                      => window.electronBridge!.getShallowTree(root, depth),
  getEndpoint:   ()                                  => window.electronBridge!.getEndpoint(),
  setEndpoint:   (url)                               => window.electronBridge!.setEndpoint(url),
  getLocalPath:  (projectId)                         => window.electronBridge!.getLocalPath(projectId),
  setLocalPath:  (projectId, path)                   => window.electronBridge!.setLocalPath(projectId, path),
  getVersion:    ()                                  => window.electronBridge!.getVersion(),
}

export const env: AriEnvironment = window.electronBridge ? electronEnv : browserEnv
