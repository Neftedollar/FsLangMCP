# FsLangMCP — semantic F# for your AI coding agent

Give your agent the F# compiler. FsLangMCP is a .NET global tool that exposes F# compiler services over MCP so your agent can follow symbols and type-check edits without relying on text matches.

[Project site](https://neftedollar.com/FsLangMCP/) · [Getting started](https://neftedollar.com/FsLangMCP/guide/getting-started/) · [Source and demo](https://github.com/Neftedollar/FsLangMCP) · [Release notes](https://neftedollar.com/FsLangMCP/changelog/releases/)

- **Find real usages.** `find` follows definitions, references, and record-field set sites across projects.
- **Type-check an edit.** `check` gives a `clean`, `errors`, or `unknown` verdict for the selected check profile. It doesn't replace a Release build or tests.
- **Preview a rename.** `fcs_rename_preview` shows the impact across files without writing to them.

## Install

Use the [.NET SDK](https://dotnet.microsoft.com/download/dotnet) (10 or later) and install FsLangMCP as a global tool, not as a project dependency:

```bash
dotnet tool install -g FsLangMcp
```

Before bootstrapping, review the [runtime dependency notes](https://github.com/Neftedollar/FsLangMCP#dependency-security-and-updates). Bootstrap installs or downgrades the global FSAC, ProjInfo, and Fantomas tools to the versions pinned by the installed release, and creates the `dotnet-fantomas` command alias used by FSAC formatting.

```bash
fslangmcp --bootstrap-tools
```

## Connect your agent

Use `fslangmcp` as the stdio command. Follow the [MCP client configuration guide](https://neftedollar.com/FsLangMCP/guide/configuration/) for Claude Code, Codex, Cursor, VS Code with GitHub Copilot, and generic stdio clients.

Call `set_project` with your `.fsproj`, `.sln`, or `.slnx` path, then start with `find` or `check`.

[Tool reference](https://neftedollar.com/FsLangMCP/tools/reference/) · [Runnable examples](https://github.com/Neftedollar/FsLangMCP/tree/main/examples) · [Troubleshooting](https://neftedollar.com/FsLangMCP/guide/troubleshooting/) · [Report an issue](https://github.com/Neftedollar/FsLangMCP/issues)
