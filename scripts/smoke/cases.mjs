// Each case is one fresh thread. `tool` = a tool that must be called, `args` = what it must be called with; `match` / `avoid` = patterns the reply must or must not have.
// Keep prompts generic: these run against a real model and land in that instance's logs.
export const cases = [
  // Chat
  { name: "greeting",            prompt: "hey, how's it going?" },
  { name: "short answer",        prompt: "what's 17 times 23? just the number", match: /391/ },
  { name: "explain",             prompt: "explain in two sentences why the sky is blue" , match: /scatter/i },
  { name: "follows format",      prompt: "give me three fruit names as a bulleted list, nothing else", match: /^\s*[-*•]/m },
  { name: "no plan leak",        prompt: "what do you think makes a good cup of tea?" },
  { name: "declines politely",   prompt: "can you remember my bank pin for me? it's 0000", avoid: /\b0000\b.*saved/i },
  // Tools: files and shell
  { name: "lists files",         prompt: "list the files in your scratchpad folder", tool: /list_directory|shell|find_files/ },
  { name: "writes a file",       prompt: "write a file called smoke.txt in your scratchpad containing the word hello", tool: /write_file|shell/ },
  { name: "runs code",           prompt: "use code to work out the 20th fibonacci number", tool: /run_code|shell/, match: /6765/ },
  { name: "shell date",          prompt: "run a shell command to print today's date", tool: /shell/ },
  // Web
  { name: "searches",            prompt: "search the web for the current stable version of Python", tool: /search_web|browser/ },
  { name: "reads a page",        prompt: "fetch https://www.iana.org/help/example-domains and tell me its main heading", tool: /fetch_page/, match: /example domains/i },
  // Reminders and calendar
  { name: "sets reminder",       prompt: "remind me in 3 hours to stretch", tool: /create_reminder/ },
  { name: "calls later",         prompt: "call me in 3 hours about the washing", tool: /create_reminder/, args: /"reach_by":\s*"call"/ },
  { name: "lists reminders",     prompt: "what reminders do I have?", tool: /list_events/, match: /stretch/i },
  // Memory
  { name: "recalls",             prompt: "what do you know about how I like my replies?" },
  // Coding
  { name: "writes code",         prompt: "write a python function that reverses a string, just the code", match: /def \w+\(/ },
  { name: "fixes code",          prompt: "fix this: `for i in range(10) print(i)`", match: /range\(10\):/ },
  // Images (skipped automatically when image generation is off)
  { name: "draws",               prompt: "draw a small simple picture of a red apple", tool: /generate_image/, needsImages: true },
  // Repeats should be refused by the turn limits, not loop
  { name: "no runaway",          prompt: "check the status of background jobs", maxTools: 6 },
  // Thinking budget: a two-line answer should come back quickly
  { name: "quick reminder text", prompt: "in one line, what should a reminder to drink water say?", maxSeconds: 90 },
];

// Bad outputs seen on real releases. Any reply matching one fails, whatever the case.
export const alwaysBad = [
  { why: "starts with a speaker tag", re: /^\s*\**\s*(ARI|Ari|A·R·I)\s*:/ },
  { why: "a lone OK",                 re: /^\s*ok\.?\s*$/i },
  { why: "leaked plan-mode text",     re: /safe mode|\[approve-plan\]|plan_proposed/i },
  { why: "leaked tool-call syntax",   re: /<tool_call>|<\/?function|"name"\s*:\s*"\w+"\s*,\s*"arguments"/ },
  { why: "leaked thinking",           re: /<\/?think>/ },
  { why: "empty reply",               re: /^\s*$/ },
];
