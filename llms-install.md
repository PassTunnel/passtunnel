# Installing the PassTunnel MCP server

PassTunnel is a macOS app (Apple silicon, macOS 13 or later); the MCP server is part of the app. There is
nothing to install from npm or pip. For Windows, see [the end](#windows-beta).

1. Install the app (ask the user before running):
   ```sh
   brew trust passtunnel/tap
   brew install --cask passtunnel/tap/passtunnel
   ```
   Without Homebrew: download the disk image from
   https://github.com/PassTunnel/passtunnel/releases/latest/download/PassTunnel.dmg, open it and drag
   PassTunnel to /Applications.
2. The user opens PassTunnel once and approves the helper in System Settings -> General -> Login Items.
   Profiles, passwords and TOTP secrets are set up by the user in the app; never ask for them.
3. Add the server (stdio). Command: `/Applications/PassTunnel.app/Contents/MacOS/PassTunnel`, args: `["mcp"]`.
   ```json
   { "mcpServers": { "passtunnel": { "command": "/Applications/PassTunnel.app/Contents/MacOS/PassTunnel", "args": ["mcp"] } } }
   ```
   The same entry goes in `~/.cursor/mcp.json` (Cursor). From a terminal:
   ```sh
   claude mcp add passtunnel -- /Applications/PassTunnel.app/Contents/MacOS/PassTunnel mcp        # Claude Code
   codex mcp add passtunnel -- /Applications/PassTunnel.app/Contents/MacOS/PassTunnel mcp         # Codex
   gemini mcp add -s user passtunnel /Applications/PassTunnel.app/Contents/MacOS/PassTunnel mcp   # Gemini CLI
   ```
   Add `"--allow-connect"` to args only if the user wants the assistant to connect and disconnect.
4. Check: call `diagnose`; it reports the app version, helper state and per-profile problems.
5. Optional, with the user's go-ahead: the agent skill `skills/passtunnel/SKILL.md` tells the assistant how
   to use PassTunnel safely. Its folder is `~/.claude/skills/passtunnel` (Claude Code),
   `~/.agents/skills/passtunnel` (Codex; Gemini CLI, or `~/.gemini/skills/passtunnel`) or
   `~/.cursor/skills/passtunnel` (Cursor). With Node.js, for every client:
   ```sh
   npx skills add PassTunnel/passtunnel --skill passtunnel -g -a claude-code -a codex -a cursor -a gemini-cli
   ```
   Without it, download the file (here for Claude Code; for another client replace
   `~/.claude/skills/passtunnel` with its folder):
   ```sh
   curl -fsSL --create-dirs -o ~/.claude/skills/passtunnel/SKILL.md \
     https://raw.githubusercontent.com/PassTunnel/passtunnel/HEAD/skills/passtunnel/SKILL.md
   ```
   Gemini CLI also has `gemini skills install https://github.com/PassTunnel/passtunnel.git --path skills/passtunnel`,
   and Codex `$skill-installer install https://github.com/PassTunnel/passtunnel/tree/HEAD/skills/passtunnel`.

## Windows (beta)

The beta for Windows 11 and 10 (x64) has the MCP server in versions after 1.9.2-beta.7. `passtunnel help` lists `mcp`
if the installed one has it.

1. The user installs PassTunnel from https://passtunnel.github.io/windows/ and adds the profiles in the app.
2. Add the server (stdio). Command: `C:\Program Files\PassTunnel\bin\passtunnel.exe`, args: `["mcp"]`.
   ```json
   { "mcpServers": { "passtunnel": { "command": "C:\\Program Files\\PassTunnel\\bin\\passtunnel.exe", "args": ["mcp"] } } }
   ```
   Add `"--allow-connect"` to args only if the user wants the assistant to connect and disconnect.
3. Check: call `diagnose`.

An update of PassTunnel ends the server: if the tools stop answering, the user starts it again in the client.
The agent skill is the same as on the Mac, in the folder `%USERPROFILE%\.claude\skills\passtunnel` (Claude Code).
