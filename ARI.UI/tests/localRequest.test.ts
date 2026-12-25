import { describe, expect, test } from "bun:test"
import { localRequestCommand, localRequestError } from "../src/localRequest"

describe("a request to a program on this computer", () => {
    test("asks 127.0.0.1 only", () => {
        expect(localRequestCommand("7781", "set?path=Player%2FCamera&value=1")).toBe('curl -sS -m 45 "http://127.0.0.1:7781/set?path=Player%2FCamera&value=1"')
        expect(localRequestCommand("7781", "status")).toContain("/status")
    })
    test("nothing that could reach the shell gets through", () => {
        for (const path of ['status"; ls', "status?a=$(ls)", "status?a=`ls`", "status?a=b c", "../x", "status?a=1\nls", "status?a=|ls", "", "status?a=\\"])
            expect(localRequestCommand("7781", path)).toBeNull()
        for (const port of ["80", "7781;ls", "70000", "", "@evil.com", "7781 "])
            expect(localRequestCommand(port, "status")).toBeNull()
    })
    test("says when nothing is listening", () => {
        expect(localRequestError("7781", 7, "")).toContain("Nothing is listening")
    })
})
