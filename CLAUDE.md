# CLAUDE.md

This repo is the TIA Openness MCP server only. It is for developing and testing the MCP itself.

- TIA Portal project work (editing real projects, adding devices, writing blocks for a plant) belongs in the project's own folder, not here. The tia-openness tools are registered user-wide, so they work from any folder.
- Testing the MCP against a real project is fine. Do not leave project files, exports, or generated data in this repo.
- If asked to do project work in this folder, point that out first and ask where it should go.
- Build outputs go to `bin\Release\net48` (the path in `~/.claude.json`). Do not create `net8.0-windows` output.
