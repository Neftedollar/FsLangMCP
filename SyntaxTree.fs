module internal FsLangMcp.SyntaxTree

open System.Runtime.CompilerServices
open System.Runtime.ExceptionServices
open System.Threading
open FSharp.Compiler.Syntax

// ParsedInput.fold recurses once per nested node without a stack guard. A long operator
// chain or many sequential `let`s in one function nest that deep in source that compiles
// fine, and a stack overflow ends the whole server: no handler can catch it.
[<Literal>]
let private StackSize = 268_435_456 // 256 MiB of address space; pages are committed as used

/// ParsedInput.fold for source of any nesting depth. Past the capacity of the large stack
/// it raises InsufficientExecutionStackException, which callers can handle.
let fold (folder: 'State -> SyntaxVisitorPath -> SyntaxNode -> 'State) (state: 'State) (input: ParsedInput) : 'State =
    let guarded state path node =
        RuntimeHelpers.EnsureSufficientExecutionStack()
        folder state path node

    let result = StrongBox<Result<'State, ExceptionDispatchInfo>>()

    let run () =
        result.Value <-
            try
                Ok(ParsedInput.fold guarded state input)
            with ex ->
                Error(ExceptionDispatchInfo.Capture ex)

    let worker = Thread(run, StackSize, IsBackground = true, Name = "fslangmcp-syntax-tree")
    worker.Start()
    worker.Join()

    match result.Value with
    | Ok state -> state
    | Error failure ->
        failure.Throw()
        state
