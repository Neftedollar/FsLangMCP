module FsLangMcp.Tests.SearchCoverageTests

// `find` and `fcs_tests_for_symbol` must not present "nothing found" as a conclusion
// when the place that would hold the answer was never searched.

open System
open System.IO
open System.Text.Json.Nodes
open System.Threading.Tasks
open Xunit
open FsLangMcp.Types
open FsLangMcp.FcsBridge
open FsLangMcp.ProjectHealth
open FsLangMcp.Tests.TempWorkspace

let private findArgs query : FindArgs =
    { query = query
      kind = None
      scope = None
      exact = None
      ``member`` = None
      field = None
      path = None
      line = None
      word = None
      occurrence = None
      character = None
      contextLines = Some 0
      includeDeclaration = None
      includeInfo = None
      includePerProject = Some true
      includeSiteTypes = None
      projectPath = None
      maxResults = None
      timeoutMs = None
      cursor = None }

let private testsArgs query target : FcsTestsForSymbolArgs =
    { symbolQuery = query
      exact = None
      path = None
      text = None
      projectPath = Some target
      maxResults = None
      timeoutMs = None
      cursor = None }

let private isTestProperty = "<PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup>"

let private linesOf (result: JsonNode) =
    items result "tests" |> Array.map (fun site -> (text site "lineText").Trim())

// ── Which projects hold tests, from XML alone ──────────────────────────────────

[<Theory>]
[<InlineData("<ItemGroup><PackageReference Include=\"xunit.v3\" Version=\"1.0.0\" /></ItemGroup>")>]
[<InlineData("<ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"17.0.0\" /></ItemGroup>")>]
[<InlineData("<PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup>")>]
let ``a project that declares a test setup is a test project`` (extra: string) =
    use workspace = new TempWorkspace("evidence")
    let project = workspace.Project("T.fsproj", [ "T.fs" ], extra)
    Assert.Equal(TestProjectEvidence.TestProject, testProjectEvidence project)

[<Fact>]
let ``test setup in shared files leaves the project undecided`` () =
    use workspace = new TempWorkspace("evidence")
    let plain = workspace.Project("src/T.fsproj", [ "T.fs" ])
    Assert.Equal(TestProjectEvidence.NotTestProject, testProjectEvidence plain)

    let props = workspace.Write("Directory.Build.props", $"<Project>{isTestProperty}</Project>")
    Assert.Equal(TestProjectEvidence.Undecided, testProjectEvidence plain)
    File.Delete props

    let paket = workspace.Project("paket/T.fsproj", [ "T.fs" ], "<Import Project=\"../.paket/Paket.Restore.targets\" />")
    Assert.Equal(TestProjectEvidence.Undecided, testProjectEvidence paket)

    let otherSdk = workspace.Write("sdk/T.fsproj", "<Project Sdk=\"MSTest.Sdk/3.8.0\" />")
    Assert.Equal(TestProjectEvidence.Undecided, testProjectEvidence otherSdk)

// ── Against real restored projects ─────────────────────────────────────────────

type SearchFixture() =
    let workspace = new TempWorkspace("search")

    do
        workspace.Project("Lib/Lib.fsproj", [ "Lib.fs"; "../shared/Linked.fs" ]) |> ignore

        workspace.Write(
            "Lib/Lib.fs",
            String.concat
                "\n"
                [ "module Lib"
                  "type Inner = { X: int }"
                  "type Outer = { F: int; In: Inner }"
                  "let add a b = a + b"
                  "let x = 3"
                  "let max = x"
                  "let make () = { Outer.F = 1; Outer.In = { Inner.X = 2 } }"
                  "let change (o: Outer) = { o with Outer.F = 2 }"
                  "let nested (o: Outer) = { o with In.X = 5 }"
                  "let read { Outer.F = f } = f"
                  "" ]
        )
        |> ignore

        workspace.Write("shared/Linked.fs", "module Linked\nlet linkedValue = 1\n") |> ignore

        let reference = "<ItemGroup><ProjectReference Include=\"../../Lib/Lib.fsproj\" /></ItemGroup>"

        // IsTestProject comes from Directory.Build.props, for projects named *.Tests only.
        workspace.Write(
            "inherited/Directory.Build.props",
            """<Project><PropertyGroup Condition="$(MSBuildProjectName.EndsWith('.Tests'))"><IsTestProject>true</IsTestProject></PropertyGroup></Project>"""
        )
        |> ignore

        workspace.Project("inherited/A/A.Tests.fsproj", [ "A.fs" ], reference) |> ignore
        workspace.Project("inherited/B/B.fsproj", [ "B.fs" ], reference) |> ignore
        workspace.Write("inherited/B/B.fs", "module B\nlet notATest = Lib.add 7 7\n") |> ignore

        workspace.Write(
            "inherited/A/A.fs",
            String.concat
                "\n"
                [ "namespace A"
                  "type FactAttribute() = inherit System.Attribute()"
                  "type Tests() ="
                  "    [<Fact>]"
                  "    member __.``double underscore`` () = Lib.add 1 2 |> ignore"
                  "    [<Fact>]"
                  "    member x.Named () = Lib.add 3 4 |> ignore"
                  "    [<Fact>]"
                  "    static member Static () = Lib.add 5 6 |> ignore"
                  "" ]
        )
        |> ignore

        workspace.Project("broken/C/C.fsproj", [ "C.fs"; "D.fs" ], isTestProperty + reference) |> ignore
        workspace.Write("broken/C/C.fs", "module C\nlet works () = Lib.add 1 1\n") |> ignore
        workspace.Write("broken/C/D.fs", "module D\nlet broken ( = Lib.x\n") |> ignore

        workspace.Solution(
            "Inherited.slnx",
            [ "Lib/Lib.fsproj"; "inherited/A/A.Tests.fsproj"; "inherited/B/B.fsproj" ]
        )
        |> ignore

        workspace.Solution("Broken.slnx", [ "Lib/Lib.fsproj"; "broken/C/C.fsproj" ]) |> ignore
        workspace.Solution("Missing.slnx", [ "Lib/Lib.fsproj"; "gone/Gone.Tests.fsproj" ]) |> ignore
        workspace.Solution("Empty.slnx", []) |> ignore

        workspace.Restore(workspace.Path "Inherited.slnx")
        workspace.Restore(workspace.Path "Broken.slnx")

    member _.Path relative = workspace.Path relative

    interface IDisposable with
        member _.Dispose() = (workspace :> IDisposable).Dispose()

type SearchCoverageTests(fx: SearchFixture) =
    interface IClassFixture<SearchFixture>

    [<Fact>]
    member _.``tests are found in a project marked by Directory.Build.props``() : Task =
        task {
            let! result = FcsBridge().TestsForSymbol(testsArgs "add" (fx.Path "Inherited.slnx"))
            Assert.Equal("succeeded", text result "status")
            Assert.True(flag result "complete")
            // B inherits the same file, but its condition excludes B.
            Assert.Equal(1, number result "projectsRequested")
            Assert.Equal(3, number result "siteCount")

            Assert.Equal<string array>(
                [| "double underscore"; "Named"; "Static" |],
                items result "tests" |> Array.map (fun site -> text site "enclosingTest")
            )
        }

    [<Fact>]
    member _.``a missing member project leaves test coverage incomplete``() : Task =
        task {
            let! result = FcsBridge().TestsForSymbol(testsArgs "add" (fx.Path "Missing.slnx"))
            Assert.Equal("unknown", text result "status")
            Assert.Equal("indeterminate", text result "outcome")
            Assert.False(flag result "complete")
            Assert.Equal(1, number result["coverage"] "projectsMissing")
            Assert.Equal("missing", text (Assert.Single(items result "perProject")) "status")
        }

    [<Fact>]
    member _.``compile errors in a test project leave coverage incomplete``() : Task =
        task {
            let! found = FcsBridge().TestsForSymbol(testsArgs "add" (fx.Path "Broken.slnx"))
            Assert.Equal("partial", text found "status")
            Assert.Equal<string array>([| "let works () = Lib.add 1 1" |], linesOf found)
            Assert.Equal(1, number found["coverage"] "projectsWithErrors")

            // The only use is in the file that does not parse.
            let! hidden = FcsBridge().TestsForSymbol(testsArgs "x" (fx.Path "Broken.slnx"))
            Assert.Equal("indeterminate", text hidden "outcome")
            Assert.Contains("compile errors", text hidden "message")
        }

    [<Theory>]
    [<InlineData("Nope.slnx", "does not exist")>]
    [<InlineData("nope/Nope.fsproj", "does not exist")>]
    [<InlineData("Empty.slnx", "no F# projects")>]
    member _.``a target without projects is an argument error``(target: string, expected: string) : Task =
        task {
            let! result = FcsBridge().TestsForSymbol(testsArgs "add" (fx.Path target))
            Assert.Equal("invalid_args", text result "status")
            Assert.Contains(expected, text result "message")
        }

    [<Fact>]
    member _.``find does not conclude not_found for a file the project does not compile``() : Task =
        task {
            for path in [ "inherited/B/B.fs"; "Lib/Missing.fs" ] do
                let! result =
                    FcsBridge().Find
                        { findArgs "notATest" with
                            scope = Some "file"
                            path = Some(fx.Path path)
                            projectPath = Some(fx.Path "Lib/Lib.fsproj") }

                Assert.Equal("unknown", text result "status")
                Assert.Equal("indeterminate", text result "outcome")
                Assert.Equal("path_not_in_project", text (Assert.Single(items result "perProject")) "errorKind")
        }

    [<Fact>]
    member _.``find resolves a linked file to the solution member that lists it``() : Task =
        task {
            let! result =
                FcsBridge().Find
                    { findArgs "linkedValue" with
                        scope = Some "file"
                        path = Some(fx.Path "shared/Linked.fs")
                        projectPath = Some(fx.Path "Inherited.slnx") }

            Assert.Equal("matched", text result "outcome")
        }

    [<Fact>]
    member _.``find names the file when no project lists it``() : Task =
        task {
            let! result = FcsBridge().Find { findArgs "add" with path = Some(fx.Path "Lib/New.fs") }
            Assert.Equal("invalid_args", text result "status")
            Assert.Contains("New.fs", text result "message")
        }

    [<Fact>]
    member _.``find position matches the whole word``() : Task =
        task {
            let at line word =
                FcsBridge().Find
                    { findArgs word with
                        kind = Some "position"
                        path = Some(fx.Path "Lib/Lib.fs")
                        line = Some line
                        word = Some word
                        projectPath = Some(fx.Path "Lib/Lib.fsproj") }

            let! result = at 5 "x" // let max = x

            Assert.Equal<int array>(
                [| 5; 6 |], // `let x = 3` and its use; `max` would give only line 6
                items result "sites" |> Array.map (fun site -> number site["range"] "startLine")
            )

            let! absent = at 5 "ma"
            Assert.Equal("no_candidate", text absent "status")
        }

    [<Theory>]
    [<InlineData("Lib.Outer", "F", "field-set-literal;field-set-update;field-pattern")>]
    [<InlineData("Lib.Outer", "In", "field-set-literal;field-set-update")>]
    [<InlineData("Lib.Inner", "X", "field-set-literal;field-set-update")>]
    member _.``qualified and nested record fields keep their kind``(record: string, field: string, expected: string) : Task =
        task {
            let! result =
                FcsBridge().Find
                    { findArgs record with
                        kind = Some "field"
                        field = Some field
                        includeDeclaration = Some false
                        projectPath = Some(fx.Path "Lib/Lib.fsproj") }

            Assert.Equal(expected, items result "sites" |> Array.map (fun site -> text site "kind") |> String.concat ";")
        }
