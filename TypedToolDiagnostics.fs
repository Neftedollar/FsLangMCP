module internal FsLangMcp.TypedToolDiagnostics

open System
open System.IO
open System.Reflection
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open System.Xml.Linq
open FsMcp.Core
open FsMcp.Server
open ModelContextProtocol

let private property name (element: JsonElement) =
    if element.ValueKind <> JsonValueKind.Object then None
    else
        match element.TryGetProperty(name: string) with
        | true, value -> Some value
        | _ -> None

let private propertySummaries =
    lazy
        let path = Path.ChangeExtension(Assembly.GetExecutingAssembly().Location, ".xml")

        if not (File.Exists path) then
            Map.empty
        else
            let documentation = XDocument.Load path

            documentation.Descendants(XName.Get "member")
            |> Seq.choose (fun memberDoc ->
                match Option.ofObj (memberDoc.Attribute(XName.Get "name")),
                      Option.ofObj (memberDoc.Element(XName.Get "summary")) with
                | Some name, Some summary when name.Value.StartsWith("P:", StringComparison.Ordinal) ->
                    let description = Regex.Replace(summary.Value, @"\s+", " ").Trim()
                    if description.Length = 0 then None else Some(name.Value, description)
                | Some _, Some _
                | Some _, None
                | None, _ -> None)
            |> Map.ofSeq

let private describeInput (argsType: Type) (definition: ToolDefinition) =
    match definition.InputSchema, Option.ofObj argsType.FullName with
    | Some schema, Some typeName ->
        match property "properties" schema with
        | Some properties when properties.ValueKind = JsonValueKind.Object ->
            // CLR reflection represents nested F# types with '+', but XML IDs use '.'.
            let xmlTypeName = typeName.Replace('+', '.')

            let descriptions =
                properties.EnumerateObject()
                |> Seq.choose (fun field ->
                    if field.Value.ValueKind <> JsonValueKind.Object then None
                    else
                        propertySummaries.Value
                        |> Map.tryFind $"P:{xmlTypeName}.{field.Name}"
                        |> Option.map (fun description -> field.Name, description))
                |> Seq.toArray

            if descriptions.Length = 0 then definition
            else
                let enriched = JsonNode.Parse(schema.GetRawText()).AsObject()
                let fields = enriched["properties"].AsObject()

                for name, description in descriptions do
                    fields[name].AsObject()["description"] <- JsonValue.Create description

                { definition with InputSchema = Some(JsonSerializer.SerializeToElement(enriched)) }
        | Some _
        | None -> definition
    | Some _, None
    | None, _ -> definition

let private strings (element: JsonElement) =
    if element.ValueKind <> JsonValueKind.Array then Seq.empty
    else
        element.EnumerateArray()
        |> Seq.choose (fun item ->
            if item.ValueKind = JsonValueKind.String then Some(item.GetString()) else None)

let private safeName (name: string) =
    // Show a short identifier, never a control character, path, or a long user key.
    name.Length > 0 && name.Length <= 32
    && (Char.IsAsciiLetter(name[0]) || name[0] = '_')
    && (name |> Seq.forall (fun c -> Char.IsAsciiLetterOrDigit(c) || c = '_'))

let private fieldList label count (names: seq<string>) =
    let candidates = names |> Seq.truncate (count + 1) |> Seq.toArray
    let visible = candidates |> Array.truncate count
    if visible.Length = 0 then None
    else
        let suffix = if candidates.Length > count then ", …" else ""
        let joined = String.concat ", " visible
        Some $"{label}: {joined}{suffix}."

let private compatibleJsonType schema actual =
    match schema with
    | "string" -> actual = JsonValueKind.String
    | "integer"
    | "number" -> actual = JsonValueKind.Number
    | "boolean" -> actual = JsonValueKind.True || actual = JsonValueKind.False
    | "object" -> actual = JsonValueKind.Object
    | "array" -> actual = JsonValueKind.Array
    | "null" -> actual = JsonValueKind.Null
    | _ -> true

let private incompatibleType (schema: JsonElement) (value: JsonElement) =
    match property "type" schema with
    | Some definition when definition.ValueKind = JsonValueKind.String ->
        not (compatibleJsonType (definition.GetString()) value.ValueKind)
    | Some definition when definition.ValueKind = JsonValueKind.Array ->
        let accepted = strings definition |> Seq.toArray
        accepted.Length > 0 && not (accepted |> Array.exists (fun kind -> compatibleJsonType kind value.ValueKind))
    | _ -> false

let private decorate (definition: ToolDefinition) =
    match definition.InputSchema with
    | None -> definition
    | Some schema ->
        let properties =
            match property "properties" schema with
            | Some fields when fields.ValueKind = JsonValueKind.Object ->
                fields.EnumerateObject() |> Seq.map (fun item -> item.Name, item.Value) |> Seq.toArray
            | _ -> [||]
        let required = property "required" schema |> Option.map (strings >> Seq.toArray) |> Option.defaultValue [||]
        let allowed = properties |> Array.map fst |> Array.filter safeName |> Array.sort
        let missingRequired arguments name =
            match Map.tryFind name arguments with
            | Some (value: JsonElement) ->
                value.ValueKind = JsonValueKind.Null || value.ValueKind = JsonValueKind.Undefined
            | None -> true

        { definition with
            Handler = fun arguments cancellationToken ->
                task {
                    try
                        return! definition.Handler arguments cancellationToken
                    with :? McpProtocolException as error when
                        error.ErrorCode = McpErrorCode.InvalidParams
                        && error.Message = "Invalid tool arguments." ->
                        let missing = required |> Array.filter (fun name -> safeName name && missingRequired arguments name)
                        let unknown = ResizeArray<string>()
                        let incompatible = ResizeArray<string>()
                        // FsMcp's required-name precheck is exact; its deserializer recognizes
                        // accepted aliases case-insensitively. Report unknown names accordingly.
                        for KeyValue(name, value) in arguments do
                            if safeName name then
                                match properties |> Array.tryFind (fun (known, _) ->
                                    String.Equals(known, name, StringComparison.OrdinalIgnoreCase)) with
                                | None when unknown.Count < 5 -> unknown.Add(name)
                                | Some (canonical, field) when
                                    missing.Length = 0 && incompatible.Count < 5 && incompatibleType field value ->
                                    incompatible.Add(canonical)
                                | _ -> ()
                        let details =
                            [ fieldList "Missing required fields" 4 missing
                              fieldList "Unknown fields" 4 unknown
                              fieldList "Fields with incompatible JSON types" 4 (incompatible |> Seq.distinct)
                              fieldList "Allowed fields" 6 allowed ]
                            |> List.choose id
                            |> String.concat " "
                        let message =
                            if String.IsNullOrEmpty(details) then error.Message
                            else $"{error.Message} {details} See tools/list for the complete input schema."
                        return raise (McpProtocolException(message, error.ErrorCode))
                } }

/// Keep FsMcp's binding semantics while adding input help and pre-handler InvalidParams details.
let define<'TArgs> name description handler =
    TypedTool.define<'TArgs> name description handler
    |> Result.map (fun definition -> definition |> decorate |> describeInput typeof<'TArgs>)
