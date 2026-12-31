namespace Yenscript.Core

#nowarn "40"

open FParsec
open Lexer

module Parser =
    let private position (p: FParsec.Position) : Yenscript.Core.Position =
        { Line = int p.Line
          Column = int p.Column }

    let private span start finish : SourceSpan =
        { Start = position start
          End = position finish }

    let private reserved =
        Set.ofList
            [ "using"
              "package"
              "as"
              "from"
              "import"
              "var"
              "const"
              "state"
              "fn"
              "export"
              "return"
              "true"
              "false"
              "null"
              "if"
              "else"
              "while"
              "for"
              "break"
              "continue"
              "defer"
              "orelse"
              "error"
              "switch"
              "enum"
              "variant"
              "unit"
              "within"
              "class"
              "interface" ]

    let private name: Parser<string, ParserState> =
        identifier
        >>= fun value ->
            if reserved.Contains value then
                fail ("reserved keyword: " + value)
            else
                preturn value

    let private typeArguments, private typeArgumentsImpl =
        createParserForwardedToRef<TypeRef list, ParserState> ()

    let private typeRef, private typeRefImpl =
        createParserForwardedToRef<TypeRef, ParserState> ()

    do
        typeRefImpl.Value <-
            (nested (
                (keyword "table" >>. between (symbol "<") (symbol ">") typeRef) |>> TableType
                <|> (keyword "map"
                     >>. between
                             (symbol "<")
                             (symbol ">")
                             (pipe2 typeRef (symbol "," >>. typeRef) (fun keyType valueType -> keyType, valueType))
                     |>> MapType)
                <|> (keyword "set" >>. between (symbol "<") (symbol ">") typeRef |>> SetType)
                <|> (keyword "option" >>. between (symbol "<") (symbol ">") typeRef |>> OptionType)
                <|> (keyword "slice" >>. between (symbol "<") (symbol ">") typeRef |>> SliceType)
                <|> (keyword "result"
                     >>. between
                             (symbol "<")
                             (symbol ">")
                             (pipe2 typeRef (symbol "," >>. typeRef) (fun okType errorType -> okType, errorType))
                     |>> ResultType)
            ))
            <|> (nested (
                pipe2 (sepBy1 name (symbol ".")) (opt typeArguments) (fun path arguments ->
                    match arguments with
                    | Some arguments -> AppliedType(path, arguments)
                    | None -> NamedType path)
            ))

        typeArgumentsImpl.Value <- between (symbol "<") (symbol ">") (sepBy1 typeRef (symbol ","))

    let private typeParameterList =
        opt (between (symbol "<") (symbol ">") (sepBy1 name (symbol ",")))
        |>> Option.defaultValue []

    let private expression, private expressionImpl =
        createParserForwardedToRef<Expr, ParserState> ()

    let private orelseFallback, private orelseFallbackImpl =
        createParserForwardedToRef<Statement list, ParserState> ()

    let private locatedExpr p : Parser<Expr, ParserState> =
        pipe3 getPosition p getPosition (fun start kind finish ->
            { Kind = kind
              Span = span start finish })

    let private arguments =
        nested (between (symbol "(") (symbol ")") (sepBy expression (symbol ",")))

    let private statement, private statementImpl =
        createParserForwardedToRef<Statement, ParserState> ()

    let private floatLiteral: Parser<single, ParserState> =
        let sign = opt (pchar '-')
        let digits = many1Satisfy System.Char.IsDigit
        let fraction = opt (pchar '.' >>. digits)
        let exponent = opt ((anyOf "eE") >>. opt (anyOf "+-") .>>. digits)

        lexeme (
            attempt (
                pipe4 sign digits fraction exponent (fun signPrefix whole frac expo ->
                    let signText =
                        match signPrefix with
                        | Some _ -> "-"
                        | None -> ""

                    let fractionText =
                        match frac with
                        | Some value -> "." + value
                        | None -> ""

                    let exponentText =
                        match expo with
                        | Some(sign, value) ->
                            "e"
                            + (match sign with
                               | Some character -> string character
                               | None -> "")
                            + value
                        | None -> ""

                    (signText + whole + fractionText + exponentText), (frac.IsSome || expo.IsSome))
                >>= fun (text, isFloat) ->
                    if isFloat then
                        preturn (
                            System.Single.Parse(
                                text,
                                System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture
                            )
                        )
                    else
                        fail "not a float literal"
            )
            .>> notFollowedBy (satisfy (fun c -> System.Char.IsLetterOrDigit c || c = '_'))
        )

    let private integerLiteral: Parser<ExprKind, ParserState> =
        lexeme (
            pint64
            >>= fun value ->
                if value >= int64 System.Int32.MinValue && value <= int64 System.Int32.MaxValue then
                    preturn (Integer(int value))
                elif value >= 0L && value <= int64 System.UInt32.MaxValue then
                    preturn (UnsignedInteger(uint32 value))
                else
                    fail "integer literal is outside the int/uint range"
        )

    let private interpolationPart: Parser<InterpolationPart, ParserState> =
        choice
            [ attempt (pstring "{{" >>% LiteralPart "{")
              attempt (pstring "}}" >>% LiteralPart "}")
              (nested (between (pchar '{') (pchar '}') expression) |>> HolePart)
              (many1Satisfy (fun c -> c <> '"' && c <> '\\' && c <> '{' && c <> '}' && c <> '\n' && c <> '\r')
               |>> LiteralPart)
              (escapedChar |>> (string >> LiteralPart)) ]

    let private interpolatedString: Parser<ExprKind, ParserState> =
        lexeme (
            pchar '$' >>. pchar '"' >>. many interpolationPart .>> pchar '"'
            |>> Interpolated
        )

    let private ifExpression: Parser<ExprKind, ParserState> =
        nested (
            pipe3
                (keyword "if" >>. between (symbol "(") (symbol ")") expression)
                expression
                (keyword "else" >>. expression)
                (fun condition thenValue elseValue -> IfExpression(condition, thenValue, elseValue))
        )

    type private SwitchItem<'arm> =
        | CaseArm of Expr list * 'arm * Yenscript.Core.Position
        | DefaultArm of 'arm

    let private switchCaseValue =
        locatedExpr (attempt (symbol "|>" >>. name) |>> PipeVariant) <|> expression

    let private switchItems armParser =
        let item =
            (attempt (keyword "else" >>. symbol "=>" >>. armParser) |>> DefaultArm)
            <|> (pipe3
                getPosition
                (sepBy1 switchCaseValue (symbol ","))
                (symbol "=>" >>. armParser)
                (fun start values arm -> CaseArm(values, arm, position start)))

        many (item .>> opt (symbol ","))

    let private validateSwitchItems items =
        let rec elseLast =
            function
            | [] -> true
            | [ DefaultArm _ ] -> true
            | DefaultArm _ :: _ -> false
            | _ :: rest -> elseLast rest

        let count =
            items
            |> List.sumBy (function
                | DefaultArm _ -> 1
                | _ -> 0)

        if count <= 1 && elseLast items then
            preturn items
        else
            fail "else arm must appear once, last"

    let private toSwitchCases items =
        items
        |> List.choose (function
            | CaseArm(values, arm, start) ->
                Some
                    { Values = values
                      Arm = arm
                      Span = { Start = start; End = start } }
            | _ -> None)

    let private switchExpression: Parser<ExprKind, ParserState> =
        nested (
            pipe2
                (keyword "switch" >>. between (symbol "(") (symbol ")") expression)
                (between (symbol "{") (symbol "}") (switchItems expression >>= validateSwitchItems))
                (fun discriminant items ->
                    let defaultArm =
                        items
                        |> List.tryPick (function
                            | DefaultArm arm -> Some arm
                            | _ -> None)

                    SwitchExpression(discriminant, toSwitchCases items, defaultArm))
        )

    let private lambdaExpression: Parser<ExprKind, ParserState> =
        (pchar '\\')
        >>. sepBy1 (pipe2 (name .>> symbol ":") typeRef (fun n t -> n, t)) (symbol ",")
        .>> symbol "=>"
        .>>. expression
        |>> Lambda

    let private intrinsicArguments: Parser<TypeRef option * string list, ParserState> =
        choice
            [ attempt (symbol "(" >>. symbol ")" >>% (None, []))
              symbol "("
              >>. pipe2
                      typeRef
                      (opt (symbol "," >>. sepBy1 (stringLiteral <|> name) (symbol ",")))
                      (fun t names -> Some t, defaultArg names [])
              .>> symbol ")" ]

    let private intrinsicExpression: Parser<ExprKind, ParserState> =
        pipe2 (symbol "#" >>. name) intrinsicArguments (fun n (t, names) -> Intrinsic(n, t, names))

    let private labeledBlockExpression: Parser<ExprKind, ParserState> =
        pipe2
            (attempt (symbol "#" >>. name .>> symbol ":"))
            (nested (between (symbol "{") (symbol "}") (many statement)))
            (fun label body -> LabeledBlock(label, body))

    let private recordLiteralFields =
        nested (
            between
                (symbol "{")
                (symbol "}")
                (sepEndBy (name .>> symbol ":" .>>. expression) ((symbol ",") <|> (symbol ";")))
        )

    let private genericRecordLiteral: Parser<Expr, ParserState> =
        pipe4
            getPosition
            (name .>>. typeArguments)
            recordLiteralFields
            getPosition
            (fun start (name, arguments) fields finish ->
                let fullSpan = span start finish

                { Kind =
                    TypeApplication(
                        { Kind = RecordLiteral(name, fields)
                          Span = fullSpan },
                        arguments
                    )
                  Span = fullSpan })

    let private atom =
        choice
            [ nested (between (symbol "(") (symbol ")") expression)
              locatedExpr ifExpression
              locatedExpr switchExpression
              locatedExpr lambdaExpression
              locatedExpr labeledBlockExpression
              locatedExpr intrinsicExpression
              locatedExpr interpolatedString
              locatedExpr (stringLiteral |>> ExprKind.Text)
              locatedExpr (keyword "true" >>% Boolean true)
              locatedExpr (keyword "false" >>% Boolean false)
              locatedExpr (floatLiteral |>> ExprKind.Float)
              locatedExpr integerLiteral
              locatedExpr (
                  nested (between (symbol "{") (symbol "}") (sepBy expression (symbol ",")))
                  |>> Table
              )
              attempt genericRecordLiteral
              locatedExpr (
                  nested (
                      attempt (
                          name
                          .>>. between
                              (symbol "{")
                              (symbol "}")
                              (sepEndBy (name .>> symbol ":" .>>. expression) ((symbol ",") <|> (symbol ";")))
                      )
                  )
                  |>> fun (n, fields) -> RecordLiteral(n, fields)
              )
              locatedExpr (name |>> Name) ]

    let private rangeOperator =
        (attempt (symbol "..=" >>% true)) <|> (symbol ".." >>% false)

    let private bracketContent: Parser<Expr -> ExprKind, ParserState> =
        symbol "["
        >>. choice
                [ (attempt (symbol "|>" >>. expression)
                   |>> fun condition receiver -> ColonCall(receiver, "__FilterBy", [ condition ]))
                  (attempt (symbol "..=" >>. expression)
                   |>> fun finalIndex receiver -> RangeSlice(receiver, None, Some finalIndex, true))
                  (attempt (symbol ".." >>. opt expression)
                   |>> fun finalIndex receiver -> RangeSlice(receiver, None, finalIndex, false))
                  (pipe2 expression (opt (rangeOperator .>>. opt expression)) (fun first last receiver ->
                      match last with
                      | Some(inclusive, finalIndex) -> RangeSlice(receiver, Some first, finalIndex, inclusive)
                      | None ->
                          match first.Kind with
                          | Binary((".." | "..=" as op), startIndex, finalIndex) ->
                              let endIndex =
                                  match finalIndex.Kind with
                                  | Name "$range_end" -> None
                                  | _ -> Some finalIndex

                              RangeSlice(receiver, Some startIndex, endIndex, op = "..=")
                          | _ -> ColonCall(receiver, "Get", [ first ]))) ]
        .>> symbol "]"

    let private suffix: Parser<Expr -> Expr, ParserState> =
        choice
            [ pipe2 (attempt (symbol ".?" >>. name)) getPosition (fun n finish receiver ->
                  { Kind = OptionalMember(receiver, n)
                    Span =
                      { Start = receiver.Span.Start
                        End = position finish } })
              pipe2 (attempt (symbol "." >>. name)) getPosition (fun n finish receiver ->
                  { Kind = Member(receiver, n)
                    Span =
                      { Start = receiver.Span.Start
                        End = position finish } })
              pipe3
                  (attempt (symbol "::" >>. typeArguments))
                  arguments
                  getPosition
                  (fun typeArgs args finish (receiver: Expr) ->
                      let applicationSpan =
                          { Start = receiver.Span.Start
                            End = position finish }

                      { Kind =
                          Call(
                              { Kind = TypeApplication(receiver, typeArgs)
                                Span = applicationSpan },
                              args
                          )
                        Span = applicationSpan })
              pipe3 (attempt (symbol ":?" >>. identifier)) arguments getPosition (fun n args finish receiver ->
                  { Kind = OptionalColonCall(receiver, n, args)
                    Span =
                      { Start = receiver.Span.Start
                        End = position finish } })
              pipe3
                  (attempt (symbol ":" >>. identifier .>>. (symbol "::" >>. typeArguments)))
                  arguments
                  getPosition
                  (fun (n, typeArgs) args finish (receiver: Expr) ->
                      let applicationSpan =
                          { Start = receiver.Span.Start
                            End = position finish }

                      let callee: Expr =
                          { Kind = ColonCall(receiver, n, [])
                            Span = applicationSpan }

                      { Kind =
                          Call(
                              { Kind = TypeApplication(callee, typeArgs)
                                Span = applicationSpan },
                              args
                          )
                        Span = applicationSpan })
              pipe3 (symbol ":" >>. identifier) arguments getPosition (fun n args finish receiver ->
                  { Kind = ColonCall(receiver, n, args)
                    Span =
                      { Start = receiver.Span.Start
                        End = position finish } })
              pipe2 bracketContent getPosition (fun makeKind finish receiver ->
                  { Kind = makeKind receiver
                    Span =
                      { Start = receiver.Span.Start
                        End = position finish } })
              pipe2 arguments getPosition (fun args finish receiver ->
                  { Kind = Call(receiver, args)
                    Span =
                      { Start = receiver.Span.Start
                        End = position finish } })
              pipe2 (symbol "!-" >>. name) getPosition (fun aspectName finish receiver ->
                  { Kind = DaoReset(receiver, aspectName)
                    Span =
                      { Start = receiver.Span.Start
                        End = position finish } })
              pipe2
                  (attempt (
                      pstring "?"
                      .>> notFollowedBy (pchar '?')
                      .>> whitespace
                      .>> notFollowedBy (anyOf ".:")
                  ))
                  getPosition
                  (fun _ finish receiver ->
                      { Kind = ErrorPropagation receiver
                        Span =
                          { Start = receiver.Span.Start
                            End = position finish } }) ]

    let private operators = OperatorPrecedenceParser<Expr, unit, ParserState>()

    let private baseTerm =
        pipe2 atom (many suffix) (fun first rest -> List.fold (fun value apply -> apply value) first rest)

    let private rangeEndExpression =
        getPosition
        |>> fun current ->
            let current = position current

            ({ Kind = Name "$range_end"
               Span = { Start = current; End = current } }
            : Expr)

    let private clearRangeEndPending =
        getUserState
        >>= fun state ->
            state.RangeEndPending <- false
            preturn ()

    let private markRangeEndPending =
        getUserState
        >>= fun state ->
            state.RangeEndPending <- true
            preturn ()

    let private rangeEndTerm =
        getUserState
        >>= fun state ->
            if state.RangeEndPending then
                clearRangeEndPending
                >>. (attempt (followedBy (pchar ']') >>. rangeEndExpression) <|> baseTerm)
            else
                baseTerm

    let private pipeline (left: Expr) (right: Expr) : Expr =
        let pipelineSpan =
            { Start = left.Span.Start
              End = right.Span.End }

        match right.Kind with
        | Call(callee, arguments) ->
            { Kind = Call(callee, left :: arguments)
              Span = pipelineSpan }
        | ColonCall(receiver, methodName, arguments) ->
            { Kind = ColonCall(receiver, methodName, left :: arguments)
              Span = pipelineSpan }
        | Name _
        | Lambda _ ->
            { Kind = Call(right, [ left ])
              Span = pipelineSpan }
        | _ ->
            { Kind = Call(right, [ left ])
              Span = pipelineSpan }

    do
        operators.TermParser <- rangeEndTerm

        for op, precedence in
            [ "|>", 1
              "??", 2
              "||", 3
              "&&", 4
              "|", 5
              "^", 6
              "&", 7
              "==", 8
              "!=", 8
              "<=", 9
              ">=", 9
              "!within", 9
              "within", 9
              "..=", 10
              "..", 10
              "<<", 10
              ">>>", 10
              ">>", 10
              "<", 9
              ">", 9
              "+%", 11
              "-%", 11
              "+|", 11
              "-|", 11
              "+", 11
              "-", 11
              "*%", 12
              "*|", 12
              "*", 12
              "/", 12
              "%", 12 ] do
            operators.AddOperator(
                InfixOperator(
                    op,
                    (if op = ".." || op = "..=" then
                         markRangeEndPending >>. whitespace
                     else
                         whitespace),
                    precedence,
                    (if op = "??" then
                         Associativity.Right
                     else
                         Associativity.Left),
                    fun left right ->
                        if op = "|>" then
                            pipeline left right
                        elif op = "??" then
                            { Kind = Coalesce(left, right)
                              Span =
                                { Start = left.Span.Start
                                  End = right.Span.End } }
                        elif op = "!within" then
                            let withinExpr: Expr =
                                { Kind = Binary("within", left, right)
                                  Span =
                                    { Start = left.Span.Start
                                      End = right.Span.End } }

                            { Kind = Unary("!", withinExpr)
                              Span = withinExpr.Span }
                        else
                            { Kind = Binary(op, left, right)
                              Span =
                                { Start = left.Span.Start
                                  End = right.Span.End } }
                )
            )

        operators.AddOperator(
            PrefixOperator(
                "!",
                whitespace,
                13,
                true,
                fun operand ->
                    { Kind = Unary("!", operand)
                      Span = operand.Span }
            )
        )

        operators.AddOperator(
            PrefixOperator(
                "~",
                whitespace,
                13,
                true,
                fun operand ->
                    { Kind = Unary("~", operand)
                      Span = operand.Span }
            )
        )

        // Keep signed integer literals in pint32 (including Int32.MinValue).
        // Prefix negation handles variables and parenthesized expressions.
        operators.AddOperator(
            PrefixOperator(
                "-",
                notFollowedBy digit >>. whitespace,
                13,
                true,
                fun operand ->
                    { Kind = Unary("-", operand)
                      Span = operand.Span }
            )
        )

        let orelseChain =
            operators.ExpressionParser
            .>>. many (pipe2 (keyword "orelse" >>. orelseFallback) getPosition (fun body finish -> body, finish))
            |>> fun (first: Expr, clauses) ->
                clauses
                |> List.fold
                    (fun (left: Expr) (body, finish) ->
                        ({ Kind = OrElseControl(left, body)
                           Span =
                             { Start = left.Span.Start
                               End = position finish } }
                        : Expr))
                    first

        expressionImpl.Value <- orelseChain

    let private locatedStatement p : Parser<Statement, ParserState> =
        pipe3 getPosition (p .>> symbol ";") getPosition (fun start kind finish ->
            { Kind = kind
              Span = span start finish })

    let private variable =
        keyword "var"
        >>. pipe3 (name .>> symbol ":") typeRef (opt (symbol "=" >>. expression)) (fun n t v -> Variable(n, t, v))

    let private constant =
        keyword "const"
        >>. pipe3 (name .>> symbol ":") typeRef (symbol "=" >>. expression) (fun n t v -> Constant(n, t, v))

    let private compoundOperator: Parser<string, ParserState> =
        choice
            [ symbol "+%=" >>% "+%"
              symbol "-%=" >>% "-%"
              symbol "*%=" >>% "*%"
              symbol "+|=" >>% "+|"
              symbol "-|=" >>% "-|"
              symbol "*|=" >>% "*|"
              symbol "+=" >>% "+"
              symbol "-=" >>% "-"
              symbol "*=" >>% "*"
              symbol "/=" >>% "/"
              symbol "%=" >>% "%"
              symbol "&=" >>% "&"
              symbol "|=" >>% "|"
              symbol "^=" >>% "^"
              symbol "<<=" >>% "<<"
              symbol ">>>=" >>% ">>>"
              symbol ">>=" >>% ">>" ]

    let private incrementFromTarget (target: Expr) (operator: string) : Parser<StatementKind, ParserState> =
        match target.Kind with
        | Name _
        | Member _ -> preturn (CompoundAssignment(target, operator, { Kind = Integer 1; Span = target.Span }))
        | _ -> fail "increment target must be a variable or property"

    let private positionedLvalue: Parser<Expr, ParserState> =
        let segment =
            choice
                [ symbol "." >>. pipe2 name getPosition (fun n finish -> Choice1Of2(n, finish))
                  between
                      (symbol "[")
                      (symbol "]")
                      (pipe2 expression getPosition (fun index finish -> Choice2Of2(index, finish))) ]

        pipe3 getPosition (name .>>. many segment) getPosition (fun start (first, segments) finish ->
            let firstExpression: Expr =
                { Kind = Name first
                  Span =
                    { Start = position start
                      End = position finish } }

            segments
            |> List.fold
                (fun (receiver: Expr) segment ->
                    match segment with
                    | Choice1Of2(memberName, memberFinish) ->
                        { Kind = Member(receiver, memberName)
                          Span =
                            { Start = position start
                              End = position memberFinish } }
                    | Choice2Of2(index, indexFinish) ->
                        { Kind = ColonCall(receiver, "Get", [ index ])
                          Span =
                            { Start = position start
                              End = position indexFinish } })
                firstExpression)

    let private postfixIncrement =
        positionedLvalue .>>. (symbol "++" >>% "+" <|> (symbol "--" >>% "-"))
        >>= fun (target, operator) -> incrementFromTarget target operator

    let private lvalueAssignment =
        pipe3 positionedLvalue (choice [ compoundOperator; symbol "=" >>% "=" ]) expression (fun target operator rhs ->
            match target.Kind, operator with
            | ColonCall(receiver, methodName, [ index ]), "=" when
                System.String.Equals(methodName, "Get", System.StringComparison.OrdinalIgnoreCase)
                ->
                ExpressionStatement
                    { Kind = ColonCall(receiver, "Set", [ index; rhs ])
                      Span =
                        { Start = target.Span.Start
                          End = rhs.Span.End } }
            | _, "=" -> Assignment(target, rhs)
            | _ -> CompoundAssignment(target, operator, rhs))

    let private expressionStatement =
        attempt lvalueAssignment
        <|> attempt postfixIncrement
        <|> (expression
             >>= fun value ->
                 let validateTarget =
                     match value.Kind with
                     | Name _
                     | Member _ -> preturn ()
                     | _ -> fail "assignment target must be a variable or property"

                 (compoundOperator .>>. expression
                  >>= fun (operator, rhs) ->
                      match value.Kind with
                      | ColonCall(_, methodName, [ _ ]) when
                          System.String.Equals(methodName, "Get", System.StringComparison.OrdinalIgnoreCase)
                          ->
                          preturn (CompoundAssignment(value, operator, rhs))
                      | _ -> fail "compound assignment target must be a variable, property, or indexed table element")
                 <|> (symbol "=" >>. expression
                      >>= fun rhs ->
                          match value.Kind with
                          | ColonCall(receiver, methodName, [ index ]) when
                              System.String.Equals(methodName, "Get", System.StringComparison.OrdinalIgnoreCase)
                              ->
                              preturn (
                                  ExpressionStatement
                                      { Kind = ColonCall(receiver, "Set", [ index; rhs ])
                                        Span =
                                          { Start = value.Span.Start
                                            End = rhs.Span.End } }
                              )
                          | _ -> validateTarget >>% Assignment(value, rhs))
                 <|> (match value.Kind with
                      | Call _
                      | ColonCall _
                      | ErrorPropagation _
                      | Coalesce _
                      | OrElseControl _
                      | LabeledBlock _ -> preturn (ExpressionStatement value)
                      | _ -> fail "expected assignment or function/method call"))

    let private prefixIncrement =
        (symbol "++" >>% "+" <|> (symbol "--" >>% "-")) .>>. positionedLvalue
        >>= fun (operator, target) -> incrementFromTarget target operator

    let private body = nested (between (symbol "{") (symbol "}") (many statement))

    let private condition = between (symbol "(") (symbol ")") expression

    let private headerStatement parser =
        pipe3 getPosition parser getPosition (fun start kind finish ->
            { Kind = kind
              Span = span start finish })

    let private ifStatement, private ifStatementImpl =
        createParserForwardedToRef<Statement, ParserState> ()

    do
        ifStatementImpl.Value <-
            pipe3
                getPosition
                (keyword "if"
                 >>. pipe3
                     condition
                     body
                     (opt (keyword "else" >>. (body <|> (ifStatement |>> (fun nested -> [ nested ])))))
                     (fun c t e -> If(c, t, defaultArg e [])))
                getPosition
                (fun start kind finish ->
                    { Kind = kind
                      Span = span start finish })

    let private switchStatement =
        keyword "switch"
        >>. pipe2
            condition
            (between (symbol "{") (symbol "}") (switchItems body >>= validateSwitchItems))
            (fun discriminant items ->
                let defaultBody =
                    items
                    |> List.tryPick (function
                        | DefaultArm body -> Some body
                        | _ -> None)

                Switch(discriminant, toSwitchCases items, defaultBody))

    let private forIn =
        pipe3
            getPosition
            (attempt (
                keyword "for"
                >>. symbol "("
                >>. keyword "const"
                >>. pipe4
                    (name .>> symbol ":")
                    typeRef
                    (keyword "in" >>. expression .>> symbol ")")
                    body
                    (fun itemName itemType collection loopBody -> itemName, itemType, collection, loopBody)
            ))
            getPosition
            (fun start (itemName, itemType, collection, loopBody) finish ->
                ForIn(itemName, itemType, collection, loopBody))

    let private rangeFor =
        attempt (
            keyword "for"
            >>. symbol "("
            >>. pipe3
                (name .>> keyword "in")
                (expression
                 >>= fun rangeExpr ->
                     match rangeExpr.Kind with
                     | Binary((".." | "..=" as op), startExpr, finishExpr) ->
                         preturn (startExpr, finishExpr, op = "..=")
                     | _ -> fail "expected range")
                (symbol ")" >>. body)
                (fun itemName (startExpr, finishExpr, inclusive) loopBody ->
                    ForRange(itemName, startExpr, finishExpr, inclusive, loopBody))
        )

    let private control =
        (ifStatement |>> (fun statement -> statement.Kind))
        <|> switchStatement
        <|> (keyword "defer"
             >>. (attempt (body .>> opt (symbol ";"))
                  <|> (expression .>> symbol ";"
                       |>> fun value ->
                           [ { Kind = ExpressionStatement value
                               Span = value.Span } ]))
             |>> Defer)
        <|> (keyword "while" >>. pipe2 condition body (fun c b -> While(c, b)))
        <|> rangeFor
        <|> forIn
        <|> (keyword "for"
             >>. symbol "("
             >>. pipe4
                 (headerStatement (variable <|> constant <|> expressionStatement) .>> symbol ";")
                 (expression .>> symbol ";")
                 (headerStatement expressionStatement .>> symbol ")")
                 body
                 (fun initial condition increment body -> For(initial, condition, increment, body)))

    let private labeledStatement =
        pipe4 getPosition (symbol "#" >>. name .>> symbol ":") statement getPosition (fun start label inner finish ->
            { Kind = Labeled(label, inner)
              Span = span start finish })

    let private breakStatement =
        keyword "break" >>. opt (attempt (symbol "#" >>. name)) .>>. opt expression
        >>= fun (label, value) ->
            match label, value with
            | None, None -> preturn Break
            | Some label, value -> preturn (BreakLabel(label, value))
            | None, Some _ -> fail "break value requires a label"

    let private continueStatement =
        keyword "continue" >>. opt (attempt (symbol "#" >>. name))
        >>= function
            | None -> preturn Continue
            | Some label -> preturn (ContinueLabel label)

    let private orelseControl =
        pipe3
            getPosition
            ((keyword "return" >>. opt expression |>> Return)
             <|> breakStatement
             <|> continueStatement)
            getPosition
            (fun start kind finish ->
                [ { Kind = kind
                    Span = span start finish } ])

    do
        orelseFallbackImpl.Value <- body <|> orelseControl

        statementImpl.Value <-
            attempt labeledStatement
            <|> pipe3 getPosition control getPosition (fun start kind finish ->
                { Kind = kind
                  Span = span start finish })
            <|> locatedStatement (
                variable
                <|> constant
                <|> (keyword "return" >>. opt expression |>> Return)
                <|> breakStatement
                <|> continueStatement
                <|> prefixIncrement
                <|> expressionStatement
            )

    let private daoOperationOfName (name: string) =
        let equals (candidate: string) =
            System.String.Equals(name, candidate, System.StringComparison.OrdinalIgnoreCase)

        if equals "Read" then Read
        elif equals "Write" then Write
        elif equals "Append" then Append
        elif equals "Remove" then Remove
        elif equals "Resize" then Resize
        elif equals "Iterate" then Iterate
        elif equals "ForEach" then ForEach
        elif equals "Filter" then Filter
        elif equals "Find" then Find
        elif equals "Slice" then Slice
        elif equals "Copy" then Copy
        else UnknownOperation name

    let private daoOperationRef =
        pipe3
            getPosition
            (pipe2 (name .>> symbol ".") name (fun tableName operationName ->
                tableName, daoOperationOfName operationName))
            getPosition
            (fun start (tableName, operation) finish -> tableName, operation, span start finish)

    let private daoGrouped =
        pipe3
            getPosition
            (pipe3
                name
                ((symbol "!!" >>% false) <|> (symbol "!~" >>% true))
                (between (symbol "{") (symbol "}") (many1 (daoOperationRef .>> symbol ";")))
                (fun aspectName selection operations -> aspectName, selection, operations))
            getPosition
            (fun start (aspectName, selection, operations) _ -> DaoGroup(aspectName, operations, selection))

    let private daoAspectList =
        between (symbol "[") (symbol "]") (sepBy1 name (symbol ",")) |>> DaoAspectList

    let private daoCondition =
        locatedExpr (keyword "true" >>% Boolean true)
        <|> locatedExpr (keyword "false" >>% Boolean false)
        <|> locatedExpr (name |>> Name)
        <|> nested (between (symbol "(") (symbol ")") expression)

    let private daoPrimary =
        choice [ attempt daoGrouped; daoAspectList; (name |>> DaoAspectName) ]

    let rec private daoBinding = daoPrimary >>= fun initial -> daoBindingRest initial

    and private daoBindingRest (left: DaoBinding) =
        choice
            [ (symbol "!?" >>. daoCondition
               >>= fun condition -> daoBindingRest (DaoConditional(left, condition)))
              (symbol "!+" >>. name
               >>= fun aspectName -> daoBindingRest (DaoAdd(left, aspectName)))
              (symbol "!-" >>. name
               >>= fun aspectName -> daoBindingRest (DaoRemove(left, aspectName)))
              (pipe2 getPosition (symbol "!^" >>. name) (fun start target ->
                  DaoUnionTarget(
                      left,
                      target,
                      { Start = position start
                        End = position start }
                  ))
               >>= fun binding -> daoBindingRest binding)
              preturn left ]

    let private parameter =
        pipe4
            getPosition
            (pipe2 (name .>> symbol ":") typeRef (fun n t -> n, t))
            (opt (symbol "!:" >>. daoBinding))
            getPosition
            (fun start (n, t) dao finish ->
                { Name = n
                  Type = t
                  Dao = dao
                  Span = span start finish })

    let private functionSignature =
        pipe5
            name
            typeParameterList
            (between (symbol "(") (symbol ")") (sepBy parameter (symbol ",")))
            (opt (symbol ":" >>. typeRef))
            (between (symbol "{") (symbol "}") (many statement))
            (fun n parameters p t body -> n, parameters, p, defaultArg t (NamedType [ "void" ]), body)

    let internal functionDeclaration =
        pipe3
            getPosition
            (pipe2 (opt (keyword "export" >>% true)) (keyword "fn" >>. functionSignature) (fun exported signature ->
                defaultArg exported false, signature))
            getPosition
            (fun start (isExported, (n, typeParameters, p, t, body)) finish ->
                Function
                    { Name = n
                      TypeParameters = typeParameters
                      IsExported = isExported
                      Parameters = p
                      ReturnType = t
                      Body = body
                      Span = span start finish })

    let private usingPackage =
        attempt (
            pipe3
                getPosition
                (keyword "using"
                 >>. keyword "package"
                 >>. pipe2
                     (stringLiteral <|> between (symbol "(") (symbol ")") stringLiteral <|> name)
                     (opt (keyword "as" >>. name))
                     (fun n a -> n, a)
                 .>> symbol ";")
                getPosition
                (fun start (n, a) finish -> UsingPackage(n, a, span start finish))
        )

    let private usingModule =
        attempt (
            pipe3
                getPosition
                (keyword "using"
                 >>. keyword "module"
                 >>. pipe2
                     (stringLiteral <|> between (symbol "(") (symbol ")") stringLiteral <|> name)
                     (opt (keyword "as" >>. name))
                     (fun n a -> n, a)
                 .>> symbol ";")
                getPosition
                (fun start (n, a) finish -> UsingModule(n, a, span start finish))
        )

    let private importAll =
        attempt (
            pipe3
                getPosition
                (keyword "from" >>. name .>> keyword "import" .>> symbol "*" .>> symbol ";")
                getPosition
                (fun start n finish -> ImportAll(n, span start finish))
        )

    let private importName =
        pipe3 getPosition name getPosition (fun start name finish -> name, span start finish)

    let private importNames =
        pipe3
            getPosition
            (keyword "from" >>. name .>> keyword "import" .>>. sepBy1 importName (symbol ",")
             .>> symbol ";")
            getPosition
            (fun start (packageName, names) finish -> ImportNames(packageName, names, span start finish))

    /// Import forms accepted inside a package manifest.
    let internal packageImport = usingPackage <|> importAll <|> importNames

    let private ownershipDirective =
        // `Management` is the canonical spelling. The former `Managment`
        // spellings remain accepted so existing sources keep compiling.
        let mode =
            (keyword "ManualOwnershipManagement" >>% ManualOwnership)
            <|> (keyword "AutomaticOwnershipManagement" >>% AutomaticOwnership)
            <|> (keyword "ManualOwnershipManagment" >>% ManualOwnership)
            <|> (keyword "AutomaticOwnershipManagment" >>% AutomaticOwnership)

        pipe3 getPosition (pchar '@' >>. mode .>> symbol ";") getPosition (fun start mode finish ->
            OwnershipDirective(mode, span start finish))

    let private uncheckedArithmeticDirective =
        pipe3
            getPosition
            (pchar '@' >>. keyword "UncheckedArithmetic" .>> symbol ";")
            getPosition
            (fun start _ finish -> UncheckedArithmeticDirective(span start finish))

    let private uncheckedTablesDirective =
        pipe3 getPosition (pchar '@' >>. keyword "UncheckedTables" .>> symbol ";") getPosition (fun start _ finish ->
            UncheckedTablesDirective(span start finish))

    let private stateDeclaration =
        pipe3
            getPosition
            (keyword "state"
             >>. pipe3
                 name
                 (symbol ":" >>. typeRef)
                 (symbol "=" >>. expression .>> symbol ";")
                 (fun stateName stateType initial -> stateName, stateType, initial))
            getPosition
            (fun start (stateName, stateType, initial) finish ->
                State
                    { Name = stateName
                      Type = stateType
                      Initial = initial
                      Span = span start finish })

    let internal recordDeclaration =
        pipe3
            getPosition
            (keyword "record"
             >>. pipe3
                 name
                 typeParameterList
                 (between (symbol "{") (symbol "}") (sepEndBy (name .>> symbol ":" .>>. typeRef) (symbol ";")))
                 (fun n typeParameters fields -> n, typeParameters, fields))
            getPosition
            (fun start (n, typeParameters, fields) finish ->
                Record
                    { Name = n
                      TypeParameters = typeParameters
                      Fields = fields
                      Span = span start finish })

    let internal errorDeclaration =
        pipe3
            getPosition
            (keyword "error"
             >>. pipe3
                 name
                 typeParameterList
                 (between
                     (symbol "{")
                     (symbol "}")
                     (sepEndBy (name .>> symbol ":" .>>. typeRef) ((symbol ";") <|> (symbol ","))))
                 (fun n typeParameters fields -> n, typeParameters, fields))
            getPosition
            (fun start (n, typeParameters, fields) finish ->
                TopLevel.ErrorDeclaration
                    { Name = n
                      TypeParameters = typeParameters
                      Fields = fields
                      Span = span start finish })

    let internal enumDeclaration =
        pipe3
            getPosition
            (keyword "enum"
             >>. pipe3
                 name
                 typeParameterList
                 (between (symbol "{") (symbol "}") (sepEndBy1 name ((symbol ";") <|> (symbol ","))))
                 (fun n typeParameters cases -> n, typeParameters, cases))
            getPosition
            (fun start (n, typeParameters, cases) finish ->
                Enum
                    { Name = n
                      TypeParameters = typeParameters
                      Cases = cases
                      Span = span start finish })

    let private variantField =
        pipe2 (name .>> symbol ":") typeRef (fun fieldName fieldType -> fieldName, fieldType)

    let private variantCase =
        pipe3
            getPosition
            (name
             .>>. opt (between (symbol "{") (symbol "}") (sepEndBy1 variantField ((symbol ";") <|> (symbol ",")))))
            getPosition
            (fun start (caseName, fields) finish ->
                { Name = caseName
                  Fields = defaultArg fields []
                  Span = span start finish })

    let internal variantDeclaration =
        pipe3
            getPosition
            (keyword "variant"
             >>. pipe3
                 name
                 typeParameterList
                 (between (symbol "{") (symbol "}") (sepEndBy1 variantCase ((symbol ",") <|> (symbol ";"))))
                 (fun variantName typeParameters cases -> variantName, typeParameters, cases))
            getPosition
            (fun start (name, typeParameters, cases) finish ->
                Variant
                    { Name = name
                      TypeParameters = typeParameters
                      Cases = cases
                      Span = span start finish })

    let private unitExpr, private unitExprImpl =
        createParserForwardedToRef<UnitExpr, ParserState> ()

    do
        let atom =
            (attempt (between (symbol "(") (symbol ")") unitExpr))
            <|> (keyword "int" >>% UnitBase "int")
            <|> (keyword "uint" >>% UnitBase "uint")
            <|> (keyword "u32" >>% UnitBase "uint")
            <|> (keyword "float" >>% UnitBase "float")
            <|> (name |>> UnitReference)

        unitExprImpl.Value <-
            atom .>>. many ((symbol "*" >>% true) <|> (symbol "/" >>% false) .>>. atom)
            |>> fun (first, rest) ->
                rest
                |> List.fold
                    (fun left (multiply, right) ->
                        if multiply then
                            UnitMultiply(left, right)
                        else
                            UnitDivide(left, right))
                    first

    let internal unitDeclaration =
        pipe3
            getPosition
            (keyword "unit" >>. name .>> symbol "=" .>>. unitExpr .>> symbol ";")
            getPosition
            (fun start (name, definition) finish ->
                Unit
                    { Name = name
                      Definition = definition
                      Span = span start finish })

    let private daoAdviceKind =
        choice
            [ keyword "before" >>% Before
              keyword "afterReturning" >>% AfterReturning
              keyword "afterThrowing" >>% AfterThrowing
              keyword "after" >>% After
              keyword "around" >>% Around ]

    let private daoAdvice =
        pipe5
            getPosition
            daoAdviceKind
            (keyword "table" >>. symbol "." >>. name)
            (between (symbol "{") (symbol "}") (many statement))
            getPosition
            (fun start kind operationName body finish ->
                { AdviceKind = kind
                  Operation = daoOperationOfName operationName
                  Body = body
                  Span = span start finish })

    let internal aspectDeclaration =
        pipe3
            getPosition
            (keyword "aspect"
             >>. ((name .>>. opt (keyword "for" >>. typeRef))
                  .>>. between (symbol "{") (symbol "}") (many daoAdvice)))
            getPosition
            (fun start ((name, targetType), advices) finish ->
                Aspect
                    { Name = name
                      TargetType = targetType
                      Advices = advices
                      Span = span start finish })

    let private compilationUnit =
        whitespace >>. opt (attempt ownershipDirective)
        .>>. many (
            usingPackage
            <|> usingModule
            <|> importAll
            <|> importNames
            <|> attempt uncheckedArithmeticDirective
            <|> attempt uncheckedTablesDirective
            <|> stateDeclaration
            <|> recordDeclaration
            <|> errorDeclaration
            <|> enumDeclaration
            <|> variantDeclaration
            <|> unitDeclaration
            <|> aspectDeclaration
            <|> functionDeclaration
            <|> (statement |>> Statement)
        )
        .>> eof
        |>> fun (directive, members) ->
            { Members =
                (match directive with
                 | Some d -> d :: members
                 | None -> members) }

    let private withoutCommentsAndStrings (source: string) =
        let chars = source.ToCharArray()
        let mutable index = 0
        let mutable inLineComment = false
        let mutable inBlockComment = false
        let mutable quote = '\000'
        let mutable escaped = false

        let blank position =
            if chars.[position] <> '\n' && chars.[position] <> '\r' then
                chars.[position] <- ' '

        while index < chars.Length do
            if inLineComment then
                if chars.[index] = '\n' then
                    inLineComment <- false
                else
                    blank index

                index <- index + 1
            elif inBlockComment then
                if index + 1 < chars.Length && chars.[index] = '*' && chars.[index + 1] = '/' then
                    blank index
                    blank (index + 1)
                    inBlockComment <- false
                    index <- index + 2
                else
                    blank index
                    index <- index + 1
            elif quote <> '\000' then
                blank index

                if escaped then
                    escaped <- false
                elif chars.[index] = '\\' then
                    escaped <- true
                elif chars.[index] = quote then
                    quote <- '\000'

                index <- index + 1
            elif index + 1 < chars.Length && chars.[index] = '/' && chars.[index + 1] = '/' then
                blank index
                blank (index + 1)
                inLineComment <- true
                index <- index + 2
            elif index + 1 < chars.Length && chars.[index] = '/' && chars.[index + 1] = '*' then
                blank index
                blank (index + 1)
                inBlockComment <- true
                index <- index + 2
            elif chars.[index] = '"' || chars.[index] = '\'' then
                quote <- chars.[index]
                blank index
                index <- index + 1
            else
                index <- index + 1

        System.String(chars)

    let private hasDuplicateElse (source: string) =
        let text = withoutCommentsAndStrings source

        let isKeywordAt (index: int) (keyword: string) =
            index >= 0
            && index + keyword.Length <= text.Length
            && System.String.CompareOrdinal(text, index, keyword, 0, keyword.Length) = 0
            && (index = 0
                || not (System.Char.IsLetterOrDigit text.[index - 1] || text.[index - 1] = '_'))
            && (index + keyword.Length = text.Length
                || not (
                    System.Char.IsLetterOrDigit text.[index + keyword.Length]
                    || text.[index + keyword.Length] = '_'
                ))

        let skipWhitespace index =
            let mutable current = index

            while current < text.Length && System.Char.IsWhiteSpace text.[current] do
                current <- current + 1

            current

        let matchingDelimiter start closer =
            let mutable depth = 0
            let mutable current = start
            let mutable result = None

            while current < text.Length && result.IsNone do
                if text.[current] = '{' || text.[current] = '(' then
                    depth <- depth + 1
                elif text.[current] = '}' || text.[current] = ')' then
                    if text.[current] = closer then
                        depth <- depth - 1

                        if depth = 0 then
                            result <- Some current
                    else
                        depth <- depth - 1

                current <- current + 1

            result

        let mutable index = 0
        let mutable found = false

        while index < text.Length && not found do
            if isKeywordAt index "else" then
                let afterElse = skipWhitespace (index + 4)

                if afterElse < text.Length && text.[afterElse] = '{' then
                    match matchingDelimiter afterElse '}' with
                    | Some closingBrace ->
                        let afterBlock = skipWhitespace (closingBrace + 1)

                        if isKeywordAt afterBlock "else" then
                            found <- true
                    | None -> ()
                elif isKeywordAt afterElse "else" then
                    found <- true

            index <- index + 1

        found

    let private directiveDiagnostics (source: string) =
        let text = withoutCommentsAndStrings source

        let matches =
            System.Text.RegularExpressions.Regex.Matches(
                text,
                @"@(AutomaticOwnershipManag(?:e)?ment|ManualOwnershipManag(?:e)?ment|CheckedArithmetic|UncheckedArithmetic|UncheckedTables);"
            )

        let diagnostics = ResizeArray<Diagnostic>()
        let mutable ownership: string option = None
        let mutable arithmetic: string option = None
        let mutable tables: string option = None

        let positionAt index =
            let mutable line = 1
            let mutable column = 1

            for i in 0 .. index - 1 do
                if text.[i] = '\n' then
                    line <- line + 1
                    column <- 1
                else
                    column <- column + 1

            { Line = line; Column = column }

        for matched in matches do
            let name = matched.Groups.[1].Value
            let isOwnership = name.StartsWith("Automatic") || name.StartsWith("Manual")

            if isOwnership then
                match ownership with
                | Some previous when previous <> name ->
                    diagnostics.Add(
                        { Severity = Severity.Error
                          Code = "E027"
                          Message = "Conflicting ownership directives"
                          Position = positionAt matched.Index
                          EndPosition = None
                          File = None }
                    )
                | Some _ ->
                    diagnostics.Add(
                        { Severity = Severity.Error
                          Code = "E027"
                          Message = "Duplicate ownership directive"
                          Position = positionAt matched.Index
                          EndPosition = None
                          File = None }
                    )
                | None -> ()

                ownership <- Some name
            elif name = "UncheckedTables" then
                match tables with
                | Some _ ->
                    diagnostics.Add(
                        { Severity = Severity.Error
                          Code = "E027"
                          Message = "Duplicate unchecked-tables directive"
                          Position = positionAt matched.Index
                          EndPosition = None
                          File = None }
                    )
                | None -> ()

                tables <- Some name
            else
                match arithmetic with
                | Some previous when previous <> name ->
                    diagnostics.Add(
                        { Severity = Severity.Error
                          Code = "E027"
                          Message = "Conflicting arithmetic directives"
                          Position = positionAt matched.Index
                          EndPosition = None
                          File = None }
                    )
                | Some _ ->
                    diagnostics.Add(
                        { Severity = Severity.Error
                          Code = "E027"
                          Message = "Duplicate arithmetic directive"
                          Position = positionAt matched.Index
                          EndPosition = None
                          File = None }
                    )
                | None -> ()

                arithmetic <- Some name

        List.ofSeq diagnostics

    let parse source : Result<CompilationUnit, Diagnostic list> =
        match directiveDiagnostics source with
        | diagnostics when not diagnostics.IsEmpty -> Result.Error diagnostics
        | _ ->
            match runDiagnostic "E020" compilationUnit source with
            | Result.Error [ diagnostic ] when diagnostic.Code = "E020" ->
                let danglingPipeline =
                    System.Text.RegularExpressions.Regex.IsMatch(
                        source,
                        @"\|\>\s*(?:;|\}|\)|\]|,|else\b|$)",
                        System.Text.RegularExpressions.RegexOptions.Multiline
                    )
                    || System.Text.RegularExpressions.Regex.IsMatch(
                        source,
                        @"(?:^|[=({,\[])\s*\|\>",
                        System.Text.RegularExpressions.RegexOptions.Multiline
                    )

                let doubleElse = hasDuplicateElse source

                if danglingPipeline || doubleElse then
                    Result.Error
                        [ { diagnostic with
                              Code = "E022"
                              Message =
                                  if doubleElse then
                                      "Two else clauses in a row"
                                  else
                                      "A pipeline stage |> is missing its left or right operand" } ]
                else
                    Result.Error [ diagnostic ]
            | other -> other
