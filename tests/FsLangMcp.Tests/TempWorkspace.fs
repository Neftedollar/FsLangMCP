module FsLangMcp.Tests.TempWorkspace

open System
open System.Diagnostics
open System.IO
open System.Text.Json.Nodes

/// A temporary directory of small F# projects for one test or class fixture.
type TempWorkspace(name: string) =
    let root = Path.Combine(Path.GetTempPath(), $"fslangmcp_{name}_{Guid.NewGuid():N}")
    do Directory.CreateDirectory root |> ignore

    member _.Root = root
    member _.Path(relative: string) = Path.Combine(root, relative)

    member this.Write(relative: string, content: string) =
        let path = this.Path relative
        Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
        File.WriteAllText(path, content)
        path

    /// `extra` is raw MSBuild XML placed after the Compile items.
    member this.Project(relative: string, sources: string list, ?extra: string) =
        let compile = sources |> List.map (fun source -> $"    <Compile Include=\"{source}\" />") |> String.concat "\n"

        this.Write(
            relative,
            $"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
  <ItemGroup>
{compile}
  </ItemGroup>
  {defaultArg extra ""}
</Project>
"""
        )

    member this.Solution(relative: string, projects: string list) =
        let members = projects |> List.map (fun project -> $"  <Project Path=\"{project}\" />") |> String.concat "\n"
        this.Write(relative, $"<Solution>\n{members}\n</Solution>\n")

    /// `check` answers "unknown" for unrestored projects. Retries cover NuGet/MSBuild
    /// contention with test classes that build in parallel.
    member _.Restore(target: string) =
        let restoreOnce () =
            let startInfo =
                ProcessStartInfo("dotnet", $"restore \"{target}\" --disable-build-servers -nologo")

            startInfo.RedirectStandardOutput <- true
            startInfo.RedirectStandardError <- true
            startInfo.Environment["MSBUILDDISABLENODEREUSE"] <- "1"
            use child = Process.Start startInfo
            let error = child.StandardError.ReadToEndAsync()
            let output = child.StandardOutput.ReadToEnd()
            child.WaitForExit()
            child.ExitCode, output + error.Result

        let rec attempt remaining =
            match restoreOnce () with
            | 0, _ -> ()
            | _, _ when remaining > 1 ->
                Threading.Thread.Sleep 1000
                attempt (remaining - 1)
            | exitCode, log -> failwith $"restore of {target} failed (exit {exitCode}):\n{log}"

        attempt 3

    interface IDisposable with
        member _.Dispose() =
            try
                Directory.Delete(root, true)
            with
            | :? IOException
            | :? UnauthorizedAccessException -> ()

let text (node: JsonNode) (key: string) = node[key].GetValue<string>()
let flag (node: JsonNode) (key: string) = node[key].GetValue<bool>()
let number (node: JsonNode) (key: string) = node[key].GetValue<int>()
let items (node: JsonNode) (key: string) = node[key].AsArray() |> Seq.toArray
