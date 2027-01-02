namespace Yenscript.Core

open FParsec

module Lexer =
    /// Nesting limit shared by the parser and the lowering stage. Measured
    /// process-stack overflow thresholds are much higher (about 550 nested
    /// statements and 1600 nested parentheses on a 1 MiB stack), so this keeps
    /// a wide margin for embedding hosts that compile on smaller stacks.
    [<Literal>]
    let MaxNestingDepth = 256

    /// Per-parse user state; a fresh CharStream is created for every call, so
    /// the mutable counter is never shared between concurrent compilations.
    type ParserState =
        {
            mutable Depth: int
            mutable DepthExceeded: bool
            mutable RangeEndPending: bool
            /// End of the last successfully consumed token, before trailing trivia.
            mutable LastTokenEnd: Yenscript.Core.Position
        }

    let private nestingMessage =
        "Nesting depth exceeds the supported limit of " + string MaxNestingDepth

    // Avoid FParsec.run's general-purpose printf/reflection error formatter.
    // Read the structured error nodes explicitly; never format arbitrary objects.
    let rec private describeErrors (errors: ErrorMessageList) =
        if obj.ReferenceEquals(errors, null) then
            []
        else
            let messages =
                match errors.Head with
                | :? ErrorMessage.Expected as e -> [ "Expected " + e.Label ]
                | :? ErrorMessage.ExpectedString as e -> [ "Expected '" + e.String + "'" ]
                | :? ErrorMessage.ExpectedCaseInsensitiveString as e -> [ "Expected '" + e.CaseInsensitiveString + "'" ]
                | :? ErrorMessage.Unexpected as e -> [ "Unexpected " + e.Label ]
                | :? ErrorMessage.UnexpectedString as e -> [ "Unexpected '" + e.String + "'" ]
                | :? ErrorMessage.UnexpectedCaseInsensitiveString as e ->
                    [ "Unexpected '" + e.CaseInsensitiveString + "'" ]
                | :? ErrorMessage.Message as e -> [ e.String ]
                | :? ErrorMessage.NestedError as e -> describeErrors e.Messages
                | :? ErrorMessage.CompoundError as e ->
                    ("Expected " + e.LabelOfCompound) :: describeErrors e.NestedErrorMessages
                | _ -> []

            messages @ describeErrors errors.Tail

    let runDiagnostic code (parser: Parser<'a, ParserState>) (source: string) : Result<'a, Diagnostic list> =
        use stream = new CharStream<ParserState>(source, 0, source.Length, 0L)

        stream.UserState <-
            { Depth = 0
              DepthExceeded = false
              RangeEndPending = false
              LastTokenEnd = { Line = 1; Column = 1 } }

        let reply = parser stream

        if reply.Status = ReplyStatus.Ok then
            Result.Ok reply.Result
        else
            // Backtracked alternatives merge expected-token errors and can hide
            // the real cause; the state flag makes the limit authoritative.
            let messages =
                if stream.UserState.DepthExceeded then
                    [ nestingMessage ]
                else
                    let filtered =
                        describeErrors reply.Error
                        |> List.filter (fun message -> message <> "Expected '//'" && message <> "Expected '/*'")
                        |> List.distinct

                    let prioritized =
                        [ "Expected ';'"
                          "Expected ')'"
                          "Expected ']'"
                          "Expected '}'"
                          "Expected ':'"
                          "Expected ','"
                          "Expected '='" ]
                        |> List.tryFind (fun expected -> List.contains expected filtered)

                    match prioritized with
                    | Some expected -> [ expected ]
                    | None -> filtered

            let message =
                if List.isEmpty messages then
                    "Invalid syntax"
                else
                    String.concat "; " messages

            let currentPosition: Yenscript.Core.Position =
                { Line = int stream.Position.Line
                  Column = int stream.Position.Column }

            let position: Yenscript.Core.Position =
                let expectedSeparator =
                    [ "Expected ';'"
                      "Expected ')'"
                      "Expected ']'"
                      "Expected '}'"
                      "Expected ':'"
                      "Expected ','"
                      "Expected '='" ]
                    |> List.exists (fun expected -> List.contains expected messages)

                if expectedSeparator then
                    stream.UserState.LastTokenEnd
                else
                    currentPosition

            Result.Error
                [ { Severity = Severity.Error
                    Code = code
                    Message = message
                    Position = position
                    EndPosition = None
                    File = None } ]

    /// Tracks nesting for recursive parsers. The depth is restored after the
    /// inner parser returns, on success and on failure, so backtracking cannot
    /// leak state. Exceeding the limit is a normal parse error, not a crash.
    let nested (parser: Parser<'a, ParserState>) : Parser<'a, ParserState> =
        fun stream ->
            let state = stream.UserState
            state.Depth <- state.Depth + 1

            if state.Depth > MaxNestingDepth then
                state.Depth <- state.Depth - 1
                state.DepthExceeded <- true

                Reply(Error, messageError nestingMessage)
            else
                let reply = parser stream
                state.Depth <- state.Depth - 1
                reply

    let whitespace: Parser<unit, ParserState> =
        skipMany (
            skipMany1Satisfy System.Char.IsWhiteSpace
            <|> (pstring "//" >>. skipRestOfLine true)
            <|> (pstring "/*" >>. skipCharsTillString "*/" true System.Int32.MaxValue)
        )

    let private recordTokenEnd: Parser<unit, ParserState> =
        getPosition
        >>= fun finish ->
            getUserState
            >>= fun state ->
                state.LastTokenEnd <-
                    { Line = int finish.Line
                      Column = int finish.Column }

                preturn ()

    let lexeme p = p .>> recordTokenEnd .>> whitespace
    let symbol s = lexeme (pstring s)

    let identifier: Parser<string, ParserState> =
        lexeme (
            many1Satisfy2L
                (fun c -> System.Char.IsLetter c || c = '_')
                (fun c -> System.Char.IsLetterOrDigit c || c = '_')
                "identifier"
        )

    let keyword s =
        lexeme (
            attempt (
                pstring s
                .>> notFollowedBy (satisfy (fun c -> System.Char.IsLetterOrDigit c || c = '_'))
            )
        )

    let escapedChar: Parser<char, ParserState> =
        pchar '\\' >>. anyOf "\"\\nrt"
        |>> function
            | 'n' -> '\n'
            | 'r' -> '\r'
            | 't' -> '\t'
            | c -> c

    let private isHexDigit c =
        (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')

    let private hexValue c =
        if c >= '0' && c <= '9' then int c - int '0'
        elif c >= 'a' && c <= 'f' then int c - int 'a' + 10
        else int c - int 'A' + 10

    let private hexDigits count =
        manyMinMaxSatisfy count count isHexDigit
        |>> fun digits -> digits |> Seq.fold (fun value c -> value * 16 + hexValue c) 0

    let private unicodeEscape: Parser<string, ParserState> =
        pchar 'u' >>. hexDigits 4
        >>= fun first ->
            if first >= 0xD800 && first <= 0xDBFF then
                pstring "\\u" >>. hexDigits 4
                >>= fun second ->
                    if second >= 0xDC00 && second <= 0xDFFF then
                        let codePoint = 0x10000 + ((first - 0xD800) <<< 10) + (second - 0xDC00)
                        preturn (System.Char.ConvertFromUtf32 codePoint)
                    else
                        fail "invalid Unicode surrogate pair"
            elif first >= 0xDC00 && first <= 0xDFFF then
                fail "unpaired Unicode low surrogate"
            else
                preturn (System.Char.ConvertFromUtf32 first)

    let escapedString: Parser<string, ParserState> =
        pchar '\\'
        >>. choice
                [ anyOf "\"\\nrt"
                  |>> function
                      | 'n' -> "\n"
                      | 'r' -> "\r"
                      | 't' -> "\t"
                      | c -> string c
                  pchar 'x' >>. hexDigits 2 |>> System.Char.ConvertFromUtf32
                  unicodeEscape ]

    let private stringChunk: Parser<string, ParserState> =
        escapedString
        <|> (satisfy (fun c -> c <> '"' && c <> '\\' && c <> '\n' && c <> '\r') |>> string)

    let stringLiteral: Parser<string, ParserState> =
        lexeme (between (pchar '"') (pchar '"') (many stringChunk |>> String.concat ""))
