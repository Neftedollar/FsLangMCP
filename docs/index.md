---
title: F# compiler tools for AI coding agents
description: Give Claude Code, Codex, Cursor or GitHub Copilot the F# compiler over MCP. Find references across projects, check types and preview renames before editing.
layout: splash
pageNav: false
toc: false
---

<div class="landing">
<section class="pitch" aria-labelledby="pitch-title">
<div class="pitch-copy">
<a class="release-link" href="https://github.com/Neftedollar/FsLangMCP/releases/latest">Latest stable release</a>
<h1 id="pitch-title">Give your agent the F# compiler.</h1>
<p>FsLangMCP lets your AI coding agent trace a symbol across projects, type-check an edit and preview a rename. It runs locally over MCP.</p>
<div class="actions">
<a class="primary" href="#install">Install FsLangMCP</a>
<a class="source" href="https://github.com/Neftedollar/FsLangMCP">View on GitHub</a>
</div>
</div>

<div class="workbench" aria-label="Quickstart results" role="group">
<div class="workbench-top"><a href="https://github.com/Neftedollar/FsLangMCP/tree/main/examples/quickstart">Quickstart.slnx</a><span>2 projects</span></div>
<div class="switcher" hidden role="group" aria-label="Choose a sample result">
<button type="button" aria-controls="result-find" aria-pressed="true">Find</button>
<button type="button" aria-controls="result-check" aria-pressed="false">Check</button>
<button type="button" aria-controls="result-rename" aria-pressed="false">Rename</button>
</div>
<div class="results" aria-live="polite">
<div id="result-find" class="result">
<p>Where is <strong>Order</strong> used?</p>
<div class="trace">
<div><span>Domain/Order.fs</span><b>8 sites</b><samp><em>type</em> <mark>Order</mark> = { … }</samp></div>
<div><span>App/Program.fs</span><b>9 sites</b><samp><em>let</em> sampleOrders : <mark>Order</mark> list = …</samp></div>
</div>
<div class="answer"><span>17 sites across both projects</span><a href="/FsLangMCP/tools/reference/#find">find</a></div>
</div>
<div id="result-check" class="result">
<p>Does the solution type-check?</p>
<div class="trace">
<div><span>Domain/Domain.fsproj</span><b>clean</b><samp>0 type errors</samp></div>
<div><span>App/App.fsproj</span><b>clean</b><samp>0 type errors</samp></div>
</div>
<div class="answer"><span>Fresh workspace check</span><a href="/FsLangMCP/tools/reference/#check">check</a></div>
</div>
<div id="result-rename" class="result">
<p>Rename <strong>describe</strong> to <strong>describeOrder</strong>?</p>
<div class="trace">
<div><span>Domain/Order.fs</span><b>definition</b><samp><em>let</em> <mark>describeOrder</mark> (order: Order) …</samp></div>
<div><span>App/Program.fs</span><b>call site</b><samp>Order.<mark>describeOrder</mark> order</samp></div>
</div>
<div class="answer"><span>2 edits, no files changed</span><a href="/FsLangMCP/tools/reference/#fcs_rename_preview">rename preview</a></div>
</div>
</div>
</div>
</section>

<nav class="clients" aria-label="Client setup guides">
<span>Connect your agent</span>
<a href="/FsLangMCP/guide/configuration/#claude-code">Claude Code</a>
<a href="/FsLangMCP/guide/configuration/#codex-openai">Codex</a>
<a href="/FsLangMCP/guide/configuration/#cursor">Cursor</a>
<a href="/FsLangMCP/guide/configuration/#github-copilot-cli">Copilot CLI</a>
<a href="/FsLangMCP/guide/configuration/#vs-code-with-github-copilot">VS Code</a>
<a href="/FsLangMCP/guide/configuration/#generic-mcp-stdio">Other MCP clients</a>
</nav>

<section class="example" aria-labelledby="example-title">
<div>
<h2 id="example-title">Find an order without the word “Order”</h2>
<p>F# infers the type from context. Searching for the word <code>Order</code> skips these lines. Ask <a href="/FsLangMCP/tools/reference/#find">find</a> about the <code>Id</code> field and the compiler points to both places that set it, plus the one that reads it.</p>
<a href="https://github.com/Neftedollar/FsLangMCP/tree/main/examples">Run the two-project example</a>
</div>
<figure class="snippet">
<figcaption>App/Program.fs</figcaption>
<samp>[ { <mark>Id = 1</mark>; Customer = "Alice"; Amount = 250.00m }<br />  { <mark>Id = 2</mark>; Customer = "Bob"; Amount = 1500.00m } ]</samp>
<samp>find { "query": "Order", "kind": "field", "field": "Id" }</samp>
</figure>
</section>

<section class="install" id="install" aria-labelledby="install-title">
<div>
<h2 id="install-title">Try it on your solution.</h2>
<p>Start with the <a href="https://dotnet.microsoft.com/download/dotnet/10.0">.NET 10 SDK</a>. Install the <a href="https://www.nuget.org/packages/FsLangMcp/">NuGet tool</a>, then connect it to your MCP client.</p>
<div class="actions">
<a class="primary" href="/FsLangMCP/guide/configuration/">Connect your client</a>
<a href="/FsLangMCP/guide/getting-started/">Full setup guide</a>
</div>
</div>
<div class="commands">
<p>Bootstrap installs or downgrades global FSAC, ProjInfo and Fantomas tools to the release’s pinned versions. <a href="https://github.com/Neftedollar/FsLangMCP#dependency-security-and-updates">Review dependencies</a></p>
<div class="command"><samp>dotnet tool install -g FsLangMcp</samp><button type="button" hidden aria-label="Copy install command">Copy</button></div>
<div class="command"><samp>fslangmcp --bootstrap-tools</samp><button type="button" hidden aria-label="Copy bootstrap command">Copy</button></div>
<span role="status"></span>
</div>
</section>

<div class="explore">
<h2>Go further with FsLangMCP</h2>
<a href="/FsLangMCP/tools/reference/">Explore all 35 tools</a>
<a href="/FsLangMCP/concepts/why-semantic-fsharp/">Why semantic search matters</a>
<a href="/FsLangMCP/guide/getting-started/#minimal-session-example">See the MCP calls</a>
<a href="https://github.com/Neftedollar/FsLangMCP/blob/main/AGENT_INTEGRATION.md">Get agent instructions</a>
</div>
</div>
