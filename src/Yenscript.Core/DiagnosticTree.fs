namespace Yenscript.Core

open System.Text.RegularExpressions

/// Error dependency trees inferred from compiler diagnostics and the source
/// around each diagnostic. Existing Diagnostic records remain unchanged; every
/// node gets a stable id and a Root/Cascading/Independent classification.
module DiagnosticTree =
    type DiagnosticId = int

    type Dependency =
        | RootCause
        | RootCause2
        | Cascading of DiagnosticId
        | Independent

    type Node =
        { Id: DiagnosticId
          Diagnostic: Diagnostic
          Dependency: Dependency
          Children: Node list }

    type Tree = { Roots: Node list }

    type private MutableNode =
        { Id: DiagnosticId
          Diagnostic: Diagnostic
          mutable Dependency: Dependency
          Children: ResizeArray<MutableNode> }

    let private splitLines (source: string) =
        source.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')

    let private lineAt (lines: string[]) line =
        if line >= 1 && line <= lines.Length then
            lines.[line - 1]
        else
            ""

    let private declarationName (line: string) =
        let patterns =
            [ @"\b(?:const|var)\s+([A-Za-z_][A-Za-z0-9_]*)"
              @"\bfn\s+([A-Za-z_][A-Za-z0-9_]*)"
              @"\brecord\s+([A-Za-z_][A-Za-z0-9_]*)"
              @"\benum\s+([A-Za-z_][A-Za-z0-9_]*)" ]

        patterns
        |> List.tryPick (fun pattern ->
            let matched = Regex.Match(line, pattern)

            if matched.Success then
                Some matched.Groups.[1].Value
            else
                None)

    let private messageNames (message: string) =
        let names = ResizeArray<string>()

        let addMatches pattern =
            for matched in Regex.Matches(message, pattern) do
                names.Add(matched.Groups.[1].Value)

        addMatches @"Unknown type:\s*([A-Za-z_][A-Za-z0-9_]*)"
        addMatches @"Unknown variable '([^']+)'"
        addMatches @"Unknown function '([^']+)'"
        addMatches @"Unknown package alias:\s*([A-Za-z_][A-Za-z0-9_]*)"
        addMatches @"Unknown package type:\s*([A-Za-z_][A-Za-z0-9_]*)"
        addMatches @"Type is not imported from package '[^']+':\s*([A-Za-z_][A-Za-z0-9_]*)"
        addMatches @"'([A-Za-z_][A-Za-z0-9_]*)'"
        names |> Seq.distinct |> Seq.toList

    let private statementAt (source: string) (position: Position) =
        let lines = splitLines source
        let mutable offset = 0

        for line in 0 .. (max 0 (min lines.Length (position.Line - 1)) - 1) do
            offset <- offset + lines.[line].Length + 1

        let cursor = min source.Length (offset + max 0 (position.Column - 1))
        let mutable start = cursor

        while (start > 0
               && source.[start - 1] <> ';'
               && source.[start - 1] <> '{'
               && source.[start - 1] <> '}') do
            start <- start - 1

        let mutable finish = cursor

        while (finish < source.Length
               && source.[finish] <> ';'
               && source.[finish] <> '{'
               && source.[finish] <> '}') do
            finish <- finish + 1

        if finish < source.Length then
            finish <- finish + 1

        source.Substring(start, finish - start)

    let private mentions (snippet: string) name =
        Regex.IsMatch(snippet, @"\b" + Regex.Escape(name) + @"\b")

    let build (source: string) (diagnostics: Diagnostic list) : Tree =
        let lines = splitLines source
        let nodes = ResizeArray<MutableNode>()
        let nodeById = System.Collections.Generic.Dictionary<int, MutableNode>()

        let poisoned =
            System.Collections.Generic.Dictionary<string, int>(System.StringComparer.Ordinal)

        let roots = ResizeArray<MutableNode>()
        let mutable nextId = 0

        let poison name ownerId =
            if not (System.String.IsNullOrWhiteSpace name) then
                poisoned.[name] <- ownerId

        let tryPoisoned names snippet =
            names
            |> List.tryPick (fun name ->
                match poisoned.TryGetValue name with
                | true, ownerId -> Some ownerId
                | _ -> None)
            |> Option.orElseWith (fun () ->
                poisoned
                |> Seq.tryPick (fun pair -> if mentions snippet pair.Key then Some pair.Value else None))

        for diagnostic in diagnostics do
            let line = lineAt lines diagnostic.Position.Line
            let snippet = statementAt source diagnostic.Position

            let declaredName =
                declarationName snippet |> Option.orElseWith (fun () -> declarationName line)

            let names = messageNames diagnostic.Message
            let parentId = tryPoisoned names snippet

            let node =
                { Id = nextId
                  Diagnostic = diagnostic
                  Dependency = RootCause
                  Children = ResizeArray<MutableNode>() }

            nextId <- nextId + 1

            match parentId with
            | Some ownerId when nodeById.ContainsKey ownerId ->
                node.Dependency <- Cascading ownerId
                nodeById.[ownerId].Children.Add node
            | _ -> roots.Add node

            nodes.Add node
            nodeById.[node.Id] <- node

            for name in names do
                poison name node.Id

            match declaredName with
            | Some name -> poison name node.Id
            | None -> ()

        for index, root in roots |> Seq.indexed do
            if index = 0 then
                root.Dependency <- RootCause
            elif root.Children.Count > 0 then
                root.Dependency <- RootCause2
            else
                root.Dependency <- Independent

        let rec freeze (node: MutableNode) : Node =
            { Id = node.Id
              Diagnostic = node.Diagnostic
              Dependency = node.Dependency
              Children = node.Children |> Seq.map freeze |> List.ofSeq }

        { Roots = roots |> Seq.map freeze |> List.ofSeq }

    let buildFromSeq (source: string) (diagnostics: seq<Diagnostic>) = build source (List.ofSeq diagnostics)
