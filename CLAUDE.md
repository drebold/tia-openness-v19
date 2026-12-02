# CLAUDE.md

This repo is the TIA Openness MCP server only. It is for developing and testing the MCP itself.

- TIA Portal project work (editing real projects, adding devices, writing blocks for a plant) belongs in the project's own folder, not here. The tia-openness tools are registered user-wide, so they work from any folder.
- Testing the MCP against a real project is fine. Do not leave project files, exports, or generated data in this repo.
- If asked to do project work in this folder, point that out first and ask where it should go.
- Build outputs go to `bin\Release\net48` (the path in `~/.claude.json`). Do not create `net8.0-windows` output.
- Build with `dotnet build -c Release -o bin\Release\net48`. Stop the running `TiaOpennessMcp` process first (it locks the exe).
- After every build the exe must be re-registered in the TIA Openness AllowList (path, date and hash change on each build), or TIA shows its permission prompt again. The user must never have to deal with that prompt. The csproj does it automatically after a build to `bin\Release\net48`; if the exe was produced any other way, run `scripts\register-allowlist.ps1` yourself. Do not report a build as done until the script has run.
