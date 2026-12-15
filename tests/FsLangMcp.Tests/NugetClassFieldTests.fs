module FsLangMcp.Tests.NugetClassFieldTests

// ─── Codex P2 #4: fcs_nuget_members must enumerate reference-type CLASS fields ───
//
// Public `val` fields on a reference-type class live ONLY in FSharpFields — they are
// not in MembersFunctionsAndValues — so the old guard `IsFSharpRecord || IsValueType`
// silently dropped them. The fix enumerates classes too, while filtering
// compiler-generated backing fields so an auto-property (`member val`) is not duplicated
// by its hidden `Name@` field.
//
// Empirically (verified while building this fix): FCS surfaces F# `val` class fields via
// FSharpFields for an imported F# assembly, but returns an EMPTY FSharpFields for an
// imported C#/IL class — so imported C# instance fields remain unrecoverable through the
// symbol surface (an FCS limitation, documented in tools-detailed.md caveat #4). This
// test therefore exercises the recoverable F# case.
//
// Fixture: an F# library exposing a class with a public `val` field, an auto-property
// (`member val` → a real `Name@` backing field), consumed by a trivial F# project so
// Ionide.ProjInfo resolves it and FCS imports Widget from metadata.

open System
open System.IO
open System.Diagnostics
open System.Reflection
open System.Reflection.Metadata
open System.Reflection.Metadata.Ecma335
open System.Reflection.PortableExecutable
open System.Text.Json.Nodes
open System.Threading.Tasks
open Xunit
open FsLangMcp.Types
open FsLangMcp.FcsBridge
open FsLangMcp.MetadataAccessibility

// ── Fixture sources ────────────────────────────────────────────────────────────

let private widgetFs =
    String.concat
        "\n"
        [ "namespace FieldProbe"
          "type Widget(initial: int) ="
          "    [<DefaultValue>] val mutable PublicCounter : int"
          "    member val Name : string = \"\" with get, set"
          "    member internal _.InternalOnly () = ()"
          "    member _.Compute () = initial + 1"
          "    member _.Overload(value: int) : int = value"
          "    member _.Overload(value: string) : string = value"
          "type internal InternalProbe = { Value: int }"
          "" ]

let private fieldProbeFsproj =
    String.concat
        "\n"
        [ "<Project Sdk=\"Microsoft.NET.Sdk\">"
          "  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>"
          "  <ItemGroup><Compile Include=\"Widget.fs\" /></ItemGroup>"
          "</Project>" ]

let private csharpProbeCs =
    String.concat
        "\n"
        [ "namespace MetadataProbe;"
          "public abstract class Api"
          "{"
          "    internal void InternalOnly() { }"
          "    protected abstract void ProtectedAbstract();"
          "    protected internal virtual void ProtectedInternal() { }"
          "    private protected void PrivateProtected() { }"
          "    public T Echo<T>(T value) where T : class, new() => value;"
          "    public virtual int Mixed(int value) => value;"
          "    public abstract string Mixed(string value);"
          "    protected virtual int Access(int value) => value;"
          "    protected internal virtual string Access(string value) => value;"
          "    public virtual int Generic<T>(int value) => value;"
          "    public abstract int Generic<T, U>(int value);"
          "    public virtual void Shape(int[] value) { }"
          "    public abstract void Shape(int[,] value);"
          "    public virtual void Reference(ref int value) { }"
          "    public abstract void Reference(ref string value);"
          "    public virtual void Container(System.Collections.Generic.List<int> value) { }"
          "    public abstract void Container(System.Collections.Generic.List<string> value);"
          "}"
          "public class Owner"
          "{"
          "    public virtual int Concrete => 1;"
          "    public virtual int Shared => 1;"
          "}"
          "public abstract class Owner<T>"
          "{"
          "    public abstract int Shared { get; }"
          "    public virtual T Result => default(T);"
          "}"
          "" ]

let private csharpProbeCsproj =
    String.concat
        "\n"
        [ "<Project Sdk=\"Microsoft.NET.Sdk\">"
          "  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>"
          "</Project>" ]

let private consumerFsproj =
    String.concat
        "\n"
        [ "<Project Sdk=\"Microsoft.NET.Sdk\">"
          "  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>"
          "  <ItemGroup><Compile Include=\"Consumer.fs\" /></ItemGroup>"
          "  <ItemGroup>"
          "    <ProjectReference Include=\"../FieldProbe/FieldProbe.fsproj\" />"
          "    <ProjectReference Include=\"../CSharpProbe/CSharpProbe.csproj\" />"
          "  </ItemGroup>"
          "</Project>" ]

let private consumerFs =
    String.concat
        "\n"
        [ "module Consumer.Main"
          ""
          "let private _widget = FieldProbe.Widget(0)"
          "let private _metadataApi = typeof<MetadataProbe.Api>"
          "" ]

// ── Class fixture: written + built ONCE ──────────────────────────────────────────

type FieldProbeFixture() =
    let runId = Guid.NewGuid().ToString("N")
    let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_fieldprobe_{runId}")

    let write (rel: string) (content: string) =
        let full = Path.Combine(root, rel)
        Directory.CreateDirectory(Path.GetDirectoryName full) |> ignore
        File.WriteAllText(full, content)
        full

    do write "FieldProbe/FieldProbe.fsproj" fieldProbeFsproj |> ignore
    do write "FieldProbe/Widget.fs" widgetFs |> ignore
    do write "CSharpProbe/CSharpProbe.csproj" csharpProbeCsproj |> ignore
    do write "CSharpProbe/Api.cs" csharpProbeCs |> ignore
    let consumer = write "Consumer/Consumer.fsproj" consumerFsproj
    do write "Consumer/Consumer.fs" consumerFs |> ignore

    // Build the F# consumer (pulls FieldProbe via P2P). Isolation/retry flags mirror the
    // Find/Check fixtures to survive parallel-collection MSBuild contention.
    let buildOnce () =
        let psi =
            ProcessStartInfo(
                "dotnet",
                $"build \"{consumer}\" -c Debug -m:1 -nologo --disable-build-servers -nodeReuse:false -p:UseSharedCompilation=false"
            )

        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true
        psi.UseShellExecute <- false
        psi.Environment["MSBUILDDISABLENODEREUSE"] <- "1"
        psi.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] <- "1"
        use p = Process.Start(psi)
        let stdout = p.StandardOutput.ReadToEnd()
        let stderr = p.StandardError.ReadToEnd()
        p.WaitForExit()
        p.ExitCode, stdout + stderr

    let rec buildWithRetry attempt =
        let code, log = buildOnce ()

        if code = 0 || attempt >= 3 then
            code, log
        else
            System.Threading.Thread.Sleep(1500)
            buildWithRetry (attempt + 1)

    let buildExit, buildLog = buildWithRetry 1

    member _.Root = root
    member _.ConsumerFsproj = consumer
    member _.BuildExitCode = buildExit
    member _.BuildLog = buildLog

    interface IDisposable with
        member _.Dispose() =
            if Directory.Exists root then
                try
                    Directory.Delete(root, true)
                with _ ->
                    ()

// ── Helpers ──────────────────────────────────────────────────────────────────────

let private entries (result: JsonNode) =
    match result["results"] with
    | :? JsonArray as arr -> arr |> Seq.cast<JsonNode> |> Seq.toList
    | _ -> []

let private names (result: JsonNode) =
    entries result |> List.map (fun e -> e["name"].GetValue<string>())

let private kindOf (result: JsonNode) (name: string) =
    entries result
    |> List.tryPick (fun e ->
        if e["name"].GetValue<string>() = name then
            Some(e["kind"].GetValue<string>())
        else
            None)

let private isBackingFieldName (n: string) = n.Contains "k__BackingField" || n.Contains "@"

let private nugetArgs (projectPath: string) (includeNonPublic: bool) : FcsNugetMembersArgs =
    { packageId = "FieldProbe"
      typeName = "Widget"
      projectPath = Some projectPath
      includeNonPublic = Some includeNonPublic
      maxResults = Some 500
      cursor = None }

let private metadataArgs (projectPath: string) (includeNonPublic: bool) : FcsNugetMembersArgs =
    { packageId = "CSharpProbe"
      typeName = "MetadataProbe.Api"
      projectPath = Some projectPath
      includeNonPublic = Some includeNonPublic
      maxResults = Some 500
      cursor = None }

let private typesArgs (projectPath: string) (packageId: string) : FcsNugetTypesArgs =
    { packageId = packageId
      projectPath = Some projectPath
      includeNonPublic = None
      maxResults = Some 500
      cursor = None }

let private optionalString (result: JsonNode) (field: string) =
    match result[field] with
    | null -> None
    | value -> Some(value.GetValue<string>())

let private entryNamed (result: JsonNode) (name: string) =
    entries result
    |> List.tryFind (fun entry -> entry["name"].GetValue<string>() = name)
    |> Option.defaultWith (fun () -> failwith $"Expected member row '{name}'.")

let private displayNames (result: JsonNode) =
    entries result |> List.map (fun e -> e["displayName"].GetValue<string>())

let private matchedAssemblies (result: JsonNode) =
    match result["matchedAssemblies"] with
    | :? JsonArray as arr -> arr |> Seq.cast<JsonNode> |> Seq.map (fun n -> n.GetValue<string>()) |> Seq.toList
    | _ -> []

/// Both keys of every candidate row. Reading only `packageId` would let a dropped or
/// misspelled `assemblies` key survive the whole suite (#191 review M2).
let private candidateRows (result: JsonNode) =
    match result["candidatePackages"] with
    | :? JsonArray as arr ->
        arr
        |> Seq.cast<JsonNode>
        |> Seq.map (fun entry ->
            let assemblies =
                (entry["assemblies"] :?> JsonArray)
                |> Seq.cast<JsonNode>
                |> Seq.map (fun name -> name.GetValue<string>())
                |> Seq.toList

            entry["packageId"].GetValue<string>(), assemblies)
        |> Seq.toList
    | _ -> []

let private candidateIds (result: JsonNode) = candidateRows result |> List.map fst

// Handwritten CLI signatures let us exercise legal metadata distinctions that
// C# source cannot express (return-only overloads and optional modifiers).
let private writeMetadataOverloads path =
    let metadata = MetadataBuilder()
    let text value = metadata.GetOrAddString value
    metadata.AddModule(0, text "MetadataOnly", metadata.GetOrAddGuid(Guid.NewGuid()), GuidHandle(), GuidHandle()) |> ignore
    metadata.AddAssembly(text "MetadataOnly", Version(1, 0), StringHandle(), BlobHandle(), enum 0, AssemblyHashAlgorithm.None) |> ignore
    metadata.AddTypeReference(EntityHandle(), text "System.Runtime.CompilerServices", text "IsConst") |> ignore
    let concrete = MethodAttributes.Public ||| MethodAttributes.Virtual
    let abstractMethod = concrete ||| MethodAttributes.Abstract
    let methodRow name attributes signature =
        metadata.AddMethodDefinition(attributes, MethodImplAttributes.Runtime, text name,
            metadata.GetOrAddBlob(signature: byte array), 0, MetadataTokens.ParameterHandle 1) |> ignore
    let typeRow name firstMethod =
        metadata.AddTypeDefinition(TypeAttributes.Public ||| TypeAttributes.Abstract,
            text "MetadataOnly", text name, EntityHandle(), MetadataTokens.FieldDefinitionHandle 1,
            MetadataTokens.MethodDefinitionHandle firstMethod) |> ignore

    typeRow "Api" 1
    methodRow "ReturnOnly" concrete [| 0x20uy; 1uy; 0x08uy; 0x08uy |]
    methodRow "ReturnOnly" abstractMethod [| 0x20uy; 1uy; 0x0euy; 0x08uy |]
    methodRow "Modified" concrete [| 0x20uy; 1uy; 0x01uy; 0x08uy |]
    // modopt(TypeRef row 1), Int32 — XML IDs erase this distinction.
    methodRow "Modified" abstractMethod [| 0x20uy; 1uy; 0x01uy; 0x20uy; 5uy; 0x08uy |]
    methodRow "Unsupported" concrete [| 0x20uy; 1uy; 0x01uy; 0x20uy; 5uy; 0x08uy |]
    methodRow "Unsupported" abstractMethod [| 0x20uy; 1uy; 0x01uy; 0x0euy |]
    methodRow "Uniform" concrete [| 0x20uy; 1uy; 0x01uy; 0x08uy |]
    methodRow "Uniform" concrete [| 0x20uy; 1uy; 0x01uy; 0x0euy |]
    methodRow "get_Alias" concrete [| 0x20uy; 1uy; 0x01uy; 0x08uy |]
    methodRow "Alias" abstractMethod [| 0x20uy; 1uy; 0x01uy; 0x0euy |]
    typeRow "Owner" 11
    methodRow "Mixed" concrete [| 0x20uy; 1uy; 0x01uy; 0x08uy |]
    typeRow "Owner`1" 12
    methodRow "Mixed" abstractMethod [| 0x20uy; 1uy; 0x01uy; 0x08uy |]
    typeRow "UniformOwner" 13
    methodRow "Mixed" concrete [| 0x20uy; 1uy; 0x01uy; 0x08uy |]
    typeRow "UniformOwner`1" 14
    methodRow "Mixed" concrete [| 0x20uy; 1uy; 0x01uy; 0x08uy |]

    let pe = ManagedPEBuilder(PEHeaderBuilder(), MetadataRootBuilder(metadata), BlobBuilder())
    let blob = BlobBuilder()
    pe.Serialize blob |> ignore
    File.WriteAllBytes(path, blob.ToArray())

// ─────────────────────────────────────────────────────────────────────────────────

type NugetClassFieldTests(fx: FieldProbeFixture) =
    interface IClassFixture<FieldProbeFixture>

    [<Fact>]
    member _.``NugetMembers lists a public class val field and excludes compiler-generated backing fields``
        ()
        : Task =
        task {
            Assert.True((fx.BuildExitCode = 0), $"Fixture build failed (exit {fx.BuildExitCode}):\n{fx.BuildLog}")
            let bridge = FcsBridge()

            // ── Default (public-only) ────────────────────────────────────────────
            let! result = bridge.NugetMembers(nugetArgs fx.ConsumerFsproj false)

            Assert.Equal("ok", result["status"].GetValue<string>())
            Assert.True((result["matchedTypes"] :?> JsonArray).Count > 0, "Widget must match")

            let publicNames = names result
            Assert.DoesNotContain("InternalOnly", publicNames)

            // INCLUSION: the public class `val` field is now enumerated, as a field — the
            // old IsFSharpRecord||IsValueType guard dropped it.
            Assert.Contains("PublicCounter", publicNames)
            Assert.Equal(Some "field", kindOf result "PublicCounter")

            // The auto-property is still surfaced as a property…
            Assert.Equal(Some "property", kindOf result "Name")

            // …and is NOT duplicated by its compiler-generated `Name@` backing field.
            Assert.DoesNotContain(publicNames, isBackingFieldName)

            // PublicCounter is the only field-kind row (no backing-field rows leak in).
            let fieldRows =
                entries result
                |> List.filter (fun e -> e["kind"].GetValue<string>() = "field")
                |> List.map (fun e -> e["name"].GetValue<string>())

            Assert.Equal<string list>([ "PublicCounter" ], fieldRows)

            // ── includeNonPublic=true: backing fields STILL filtered ─────────────
            // FSharpFields holds the private, compiler-generated backing fields (Name@,
            // ctor captures). includeNonPublic bypasses the accessibility filter, so only
            // the explicit compiler-generated filter keeps them out — assert it does.
            let! all = bridge.NugetMembers(nugetArgs fx.ConsumerFsproj true)
            let allNames = names all

            Assert.Contains("PublicCounter", allNames)
            Assert.DoesNotContain(allNames, isBackingFieldName)

            let internalOnly = entryNamed all "InternalOnly"
            Assert.Equal("internal", internalOnly["accessibility"].GetValue<string>())
        }

    [<Fact>]
    member _.``NugetMembers preserves both overloads from the controlled reference assembly``() : Task =
        task {
            Assert.True(fx.BuildExitCode = 0, fx.BuildLog)
            let! result = FcsBridge().NugetMembers(nugetArgs fx.ConsumerFsproj false)
            Assert.Equal("ok", result["status"].GetValue<string>())
            Assert.Contains("FieldProbe.Widget", result["matchedTypes"].AsArray() |> Seq.map _.GetValue<string>())
            let overloads = entries result |> List.filter (fun row -> row["name"].GetValue<string>() = "Overload")
            Assert.Equal(2, overloads.Length)
            let signatures = overloads |> List.map (fun row -> row["signature"].GetValue<string>()) |> Set.ofList
            Assert.Equal<Set<string>>(set [ "Overload(value: Microsoft.FSharp.Core.int) -> Microsoft.FSharp.Core.int"; "Overload(value: Microsoft.FSharp.Core.string) -> Microsoft.FSharp.Core.string" ], signatures)
        }

    [<Fact>]
    member _.``ReferencedSymbols includes the known internal type only when requested``() : Task =
        task {
            Assert.True(fx.BuildExitCode = 0, fx.BuildLog)
            let bridge = FcsBridge()
            let args : FcsReferencedSymbolsArgs =
                { query = "FieldProbe"; projectPath = Some fx.ConsumerFsproj
                  includeNonPublic = Some false; maxResults = Some 100; cursor = None }
            let! publicOnly = bridge.ReferencedSymbols(args)
            let! all = bridge.ReferencedSymbols({ args with includeNonPublic = Some true })
            for response in [ publicOnly; all ] do
                Assert.Equal("ok", response["status"].GetValue<string>())
                Assert.Contains("Widget", displayNames response)
            Assert.DoesNotContain("InternalProbe", displayNames publicOnly)
            Assert.Contains("InternalProbe", displayNames all)
            // Imported F# internal entities may be labelled private by FCS; the
            // behavioral contract here is the explicit opt-in, not that label.
            Assert.True((Set.ofList (displayNames publicOnly)).IsSubsetOf(Set.ofList (displayNames all)))
        }

    [<Fact>]
    member _.``NugetMembers preserves imported CLR accessibility and generic constraints``() : Task =
        task {
            Assert.True((fx.BuildExitCode = 0), $"Fixture build failed (exit {fx.BuildExitCode}):\n{fx.BuildLog}")
            let bridge = FcsBridge()

            let! publicSurface = bridge.NugetMembers(metadataArgs fx.ConsumerFsproj false)
            Assert.Equal("ok", publicSurface["status"].GetValue<string>())
            Assert.True((publicSurface["matchedTypes"] :?> JsonArray).Count > 0, "MetadataProbe.Api must match")

            let protectedAbstract = entryNamed publicSurface "ProtectedAbstract"
            Assert.Equal("protected", protectedAbstract["accessibility"].GetValue<string>())
            Assert.True(protectedAbstract["isAbstract"].GetValue<bool>())

            // ECMA-335 metadata preserves the CLR combination that FCS's F# source
            // accessibility model otherwise collapses to `protected`.
            let protectedInternal = entryNamed publicSurface "ProtectedInternal"
            Assert.Equal("protected internal", protectedInternal["accessibility"].GetValue<string>())
            Assert.False(protectedInternal["isAbstract"].GetValue<bool>())

            let echo = entryNamed publicSurface "Echo"
            let echoSignature = echo["signature"].GetValue<string>()
            Assert.False(echo["isAbstract"].GetValue<bool>())
            Assert.Contains("where T : class, new()", echoSignature)

            let genericParameters = echo["genericParameters"] :?> JsonArray
            Assert.Single(genericParameters) |> ignore
            Assert.Equal("T", (genericParameters[0]["name"]).GetValue<string>())

            let constraints =
                (genericParameters[0]["constraints"] :?> JsonArray)
                |> Seq.cast<JsonNode>
                |> Seq.map _.GetValue<string>()
                |> Seq.toArray

            Assert.Equal<string array>([| "class"; "new()" |], constraints)

        }

    [<Theory>]
    [<InlineData(false)>]
    [<InlineData(true)>]
    member _.``NugetMembers resolves mixed CLR overload flags by signature``(includeNonPublic: bool) : Task =
        task {
            Assert.True(fx.BuildExitCode = 0, fx.BuildLog)
            let! result = FcsBridge().NugetMembers(metadataArgs fx.ConsumerFsproj includeNonPublic)
            Assert.Equal("ok", result["status"].GetValue<string>())

            let flags name =
                let rows = entries result |> List.filter (fun row -> row["name"].GetValue<string>() = name)
                Assert.Equal(2, rows.Length)
                rows
                |> List.map (fun row ->
                    row["signature"].GetValue<string>(),
                    (row["accessibility"].GetValue<string>(), row["isAbstract"].GetValue<bool>()))
                |> Map.ofList

            Assert.Equal<Map<string, string * bool>>(
                Map.ofList [
                    "Mixed(value: Microsoft.FSharp.Core.int) -> Microsoft.FSharp.Core.int", ("public", false)
                    "Mixed(value: Microsoft.FSharp.Core.string) -> Microsoft.FSharp.Core.string", ("public", true) ],
                flags "Mixed")
            Assert.Equal<Map<string, string * bool>>(
                Map.ofList [
                    "Access(value: Microsoft.FSharp.Core.int) -> Microsoft.FSharp.Core.int", ("protected", false)
                    "Access(value: Microsoft.FSharp.Core.string) -> Microsoft.FSharp.Core.string", ("protected internal", false) ],
                flags "Access")

            let genericRows = entries result |> List.filter (fun row -> row["name"].GetValue<string>() = "Generic")
            Assert.Equal(2, genericRows.Length)
            let genericFlags =
                genericRows
                |> List.map (fun row -> row["genericParameters"].AsArray().Count, row["isAbstract"].GetValue<bool>())
                |> List.sort
            Assert.Equal<(int * bool) list>([ (1, false); (2, true) ], genericFlags)

            for name, concreteParameter in
                [ "Shape", "Microsoft.FSharp.Core.int Microsoft.FSharp.Core.array"
                  "Reference", "byref<Microsoft.FSharp.Core.int>"
                  "Container", "List<Microsoft.FSharp.Core.int>" ] do
                let rows = flags name
                Assert.True((rows.Count = 2), $"Expected 2 {name} rows: {rows}")
                for KeyValue(signature, (_, isAbstract)) in rows do
                    Assert.True((isAbstract = not (signature.Contains $"{concreteParameter})")), $"Unexpected abstract={isAbstract}: {signature}; concrete parameter: {concreteParameter}")
        }

    [<Theory>]
    [<InlineData(false)>]
    [<InlineData(true)>]
    member _.``NugetMembers preserves virtual property flags across generic owner collisions``(includeNonPublic: bool) : Task =
        task {
            Assert.True(fx.BuildExitCode = 0, fx.BuildLog)
            let args = { metadataArgs fx.ConsumerFsproj includeNonPublic with typeName = "MetadataProbe.Owner" }
            let! result = FcsBridge().NugetMembers(args)
            Assert.Equal("ok", result["status"].GetValue<string>())

            for name in [ "Concrete"; "Result" ] do
                let row = entryNamed result name
                Assert.Equal("property", row["kind"].GetValue<string>())
                Assert.False(row["isAbstract"].GetValue<bool>(), $"Concrete virtual property {name} must not be abstract")

            let shared = entries result |> List.filter (fun row -> row["name"].GetValue<string>() = "Shared")
            Assert.Equal(2, shared.Length)
            Assert.Equal<Set<bool>>(set [ false; true ], shared |> List.map (fun row -> row["isAbstract"].GetValue<bool>()) |> Set.ofList)

            let assemblyPath = Path.Combine(fx.Root, "CSharpProbe", "bin", "Debug", "net10.0", "CSharpProbe.dll")
            let resolve = tryCreateMemberResolver assemblyPath |> Option.defaultWith (fun () -> failwith "Expected fixture metadata")
            Assert.Equal(Some { Accessibility = "public"; IsAbstract = false }, resolve "P:MetadataProbe.Owner.Shared" "MetadataProbe.Owner" "Shared")
            Assert.Equal(Some { Accessibility = "public"; IsAbstract = true }, resolve "P:MetadataProbe.Owner`1.Shared" "MetadataProbe.Owner`1" "Shared")
            Assert.Equal(Some { Accessibility = "public"; IsAbstract = false }, resolve "P:MetadataProbe.Owner`1.Result" "MetadataProbe.Owner`1" "Result")
            Assert.Equal(None, resolve "" "MetadataProbe.Owner" "Shared")
        }

    [<Fact>]
    member _.``Metadata resolver rejects erased CLR distinctions and preserves conservative fallback``() =
        let path = Path.Combine(fx.Root, "MetadataOnly.dll")
        writeMetadataOverloads path
        let resolve = tryCreateMemberResolver path |> Option.defaultWith (fun () -> failwith "Expected readable metadata")
        let lookup signature name = resolve signature "MetadataOnly.Api" name

        Assert.Equal(None, lookup "M:MetadataOnly.Api.ReturnOnly(System.Int32)" "ReturnOnly")
        Assert.Equal(None, lookup "M:MetadataOnly.Api.Modified(System.Int32)" "Modified")
        Assert.Equal(None, lookup "M:MetadataOnly.Api.Unsupported(System.Int32)" "Unsupported")
        Assert.Equal(Some { Accessibility = "public"; IsAbstract = true }, lookup "M:MetadataOnly.Api.Unsupported(System.String)" "Unsupported")
        Assert.Equal(None, lookup "" "Unsupported")
        Assert.Equal(Some { Accessibility = "public"; IsAbstract = false }, lookup "" "Uniform")
        Assert.Equal(Some { Accessibility = "public"; IsAbstract = false }, lookup "M:MetadataOnly.Api.get_Alias(System.Int32)" "get_Alias")
        Assert.Equal(Some { Accessibility = "public"; IsAbstract = true }, lookup "M:MetadataOnly.Api.Alias(System.String)" "Alias")
        Assert.Equal(None, lookup "" "Alias")
        Assert.Equal(None, resolve "" "MetadataOnly.Owner" "Mixed")
        Assert.Equal(None, resolve "" "MetadataOnly.UniformOwner" "Mixed")
        Assert.Equal(Some { Accessibility = "public"; IsAbstract = false }, resolve "M:MetadataOnly.Owner.Mixed(System.Int32)" "MetadataOnly.Owner" "Mixed")
        Assert.Equal(Some { Accessibility = "public"; IsAbstract = true }, resolve "M:MetadataOnly.Owner`1.Mixed(System.Int32)" "MetadataOnly.Owner`1" "Mixed")

    // ─── Issue #191: miss payload through the real tool path ────────────────────
    //
    // These run against the same fixture project, so they exercise the whole chain —
    // EnsureProjectResults -> NugetPackageMap.forProject reading the fixture's own
    // obj/project.assets.json -> match -> miss payload — not just the pure functions.
    //
    // The candidate assertions deliberately target FSharp.Core (a real PACKAGE in the
    // fixture's restore graph) rather than the FieldProbe project reference: SDK 10.0.400
    // emits a `type: "project"` target entry only when `dotnet build` discovers the project
    // from the working directory, and omits it when the project path is passed explicitly —
    // which is how this fixture builds. Package entries are always present.

    [<Fact>]
    member _.``NugetTypes keeps the happy path unchanged and adds no miss fields``() : Task =
        task {
            Assert.True((fx.BuildExitCode = 0), $"Fixture build failed (exit {fx.BuildExitCode}):\n{fx.BuildLog}")
            let bridge = FcsBridge()

            let! result = bridge.NugetTypes(typesArgs fx.ConsumerFsproj "FieldProbe")

            Assert.Equal("ok", result["status"].GetValue<string>())
            Assert.Equal<string list>([ "FieldProbe" ], matchedAssemblies result)
            Assert.Contains("Widget", displayNames result)

            // hint / candidatePackages are additive and must NOT appear when the id resolved.
            Assert.Equal(None, optionalString result "hint")
            Assert.Null(result["candidatePackages"])
        }

    [<Fact>]
    member _.``NugetTypes on an unresolvable packageId returns a hint plus candidates from the restore graph``
        ()
        : Task =
        task {
            Assert.True((fx.BuildExitCode = 0), $"Fixture build failed (exit {fx.BuildExitCode}):\n{fx.BuildLog}")
            let bridge = FcsBridge()

            let! result = bridge.NugetTypes(typesArgs fx.ConsumerFsproj "FSharp.Cor")

            Assert.Equal("ok", result["status"].GetValue<string>())
            Assert.Empty(matchedAssemblies result)

            let hint = optionalString result "hint" |> Option.defaultValue ""
            Assert.Contains("package id", hint)
            Assert.Contains("SimpleName", hint)

            // The map came off the fixture's own obj/project.assets.json, so the near miss is
            // named and the agent self-corrects in one turn instead of falling back to
            // MetadataLoadContext (the #100 field failure). The row carries the assembly names
            // too — that pairing is the whole point of the payload.
            Assert.Contains(("fsharp.core", [ "FSharp.Core" ]), candidateRows result)
        }

    [<Fact>]
    member _.``NugetTypes on a packageId with no relative in the restore graph still explains the distinction``
        ()
        : Task =
        task {
            Assert.True((fx.BuildExitCode = 0), $"Fixture build failed (exit {fx.BuildExitCode}):\n{fx.BuildLog}")
            let bridge = FcsBridge()

            let! result = bridge.NugetTypes(typesArgs fx.ConsumerFsproj "Zzz.Completely.Unrelated")

            Assert.Empty(matchedAssemblies result)
            Assert.Empty(candidateIds result)

            let hint = optionalString result "hint" |> Option.defaultValue ""
            Assert.Contains("package id", hint)
            Assert.Contains("SimpleName", hint)
            Assert.Contains("Orleans.Core.Abstractions.dll", hint)
        }

    [<Fact>]
    member _.``NugetMembers separates a resolved assembly with no such type from an unresolvable packageId``
        ()
        : Task =
        task {
            Assert.True((fx.BuildExitCode = 0), $"Fixture build failed (exit {fx.BuildExitCode}):\n{fx.BuildLog}")
            let bridge = FcsBridge()

            // Assembly resolves, type does not — the hint must point at fcs_nuget_types, not
            // repeat the package-id lecture.
            let! typeMiss =
                bridge.NugetMembers
                    { nugetArgs fx.ConsumerFsproj false with
                        typeName = "NoSuchWidget" }

            Assert.Empty(typeMiss["matchedTypes"] :?> JsonArray)
            let typeHint = optionalString typeMiss "hint" |> Option.defaultValue ""
            Assert.Contains("FieldProbe", typeHint)
            Assert.Contains("fcs_nuget_types", typeHint)
            Assert.Null(typeMiss["candidatePackages"])

            // Package id does not resolve at all — the #100 failure mode gets the map payload.
            let! packageMiss =
                bridge.NugetMembers
                    { nugetArgs fx.ConsumerFsproj false with
                        packageId = "FSharp.Cor" }

            Assert.Empty(packageMiss["matchedTypes"] :?> JsonArray)
            let packageHint = optionalString packageMiss "hint" |> Option.defaultValue ""
            Assert.Contains("SimpleName", packageHint)
            Assert.Contains("fsharp.core", candidateIds packageMiss)
        }
