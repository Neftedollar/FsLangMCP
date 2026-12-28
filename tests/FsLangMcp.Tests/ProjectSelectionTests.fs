module FsLangMcp.Tests.ProjectSelectionTests

// `check` must not report "clean" for something it did not check: the wrong project, a
// solution member missing on disk, or options that an edit has already outdated.

open System
open System.IO
open System.Threading.Tasks
open Xunit
open FsLangMcp.Types
open FsLangMcp.FcsBridge
open FsLangMcp.ProjectFiles
open FsLangMcp.Tests.TempWorkspace

let private bareCheck: CheckArgs =
    { scope = None
      path = None
      snippet = None
      snippetPosition = None
      fileGlob = None
      mode = None
      speed = None
      severity = None
      compact = None
      maxDiagnostics = None
      projectPath = None
      timeoutMs = Some 120_000 }

let private outline path : FcsFileOutlineArgs =
    { path = path
      text = None
      projectPath = None
      projectOptions = None
      includePrivate = None
      includeLocal = None
      maxResults = None
      summaryOnly = None }

let private brokenSource moduleName = $"module {moduleName}\n\nlet value: int = \"not an int\"\n"
let private cleanSource moduleName = $"module {moduleName}\n\nlet value = 1\n"

// ── Choosing the nearest project ───────────────────────────────────────────────

[<Fact>]
let ``nearest project is the one that lists the file, not the first in the directory`` () =
    use workspace = new TempWorkspace("nearest")
    let alpha = workspace.Project("Alpha.fsproj", [ "Alpha.fs" ])
    let beta = workspace.Project("Beta.fsproj", [ "Beta.fs"; "sub\\Linked.fs" ])

    Assert.Equal(NearestProject.Result.Owner alpha, NearestProject.find (workspace.Path "Alpha.fs"))
    Assert.Equal(NearestProject.Result.Owner beta, NearestProject.find (workspace.Path "Beta.fs"))
    Assert.Equal(NearestProject.Result.Owner beta, NearestProject.find (workspace.Write("sub/Linked.fs", "")))

[<Fact>]
let ``a project that does not list the file is reported but not selected`` () =
    use workspace = new TempWorkspace("unlisted")
    let near = workspace.Project("src/App.fsproj", [ "App.fs" ])
    let far = workspace.Project("Far.fsproj", [ "src/deep/Owned.fs" ])

    Assert.Equal(NearestProject.Result.NotListed near, NearestProject.find (workspace.Write("src/deep/New.fs", "")))
    // The walk continues past it to a project that does list the file.
    Assert.Equal(NearestProject.Result.Owner far, NearestProject.find (workspace.Write("src/deep/Owned.fs", "")))

[<Theory>]
[<InlineData("<ItemGroup><Compile Include=\"**/*.fs\" /></ItemGroup>")>]
[<InlineData("<ItemGroup><Compile Include=\"$(Shared)/New.fs\" /></ItemGroup>")>]
[<InlineData("<Import Project=\"Items.props\" />")>]
let ``a project whose XML cannot rule the file out stays a candidate`` (extra: string) =
    use workspace = new TempWorkspace("undecided")
    let project = workspace.Project("App.fsproj", [ "App.fs" ], extra)
    Assert.Equal(NearestProject.Result.Owner project, NearestProject.find (workspace.Path "New.fs"))

[<Fact>]
let ``Compile items in Directory.Build.props keep a project a candidate`` () =
    use workspace = new TempWorkspace("inherited")
    let project = workspace.Project("src/App.fsproj", [ "App.fs" ])
    let file = workspace.Path "src/Shared.fs"
    let writeProps body = workspace.Write("Directory.Build.props", $"<Project>{body}</Project>") |> ignore

    writeProps "<PropertyGroup><Nullable>enable</Nullable></PropertyGroup>"
    Assert.Equal(NearestProject.Result.NotListed project, NearestProject.find file)
    writeProps "<ItemGroup><Compile Include=\"Shared.fs\" /></ItemGroup>"
    Assert.Equal(NearestProject.Result.Owner project, NearestProject.find file)

[<Fact>]
let ``a project in a shared temporary directory is never selected implicitly`` () =
    if not (OperatingSystem.IsWindows()) then
        use workspace = new TempWorkspace("sticky")
        let planted = workspace.Project("Planted.fsproj", [ "victim/Program.fs" ])
        let file = workspace.Write("victim/Program.fs", "module Program\n")
        Assert.Equal(NearestProject.Result.Owner planted, NearestProject.find file)

        File.SetUnixFileMode(
            workspace.Root,
            File.GetUnixFileMode workspace.Root ||| UnixFileMode.StickyBit ||| UnixFileMode.OtherWrite
        )

        Assert.Equal(NearestProject.Result.NoProject, NearestProject.find file)

[<Fact>]
let ``a file path alone does not evaluate a project that does not list it`` () : Task =
    task {
        use workspace = new TempWorkspace("no_evaluation")
        let project = workspace.Project("App.fsproj", [ "App.fs" ])
        let file = workspace.Write("nested/Loose.fs", cleanSource "Loose")
        let evaluated = ResizeArray<string>()

        let bridge =
            FcsBridge(
                projectEvaluationBeforeLoadOverride =
                    (fun path ->
                        evaluated.Add path
                        Task.CompletedTask)
            )

        let! error = Assert.ThrowsAsync<InvalidOperationException>(fun () -> bridge.FileOutline(outline file) :> Task)
        Assert.Contains("not listed in a project", error.Message)
        Assert.Contains(project, error.Message)

        for scope in [ "file"; "project" ] do
            let! result = bridge.Check { bareCheck with scope = Some scope; path = Some file }
            Assert.Equal("unknown", text result "verdict")
            Assert.Contains("not listed in a project", text result "reason")

        Assert.Empty evaluated
    }

// ── Verdicts, against real restored projects ──────────────────────────────────

type SelectionFixture() =
    let workspace = new TempWorkspace("selection")

    do
        // Beta sorts first in the solution and compiles; Alpha has a type error.
        workspace.Project("two/Alpha.fsproj", [ "Alpha.fs" ]) |> ignore
        workspace.Project("two/Beta.fsproj", [ "Beta.fs" ]) |> ignore
        workspace.Write("two/Alpha.fs", brokenSource "Alpha") |> ignore
        workspace.Write("two/Beta.fs", cleanSource "Beta") |> ignore
        workspace.Solution("Two.slnx", [ "two/Beta.fsproj"; "two/Alpha.fsproj" ]) |> ignore
        workspace.Solution("Missing.slnx", [ "two/Beta.fsproj"; "gone/Gone.fsproj" ]) |> ignore
        workspace.Solution("OnlyMissing.slnx", [ "gone/Gone.fsproj" ]) |> ignore

        workspace.Project("race/Race.fsproj", [ "First.fs" ]) |> ignore
        workspace.Write("race/First.fs", cleanSource "First") |> ignore
        workspace.Write("race/Second.fs", brokenSource "Second") |> ignore

        // Two project files share obj/project.assets.json in one directory, so restore
        // both; the last one wins and serves either (they have the same dependencies).
        workspace.Restore(workspace.Path "two/Alpha.fsproj")
        workspace.Restore(workspace.Path "two/Beta.fsproj")
        workspace.Restore(workspace.Path "race/Race.fsproj")

    member _.Path relative = workspace.Path relative
    member _.Write(relative, content) = workspace.Write(relative, content)
    member _.RaceProject(sources) = workspace.Project("race/Race.fsproj", sources) |> ignore

    interface IDisposable with
        member _.Dispose() = (workspace :> IDisposable).Dispose()

type ProjectSelectionTests(fx: SelectionFixture) =
    let snapshotOf (expectation: CheckFsacExpectation) =
        Task.FromResult(
            { CheckFsacSnapshot.empty with
                Status = "ok"
                Ready = true
                ContextMatched = true
                Complete = true
                ExpectedFiles = expectation.ExpectedFiles
                ReceivedFiles = expectation.ExpectedFiles
                SessionGeneration = Some 1L
                AnalyzedFileCount = expectation.ExpectedFiles.Length }
        )

    interface IClassFixture<SelectionFixture>

    [<Fact>]
    member _.``project scope checks the project that lists the path``() : Task =
        task {
            let! result = FcsBridge().Check { bareCheck with scope = Some "project"; path = Some(fx.Path "two/Alpha.fs") }
            Assert.Equal("errors", text result "verdict")
            Assert.EndsWith("Alpha.fsproj", text result "projectFileName")
        }

    [<Fact>]
    member _.``project scope refuses to pick one project of a solution``() : Task =
        task {
            let args = { bareCheck with scope = Some "project"; projectPath = Some(fx.Path "Two.slnx") }
            let! trusted = FcsBridge().Check args
            Assert.Equal("invalid_args", text trusted "status")
            Assert.Contains("Alpha.fsproj", text trusted "message")
            Assert.Contains("scope=\"workspace\"", text trusted "message")

            let! fast = FcsBridge().Check({ args with speed = Some "fast" }, fsacSnapshot = snapshotOf)
            Assert.Equal("unknown", text fast "verdict")

            // A path settles which member is meant.
            let! chosen = FcsBridge().Check { args with path = Some(fx.Path "two/Alpha.fs") }
            Assert.Equal("errors", text chosen "verdict")
        }

    [<Fact>]
    member _.``a project that does not compile the requested path cannot be clean for it``() : Task =
        task {
            let! result =
                FcsBridge().Check
                    { bareCheck with
                        scope = Some "project"
                        path = Some(fx.Path "two/Alpha.fs")
                        projectPath = Some(fx.Path "two/Beta.fsproj") }

            Assert.Equal("unknown", text result "verdict")
            Assert.False(flag result "analyzed")
            Assert.Equal("path_not_in_project", text result["blockingReason"] "errorKind")
        }

    [<Theory>]
    [<InlineData("workspace")>]
    [<InlineData("auto")>]
    member _.``a declared project missing on disk prevents a clean verdict``(scope: string) : Task =
        task {
            let args = { bareCheck with scope = Some scope; projectPath = Some(fx.Path "Missing.slnx") }
            let! trusted = FcsBridge().Check args
            Assert.Equal("unknown", text trusted "verdict")
            Assert.False(flag trusted "analyzed")
            Assert.Equal(1, number trusted "projectsSwept")
            Assert.Equal(1, number trusted "projectsMissing")

            let missing = items trusted "perProject" |> Array.filter (fun row -> not (flag row "analyzed"))
            Assert.EndsWith("Gone.fsproj", text (Assert.Single missing) "fsproj")

            let! fast = FcsBridge().Check({ args with speed = Some "fast" }, fsacSnapshot = snapshotOf)
            Assert.Equal("unknown", text fast "verdict")
        }

    [<Fact>]
    member _.``a solution whose only project is missing is not clean``() : Task =
        task {
            let target = Some(fx.Path "OnlyMissing.slnx")
            let! workspace = FcsBridge().Check { bareCheck with scope = Some "workspace"; projectPath = target }
            Assert.Equal("unknown", text workspace "verdict")

            let! project = FcsBridge().Check { bareCheck with projectPath = target }
            Assert.Equal("invalid_args", text project "status")
            Assert.Contains("does not exist", text project "message")
        }

    [<Fact>]
    member _.``an edit during project evaluation does not leave outdated options in the cache``() : Task =
        task {
            fx.RaceProject [ "First.fs" ]
            let mutable edits = 0

            let editOnce _ =
                if edits = 0 then
                    edits <- 1
                    fx.RaceProject [ "First.fs"; "Second.fs" ]

                Task.CompletedTask

            let bridge = FcsBridge(projectEvaluationAfterLoadOverride = editOnce)
            let args = { bareCheck with scope = Some "project"; projectPath = Some(fx.Path "race/Race.fsproj") }

            for _ in 1..2 do
                let! result = bridge.Check args
                Assert.Equal("errors", text result "verdict")
        }

    [<Fact>]
    member _.``an undisturbed first evaluation runs once``() : Task =
        task {
            // Evaluation creates obj/Debug itself; that is not an edit.
            use workspace = new TempWorkspace("first_evaluation")
            let project = workspace.Project("App.fsproj", [ "src/App.fs" ])
            workspace.Write("src/App.fs", cleanSource "App") |> ignore
            workspace.Restore project
            Assert.False(Directory.Exists(workspace.Path "obj/Debug"))

            let bridge = FcsBridge()
            let! result = bridge.ProbeProjectOptions project
            Assert.True(Result.isOk result)
            Assert.True(Directory.Exists(workspace.Path "obj/Debug"))
            Assert.Equal(1L, bridge.ProjectOptionsLoadCount)
        }

    [<Fact>]
    member _.``options evaluated under constant edits are not cached``() : Task =
        task {
            fx.RaceProject [ "First.fs" ]
            let mutable loads = 0

            let keepEditing path =
                loads <- loads + 1
                File.AppendAllText(path, $"<!-- edit {loads} -->\n")
                Task.CompletedTask

            let bridge = FcsBridge(projectEvaluationAfterLoadOverride = keepEditing)
            let! first = bridge.ProbeProjectOptions(fx.Path "race/Race.fsproj")
            Assert.True(Result.isOk first)
            Assert.Equal(3, loads)

            let! second = bridge.ProbeProjectOptions(fx.Path "race/Race.fsproj")
            Assert.True(Result.isOk second)
            Assert.Equal(6, loads)
        }

    [<Fact>]
    member _.``an edited loaded script refreshes the options of the script that loads it``() : Task =
        task {
            fx.Write("scripts/extra.fsx", "let extraValue = \"text\"\n") |> ignore
            fx.Write("scripts/lib.fsx", "let libValue = 1\n") |> ignore
            let main = fx.Write("scripts/main.fsx", "#load \"lib.fsx\"\nlet result = Lib.libValue\n")
            let bridge = FcsBridge()

            let! before = bridge.FileOutline(outline main)
            Assert.Empty(items before "checkDiagnostics")

            fx.Write("scripts/lib.fsx", "#load \"extra.fsx\"\nlet libValue = Extra.extraValue\n") |> ignore
            let! after = bridge.FileOutline(outline main)
            Assert.Empty(items after "checkDiagnostics")
        }

    [<Fact>]
    member _.``a snippet uses the solution member that its path belongs to``() : Task =
        task {
            let args =
                { bareCheck with
                    snippet = Some "module Snippet\nlet z = Alpha.value\n"
                    projectPath = Some(fx.Path "Two.slnx") }

            let! byPath = FcsBridge().Check { args with path = Some(fx.Path "two/Alpha.fs") }
            Assert.Equal("clean", text byPath "verdict")
            Assert.EndsWith("Alpha.fsproj", text byPath "projectFileName")
            Assert.Null(byPath["projectSelectionNote"])

            // Without a path the choice is a guess, and the response says so.
            let! guessed = FcsBridge().Check args
            Assert.EndsWith("Beta.fsproj", text guessed "projectFileName")
            Assert.Contains("first one", text guessed "projectSelectionNote")
        }

    [<Theory>]
    [<InlineData("# 7 \"Lexer.fsl\"", "Lexer.fsl")>]
    [<InlineData("#line 7 \"Lexer.fsl\"", "Lexer.fsl")>]
    [<InlineData("# 7 \"Beta.fs\"", "Beta.fs")>] // also a source file of the project
    member _.``errors after a line directive still count against the snippet``
        (directive: string, reportedFile: string)
        : Task =
        task {
            let! result =
                FcsBridge().Check
                    { bareCheck with
                        snippet = Some $"module Snippet\n{directive}\nlet x: int = \"no\"\n"
                        projectPath = Some(fx.Path "two/Beta.fsproj") }

            Assert.Equal("errors", text result "verdict")
            Assert.Equal(reportedFile, text (Assert.Single(items result "diagnostics")) "file")
        }
