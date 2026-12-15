module FsLangMcp.MetadataAccessibility

open System
open System.Collections.Generic
open System.Collections.Immutable
open System.IO
open System.Reflection
open System.Reflection.Metadata
open System.Reflection.PortableExecutable

type internal MemberMetadata =
    { Accessibility: string
      IsAbstract: bool }

// XML documentation IDs are a compiler-provided identity even without an XML
// documentation file. Keep unsupported CLR distinctions (notably modifiers) in
// the index as blockers: dropping them could make another overload look unique.
type private DocumentationType =
    { Name: string option
      IsExact: bool }

let private documentationType name = { Name = Some name; IsExact = true }
let private unsupportedType = { Name = None; IsExact = false }

let private qualifyName ns name =
    if String.IsNullOrEmpty ns then name else $"{ns}.{name}"

let rec private definitionName (reader: MetadataReader) (handle: TypeDefinitionHandle) =
    let definition = reader.GetTypeDefinition handle
    let ownName = reader.GetString definition.Name
    let parent = definition.GetDeclaringType()

    if parent.IsNil then
        qualifyName (reader.GetString definition.Namespace) ownName
    else
        $"{definitionName reader parent}.{ownName}"

let rec private referenceName (reader: MetadataReader) (handle: TypeReferenceHandle) =
    let reference = reader.GetTypeReference handle
    let ownName = reader.GetString reference.Name

    if reference.ResolutionScope.Kind = HandleKind.TypeReference then
        $"{referenceName reader (TypeReferenceHandle.op_Explicit reference.ResolutionScope)}.{ownName}"
    else
        qualifyName (reader.GetString reference.Namespace) ownName

type private DocumentationTypeProvider() =
    let suffix ending typ = { typ with Name = typ.Name |> Option.map (fun name -> name + ending) }

    interface ISignatureTypeProvider<DocumentationType, unit> with
        member _.GetPrimitiveType code =
            match code with
            | PrimitiveTypeCode.Void -> documentationType "System.Void"
            | PrimitiveTypeCode.Boolean -> documentationType "System.Boolean"
            | PrimitiveTypeCode.Char -> documentationType "System.Char"
            | PrimitiveTypeCode.SByte -> documentationType "System.SByte"
            | PrimitiveTypeCode.Byte -> documentationType "System.Byte"
            | PrimitiveTypeCode.Int16 -> documentationType "System.Int16"
            | PrimitiveTypeCode.UInt16 -> documentationType "System.UInt16"
            | PrimitiveTypeCode.Int32 -> documentationType "System.Int32"
            | PrimitiveTypeCode.UInt32 -> documentationType "System.UInt32"
            | PrimitiveTypeCode.Int64 -> documentationType "System.Int64"
            | PrimitiveTypeCode.UInt64 -> documentationType "System.UInt64"
            | PrimitiveTypeCode.Single -> documentationType "System.Single"
            | PrimitiveTypeCode.Double -> documentationType "System.Double"
            | PrimitiveTypeCode.String -> documentationType "System.String"
            | PrimitiveTypeCode.Object -> documentationType "System.Object"
            | PrimitiveTypeCode.IntPtr -> documentationType "System.IntPtr"
            | PrimitiveTypeCode.UIntPtr -> documentationType "System.UIntPtr"
            | PrimitiveTypeCode.TypedReference -> documentationType "System.TypedReference"
            | _ -> unsupportedType // Unknown future primitive encodings cannot be identified safely.
        member _.GetTypeFromDefinition(reader, handle, _) = documentationType (definitionName reader handle)
        member _.GetTypeFromReference(reader, handle, _) = documentationType (referenceName reader handle)
        member this.GetTypeFromSpecification(reader, context, handle, _) =
            reader.GetTypeSpecification(handle).DecodeSignature(this, context)
        member _.GetGenericMethodParameter(_, index) = documentationType $"``{index}"
        member _.GetGenericTypeParameter(_, index) = documentationType $"`{index}"
        member _.GetSZArrayType typ = suffix "[]" typ
        member _.GetByReferenceType typ = suffix "@" typ
        member _.GetPointerType typ = suffix "*" typ
        member _.GetArrayType(typ, shape) =
            // Only the standard unbounded CLI rectangular array has this XML ID.
            if shape.Sizes.IsEmpty && (shape.LowerBounds |> Seq.forall ((=) 0)) then
                let dimensions = String.concat "," (Array.create shape.Rank "0:")
                suffix $"[{dimensions}]" typ
            else
                unsupportedType
        member _.GetGenericInstantiation(typ, arguments: ImmutableArray<DocumentationType>) =
            match typ.Name with
            | Some name when arguments |> Seq.forall (fun arg -> arg.Name.IsSome) ->
                let arityStart = name.IndexOf('`')
                // Nested generic instantiations need per-owner argument partitioning;
                // leave those to the unanimous fallback rather than flattening owners.
                if arityStart > 0 && name.IndexOf('.', arityStart) < 0 then
                    let args = arguments |> Seq.choose _.Name |> String.concat ","
                    { Name = Some $"{name.Substring(0, arityStart)}{{{args}}}"
                      IsExact = typ.IsExact && (arguments |> Seq.forall _.IsExact) }
                else
                    unsupportedType
            | _ -> unsupportedType // A component cannot be represented by a supported XML ID.
        member _.GetModifiedType(_, typ, _) = { typ with IsExact = false }
        member _.GetPinnedType typ = { typ with IsExact = false }
        member _.GetFunctionPointerType _ = unsupportedType

let private tryMethodDocumentationId (reader: MetadataReader) typeName (methodDefinition: MethodDefinition) =
    let signature = methodDefinition.DecodeSignature(DocumentationTypeProvider(), ())

    if signature.ParameterTypes |> Seq.exists (fun typ -> typ.Name.IsNone) then
        None
    else
        let name = reader.GetString(methodDefinition.Name).Replace('.', '#')
        let genericArity = if signature.GenericParameterCount = 0 then "" else $"``{signature.GenericParameterCount}"
        let parameters = signature.ParameterTypes |> Seq.choose _.Name |> String.concat ","
        let parameterList = if signature.ParameterTypes.IsEmpty then "" else $"({parameters})"
        let id = $"M:{typeName}.{name}{genericArity}{parameterList}"
        let header = signature.Header
        let exact =
            header.CallingConvention = SignatureCallingConvention.Default
            && signature.ReturnType.IsExact
            && (signature.ParameterTypes |> Seq.forall _.IsExact)
        // Conversion IDs include a return type. Other return-only overloads share
        // the same ID and are rejected by the duplicate-key check below.
        if name = "op_Implicit" || name = "op_Explicit" then
            signature.ReturnType.Name |> Option.map (fun result -> $"{id}~{result}", exact)
        else
            Some(id, exact)

/// Normalizes the two spellings used by metadata (`Outer+Inner`, ``Type`1``)
/// and FCS (`Outer.Inner`, sometimes with the arity retained) to one lookup key.
let internal normalizeTypeName (name: string) =
    if String.IsNullOrWhiteSpace name then
        ""
    else
        name.Replace('+', '.').Split('.')
        |> Array.map (fun segment ->
            let arity = segment.LastIndexOf('`')

            if
                arity > 0
                && arity < segment.Length - 1
                && segment.Substring(arity + 1) |> Seq.forall Char.IsDigit
            then
                segment.Substring(0, arity)
            else
                segment)
        |> String.concat "."

let private methodAccessibility (attributes: MethodAttributes) =
    match attributes &&& MethodAttributes.MemberAccessMask with
    | MethodAttributes.Public -> "public"
    | MethodAttributes.FamORAssem -> "protected internal"
    | MethodAttributes.Family -> "protected"
    | MethodAttributes.Assembly -> "internal"
    | MethodAttributes.FamANDAssem -> "private protected"
    | MethodAttributes.Private
    | MethodAttributes.PrivateScope -> "private"
    | _ -> "unknown"

let private methodMetadata (attributes: MethodAttributes) =
    { Accessibility = methodAccessibility attributes
      IsAbstract = (attributes &&& MethodAttributes.Abstract) <> enum 0 }

let private aliases (metadataName: string) =
    seq {
        yield metadataName

        for prefix in [| "get_"; "set_"; "add_"; "remove_" |] do
            if metadataName.StartsWith(prefix, StringComparison.Ordinal) then
                yield metadataName.Substring(prefix.Length)
    }

/// Project-system references often point FCS at `obj/<config>/<tfm>/ref/*.dll`.
/// Reference assemblies intentionally omit internal members, while the sibling
/// implementation under `bin/<config>/<tfm>` retains their real CLR flags.
let internal candidateAssemblyPaths (assemblyPath: string) =
    seq {
        if not (String.IsNullOrWhiteSpace assemblyPath) && File.Exists assemblyPath then
            yield Path.GetFullPath assemblyPath

            try
                let referenceDirectory = DirectoryInfo(Path.GetDirectoryName assemblyPath)

                if
                    (referenceDirectory.Name.Equals("ref", StringComparison.OrdinalIgnoreCase)
                     || referenceDirectory.Name.Equals("refint", StringComparison.OrdinalIgnoreCase))
                    && not (isNull referenceDirectory.Parent)
                    && not (isNull referenceDirectory.Parent.Parent)
                    && not (isNull referenceDirectory.Parent.Parent.Parent)
                    && referenceDirectory.Parent.Parent.Parent.Name.Equals("obj", StringComparison.OrdinalIgnoreCase)
                then
                    let targetFramework = referenceDirectory.Parent.Name
                    let configuration = referenceDirectory.Parent.Parent.Name
                    let projectDirectory = referenceDirectory.Parent.Parent.Parent.Parent

                    if not (isNull projectDirectory) then
                        let implementationPath =
                            Path.Combine(
                                projectDirectory.FullName,
                                "bin",
                                configuration,
                                targetFramework,
                                Path.GetFileName assemblyPath
                            )

                        if File.Exists implementationPath then
                            yield Path.GetFullPath implementationPath
            with _ ->
                ()

            try
                // NuGet reference packs use `<package>/ref/<tfm>/A.dll`; when the
                // package also ships `<package>/lib/<tfm>/A.dll`, the latter retains
                // non-public metadata omitted from the reference assembly.
                let targetFrameworkDirectory = DirectoryInfo(Path.GetDirectoryName assemblyPath)

                if
                    not (isNull targetFrameworkDirectory.Parent)
                    && targetFrameworkDirectory.Parent.Name.Equals("ref", StringComparison.OrdinalIgnoreCase)
                    && not (isNull targetFrameworkDirectory.Parent.Parent)
                then
                    let implementationPath =
                        Path.Combine(
                            targetFrameworkDirectory.Parent.Parent.FullName,
                            "lib",
                            targetFrameworkDirectory.Name,
                            Path.GetFileName assemblyPath
                        )

                    if File.Exists implementationPath then
                        yield Path.GetFullPath implementationPath
            with _ ->
                ()
    }
    |> Seq.distinct
    |> Seq.toArray

/// Reads only ECMA-335 metadata; it does not load the target assembly or execute
/// module initializers. Prefer a unique compiler XML ID, including exact owner,
/// parameter types and method generic arity. Unsupported/ambiguous identities use
/// the legacy unanimous-name fallback, then FCS if the flags disagree.
let internal tryCreateMemberResolver
    (assemblyPath: string)
    : (string -> string -> string -> MemberMetadata option) option =
    try
        if String.IsNullOrWhiteSpace assemblyPath || not (File.Exists assemblyPath) then
            None
        else
            use stream =
                new FileStream(assemblyPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete)

            use peReader = new PEReader(stream, PEStreamOptions.PrefetchMetadata)

            if not peReader.HasMetadata then
                None
            else
                let reader = peReader.GetMetadataReader()
                let entries = Dictionary<string, HashSet<MemberMetadata>>(StringComparer.Ordinal)
                let identities = Dictionary<string, MemberMetadata option>(StringComparer.Ordinal)
                let owners = Dictionary<string, ResizeArray<string>>(StringComparer.Ordinal)

                let add typeName memberName metadata =
                    // Keep owner arity here: normalized names are only for discovery,
                    // not for merging flags from unrelated generic/non-generic types.
                    let key = $"{typeName}\u0000{memberName}"

                    match entries.TryGetValue key with
                    | true, values -> values.Add(metadata) |> ignore
                    | false, _ ->
                        let values = HashSet<MemberMetadata>()
                        values.Add(metadata) |> ignore
                        entries.Add(key, values)

                for typeHandle in reader.TypeDefinitions do
                    let typeDefinition = reader.GetTypeDefinition(typeHandle)
                    let typeName = definitionName reader typeHandle
                    let normalized = normalizeTypeName typeName

                    match owners.TryGetValue normalized with
                    | true, names -> names.Add typeName
                    | false, _ -> owners.Add(normalized, ResizeArray<string>([typeName]))

                    for methodHandle in typeDefinition.GetMethods() do
                        let methodDefinition = reader.GetMethodDefinition(methodHandle)
                        let metadataName = reader.GetString(methodDefinition.Name)
                        let metadata = methodMetadata methodDefinition.Attributes

                        match tryMethodDocumentationId reader typeName methodDefinition with
                        | Some(id, exact) ->
                            if identities.ContainsKey id then
                                identities[id] <- None
                            else
                                identities.Add(id, if exact then Some metadata else None)
                        | None -> () // Unsupported signatures cannot provide an exact identity.

                        for alias in aliases metadataName do
                            add typeName alias metadata

                Some(fun xmlDocSignature typeName memberName ->
                    let unanimousOwner owner =
                        match entries.TryGetValue $"{owner}\u0000{memberName}" with
                        | true, values when values.Count = 1 -> values |> Seq.exactlyOne |> Some
                        | _ -> None // Overloads or accessors on this owner disagree, or the member is absent.

                    let matchesDocumentedOwner owner =
                        if
                            String.IsNullOrEmpty xmlDocSignature
                            || not (xmlDocSignature.StartsWith("M:", StringComparison.Ordinal)
                                    || xmlDocSignature.StartsWith("P:", StringComparison.Ordinal)
                                    || xmlDocSignature.StartsWith("E:", StringComparison.Ordinal))
                        then
                            false
                        else
                            let escapedMember = memberName.Replace('.', '#')
                            let prefix = $"{xmlDocSignature[0]}:{owner}.{escapedMember}"
                            if not (xmlDocSignature.StartsWith(prefix, StringComparison.Ordinal)) then
                                false
                            else
                                let suffix = xmlDocSignature.Substring(prefix.Length)
                                // XML member IDs, not rendered signatures: respect the
                                // boundary so e.g. Property cannot match PropertyOther.
                                suffix.Length = 0
                                || suffix.StartsWith("(", StringComparison.Ordinal)
                                || (xmlDocSignature[0] = 'M'
                                    && (suffix.StartsWith("``", StringComparison.Ordinal)
                                        || suffix.StartsWith("~", StringComparison.Ordinal)))

                    match identities.TryGetValue xmlDocSignature with
                    | true, Some metadata -> Some metadata
                    | _ -> // Missing, unsupported or colliding identity: retain the conservative fallback.
                        match owners.TryGetValue(normalizeTypeName typeName) with
                        | true, names ->
                            match names |> Seq.filter matchesDocumentedOwner |> Seq.toArray with
                            | [| owner |] -> unanimousOwner owner
                            | [||] when names.Count = 1 -> unanimousOwner names[0]
                            | _ -> None // Missing identity or multiple matching owners cannot select one safely.
                        | false, _ -> None)
    with
    | :? BadImageFormatException
    | :? IOException
    | :? UnauthorizedAccessException -> None
