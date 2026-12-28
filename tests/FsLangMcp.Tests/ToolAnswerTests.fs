module FsLangMcp.Tests.ToolAnswerTests

open System
open System.IO
open System.Text.Json.Nodes
open System.Threading.Tasks
open FsLangMcp
open FsLangMcp.FcsBridge
open FsLangMcp.LspBridge
open FsLangMcp.LspBridge.LspResponseShape
open FsLangMcp.ProjectFiles
open FsLangMcp.Tests.TempWorkspace
open FsLangMcp.Types
open Xunit

let private names (key: string) (rows: JsonNode array) = rows |> Array.map (fun row -> text row key) |> Array.sort

// ─── Pure helpers ──────────────────────────────────────────────────────────────

[<Fact>]
let ``formatting keeps the line ending of the document`` () =
    let edits =
        JsonNode
            .Parse(
                """[{"range":{"start":{"line":1,"character":0},"end":{"line":1,"character":9}},"newText":"let x = 1\nlet y = 2"}]"""
            )
            .AsArray()

    let formatted (newLine: string) =
        TextEdits.apply (String.Join(newLine, [ "module M"; "let x  =1"; "" ])) edits

    Assert.Equal("module M\r\nlet x = 1\r\nlet y = 2\r\n", formatted "\r\n")
    Assert.Equal("module M\nlet x = 1\nlet y = 2\n", formatted "\n")

[<Fact>]
let ``quotes keep an FSAC argument with spaces together`` () =
    Assert.Equal<string list>(
        [ "--state-directory"; @"C:\My Files\fsac"; "--verbose"; "a b"; "" ],
        splitArguments """  --state-directory "C:\My Files\fsac"  --verbose 'a b' "" """
    )

    Assert.Equal<string list>(
        [ "--state-directory=/my files"; "/home/o'brien/fsac"; "-v" ],
        splitArguments """--state-directory="/my files" /home/o'brien/fsac -v"""
    )

    Assert.Empty(splitArguments "  ")

[<Fact>]
let ``repeated double-star segments match like one`` () =
    for pattern in [ "src/**/**/A.fs"; "**/**/A.fs"; "src/**/**" ] do
        Assert.True(fileMatchesGlob pattern "src/A.fs", pattern)
        Assert.True(fileMatchesGlob pattern "src/a/b/A.fs", pattern)

    Assert.False(fileMatchesGlob "src/**/**/A.fs" "lib/A.fs")

[<Fact>]
let ``a target without projects says why`` () =
    use workspace = new TempWorkspace("noprojects")
    let reason path = SolutionParsing.noProjectsReason path

    Assert.EndsWith("does not exist", reason (workspace.Path "Nope.slnx"))
    Assert.EndsWith("contains no F# projects", reason (workspace.Solution("Empty.slnx", [])))
    Assert.Contains("cannot be read", reason (workspace.Write("Bad.slnx", "<Solution><Project")))
    Assert.Contains("do not exist on disk", reason (workspace.Solution("Gone.slnx", [ "Gone.fsproj" ])))

// ─── Tools, against real projects ──────────────────────────────────────────────

type ToolAnswerFixture() =
    let workspace = new TempWorkspace("answers")

    do
        workspace.Write(
            "sig/Clean.fsi",
            """namespace App

exception Failed of string

type Box<'T> = { Value: 'T }

module Box =
    val wrap: 'T -> Box<'T>

module Ops =
    val (+.): int -> int -> int
    val (|Even|Odd|): int -> Choice<unit, unit>
    val internal hidden: int
"""
        )
        |> ignore

        workspace.Write(
            "sig/Clean.fs",
            """namespace App

exception Failed of string

type Box<'T> = { Value: 'T }

module Box =
    let wrap value = { Value = value }

module Ops =
    let (+.) (a: int) (b: int) = a + b
    let (|Even|Odd|) (n: int) = if n % 2 = 0 then Even else Odd
    let internal hidden = 1
"""
        )
        |> ignore

        workspace.Write(
            "sig/Drift.fsi",
            """module Drift

exception Gone of int

module First =
    val run: int -> int

module Second =
    val stop: int -> int
"""
        )
        |> ignore

        workspace.Write(
            "sig/Drift.fs",
            """module Drift

exception Added of int

module First =
    let run (x: int) = x

module Second =
    let stop (x: int) = x
    let run (x: int) = x
"""
        )
        |> ignore

        workspace.Project("sig/Sig.fsproj", [ "Clean.fsi"; "Clean.fs"; "Drift.fsi"; "Drift.fs" ]) |> ignore

        workspace.Write("order/First.fs", "module First\nlet a = helper' 1\nlet b = count\n") |> ignore

        workspace.Write(
            "order/Second.fs",
            "[<AutoOpen>]\nmodule Second\nlet helper' (x: int) = x\nlet total (count: int) = count\n"
        )
        |> ignore

        workspace.Project("order/Order.fsproj", [ "First.fs"; "Second.fs" ]) |> ignore
        workspace.Write("broken/Broken.fsproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>") |> ignore
        workspace.Solution("Order.slnx", [ "order/Order.fsproj"; "broken/Broken.fsproj"; "gone/Gone.fsproj" ]) |> ignore

        let bindings = String.Concat(Seq.init 230 (fun index -> $"    let v{index} = {index}\n"))

        workspace.Write(
            "gap/A.fs",
            $"module A\nmodule Big =\n{bindings}module Last =\n    let shown = 1\n    let private concealed = 2\n"
        )
        |> ignore

        workspace.Write("gap/C.fs", "module C\nlet c = 1\n") |> ignore
        workspace.Project("gap/Gap.fsproj", [ "A.fs"; "B.fs"; "C.fs" ]) |> ignore

        workspace.Write("bin/App/One.fs", "module App.One\nlet one = 1\n") |> ignore
        workspace.Project("bin/App/App.fsproj", [ "One.fs" ]) |> ignore

        for project in [ "sig/Sig.fsproj"; "order/Order.fsproj"; "gap/Gap.fsproj"; "bin/App/App.fsproj" ] do
            workspace.Restore(workspace.Path project)

    member val internal Bridge = FcsBridge()
    member _.Path(relative: string) = workspace.Path relative
    member _.Write(relative: string, content: string) = workspace.Write(relative, content)
    member _.Solution(relative, projects) = workspace.Solution(relative, projects)

    interface IDisposable with
        member _.Dispose() = (workspace :> IDisposable).Dispose()

type ToolAnswerTests(fx: ToolAnswerFixture) =
    let signatureStatus file =
        fx.Bridge.SignatureStatus
            { path = fx.Path file
              projectPath = Some(fx.Path "sig/Sig.fsproj")
              text = None }

    let compileOrder project =
        fx.Bridge.CheckCompileOrder { projectPath = Some(fx.Path project); symbol = None }

    let reviewScan target =
        fx.Bridge.ReviewScan { path = None; projectPath = Some target; categories = None; maxResults = None }

    let outline summaryOnly includePrivate =
        fx.Bridge.FileOutline
            { path = fx.Path "gap/A.fs"
              text = None
              projectPath = Some(fx.Path "gap/Gap.fsproj")
              projectOptions = None
              includePrivate = Some includePrivate
              includeLocal = None
              summaryOnly = Some summaryOnly
              maxResults = (if summaryOnly then None else Some 1000) }

    let projectOutline cursor maxFiles : Task<JsonNode> =
        fx.Bridge.ProjectOutline
            { projectPath = Some(fx.Path "gap/Gap.fsproj")
              workspacePath = None
              includePrivate = Some false
              includeTests = None
              includeGeneratedFiles = None
              maxFiles = Some maxFiles
              maxResultsPerFile = None
              summaryOnly = None
              cursor = cursor
              filter = None
              nameContains = None
              timeoutMs = Some 120_000 }

    interface IClassFixture<ToolAnswerFixture>

    [<Fact>]
    member _.``operators active patterns exceptions and internal values are not drift``() : Task =
        task {
            let! result = signatureStatus "sig/Clean.fs"
            Assert.Empty(items result "missingFromSig")
            Assert.Empty(items result "staleInSig")
            Assert.Equal("clean", text result "status")
        }

    [<Fact>]
    member _.``drift is found although another module has the same leaf name``() : Task =
        task {
            let! result = signatureStatus "sig/Drift.fs"
            Assert.Equal("drift", text result "status")
            let missing = items result "missingFromSig"
            Assert.Equal<string array>([| "Drift.Added"; "Drift.Second.run" |], names "fullName" missing)
            Assert.Contains(names "signaturePreview" missing, _.StartsWith("exception Added of "))
            Assert.Equal<string array>([| "Drift.Gone" |], names "fullName" (items result "staleInSig"))
        }

    [<Fact>]
    member _.``compile order advice skips parameters and finds primed names``() : Task =
        task {
            let! result = compileOrder "order/Order.fsproj"
            Assert.Equal("succeeded", text result "status")
            Assert.Equal<string array>([| "helper'" |], names "symbol" (items result "compileOrderProblems"))
        }

    [<Fact>]
    member _.``compile order reports projects it could not check``() : Task =
        task {
            let! partial = compileOrder "Order.slnx"
            Assert.Equal("partial", text partial "status")
            Assert.Equal(1, number partial "projectsScanned")

            Assert.Equal<string array>(
                [| fx.Path "broken/Broken.fsproj"; fx.Path "gone/Gone.fsproj" |],
                names "project" (items partial "projectsFailed")
            )

            let! failed = compileOrder "broken/Broken.fsproj"
            Assert.Equal("error", text failed "status")
        }

    [<Fact>]
    member _.``review scan covers a solution and reports what it could not read``() : Task =
        task {
            let! single = reviewScan (fx.Path "order/Order.fsproj")
            Assert.Equal("succeeded", text single "status")
            Assert.Equal(2, (items single "scanned").Length)

            let! solution = reviewScan (fx.Path "Order.slnx")
            Assert.Equal("partial", text solution "status")
            Assert.Equal(2, (items solution "scanned").Length)
            let unresolved = items solution "unresolvedFiles" |> Array.map _.GetValue<string>()
            Assert.Contains(fx.Path "broken/Broken.fsproj", unresolved)
            Assert.Contains(fx.Path "gone/Gone.fsproj", unresolved)

            let! empty = reviewScan (fx.Solution("Empty.slnx", []))
            Assert.Equal("invalid_args", text empty "status")
        }

    [<Fact>]
    member _.``review scan reports a file that does not parse``() : Task =
        task {
            let file = fx.Write("loose/Bad.fs", "module Bad\nlet x = (1\nlet y = failwith \"no\"\n")
            let! result = fx.Bridge.ReviewScan { path = Some file; projectPath = None; categories = None; maxResults = None }
            Assert.Equal("partial", text result "status")
            Assert.Equal(file, text (Assert.Single(items result "parseErrors")) "file")
        }

    [<Theory>]
    [<InlineData("order/Order.fsproj", 0)>]
    [<InlineData("gap/Gap.fsproj", 1)>]
    member _.``public API of a project that does not compile is partial``(project: string, missing: int) : Task =
        task {
            let! result =
                fx.Bridge.PublicApi
                    { projectPath = Some(fx.Path project)
                      includeInternal = None
                      namespaceFilter = None
                      maxResults = None
                      cursor = None }

            Assert.Equal("partial", text result "status")
            Assert.True(number result "errorCount" > 0)
            Assert.Equal(missing, (items result "missingFiles").Length)
        }

    [<Fact>]
    member _.``the default outline shows modules after the first 200 definitions``() : Task =
        task {
            let! file = outline true true
            Assert.Contains("Last", names "name" (items file "entries"))

            let! project = projectOutline None 1
            let first = Assert.Single(items project "files")
            Assert.Contains("Last", names "name" (items first "entries"))
            Assert.Equal(231, number first["memberCounts"] "function_or_value")
        }

    [<Fact>]
    member _.``includePrivate=false leaves private members out``() : Task =
        task {
            let! all = outline false true
            let! visible = outline false false
            Assert.Equal(number all "totalDefinitionCount" - 1, number visible "totalDefinitionCount")
            Assert.Equal(232, number all["memberCounts"] "function_or_value")
            Assert.Equal(231, number visible["memberCounts"] "function_or_value")
        }

    [<Fact>]
    member _.``a missing file does not end project outline paging``() : Task =
        task {
            let! first = projectOutline None 2
            Assert.Equal("partial", text first "status")
            Assert.False(flag first["coverage"] "complete")
            Assert.False(flag first "paginationRestartRequired")

            let! second = projectOutline (Some(text first "nextCursor")) 2
            Assert.Equal<string array>([| fx.Path "gap/C.fs" |], names "file" (items second "files"))
            Assert.Null second["nextCursor"]
        }

    [<Fact>]
    member _.``a file plan sees sources of a project below a bin directory``() : Task =
        task {
            let! plan =
                fx.Bridge.CreateFilePlan
                    { fileName = "Two.fs"
                      afterFile = Some "One.fs"
                      namespaceOrModule = None
                      projectPath = Some(fx.Path "bin/App/App.fsproj") }

            Assert.Contains("One.fs", plan.ToJsonString())
            Assert.Equal(1, number plan "recommendedCompileIndex")
        }

    [<Fact>]
    member _.``make internal visible does not touch a quoted name``() : Task =
        task {
            let edit line =
                let file = fx.Write("loose/Names.fsx", line + "\n")

                fx.Bridge.MakeInternalVisible
                    { path = file
                      line = 0
                      character = 0
                      text = None
                      projectPath = None }

            let! quoted = edit "let ``my private thing`` = 1"
            Assert.Equal("no_action", text quoted "status")

            let! both = edit "let private ``my private thing`` = 1"
            Assert.Equal("let ``my private thing`` = 1", text both "appliedPreview")
        }
