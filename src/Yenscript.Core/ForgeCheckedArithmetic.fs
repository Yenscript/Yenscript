namespace Yenscript.Core

/// Integer interval analysis over the structured Wasm IR. The analysis runs a
/// forward dataflow with branch refinement, loop fixpoints and widening. It is
/// conservative: an unknown bound stays unbounded, and checked arithmetic is
/// rewritten to the unchecked operation only when every possible operand value
/// provably stays inside the machine range.
module ForgeCheckedArithmetic =
    type Interval =
        { Lower: int64 option
          Upper: int64 option }

    let private i32Min = int64 System.Int32.MinValue
    let private i32Max = int64 System.Int32.MaxValue
    let private u32Max = 4294967295L

    let private top: Interval = { Lower = None; Upper = None }

    let private exact value : Interval =
        { Lower = Some value
          Upper = Some value }

    let private isEmpty (interval: Interval) =
        match interval.Lower, interval.Upper with
        | Some lower, Some upper -> lower > upper
        | _ -> false

    let private join (first: Interval) (second: Interval) =
        { Lower =
            match first.Lower, second.Lower with
            | Some left, Some right -> Some(min left right)
            | _ -> None
          Upper =
            match first.Upper, second.Upper with
            | Some left, Some right -> Some(max left right)
            | _ -> None }

    let private intersect (first: Interval) (second: Interval) =
        { Lower =
            match first.Lower, second.Lower with
            | Some left, Some right -> Some(max left right)
            | Some left, None -> Some left
            | None, Some right -> Some right
            | None, None -> None
          Upper =
            match first.Upper, second.Upper with
            | Some left, Some right -> Some(min left right)
            | Some left, None -> Some left
            | None, Some right -> Some right
            | None, None -> None }

    let private safeAdd (left: int64) (right: int64) =
        try
            Some(Checked.(+) left right)
        with :? System.OverflowException ->
            None

    let private safeSubtract (left: int64) (right: int64) =
        try
            Some(Checked.(-) left right)
        with :? System.OverflowException ->
            None

    let private safeMultiply (left: int64) (right: int64) =
        try
            Some(Checked.(*) left right)
        with :? System.OverflowException ->
            None

    let private addInterval (left: Interval) (right: Interval) =
        { Lower =
            match left.Lower, right.Lower with
            | Some a, Some b -> safeAdd a b
            | _ -> None
          Upper =
            match left.Upper, right.Upper with
            | Some a, Some b -> safeAdd a b
            | _ -> None }

    let private subtractInterval (left: Interval) (right: Interval) =
        { Lower =
            match left.Lower, right.Upper with
            | Some a, Some b -> safeSubtract a b
            | _ -> None
          Upper =
            match left.Upper, right.Lower with
            | Some a, Some b -> safeSubtract a b
            | _ -> None }

    let private multiplyInterval (left: Interval) (right: Interval) =
        match left.Lower, left.Upper, right.Lower, right.Upper with
        | Some leftLower, Some leftUpper, Some rightLower, Some rightUpper ->
            let products =
                [ safeMultiply leftLower rightLower
                  safeMultiply leftLower rightUpper
                  safeMultiply leftUpper rightLower
                  safeMultiply leftUpper rightUpper ]

            if products |> List.exists Option.isNone then
                top
            else
                let values = products |> List.choose id

                { Lower = Some(List.min values)
                  Upper = Some(List.max values) }
        | _ -> top

    let private withinSignedRange (interval: Interval) =
        match interval.Lower, interval.Upper with
        | Some lower, Some upper -> lower >= i32Min && upper <= i32Max
        | _ -> false

    let private withinUnsignedRange (interval: Interval) =
        match interval.Lower, interval.Upper with
        | Some lower, Some upper -> lower >= 0L && upper <= u32Max
        | _ -> false

    let private isNonNegative (interval: Interval) =
        match interval.Lower with
        | Some lower -> lower >= 0L
        | None -> false

    type private Origin =
        | LocalOrigin of int
        | ConstantOrigin of int64
        | UnknownOrigin

    type private Facts =
        { Positive: Map<int, Interval> list
          Negative: Map<int, Interval> list }

    type private AbstractValue =
        { Bounds: Interval
          Origin: Origin
          Facts: Facts option }

    type private State =
        {
            Locals: Map<int, Interval>
            Stack: AbstractValue list
            /// Proven lower/upper bounds for table lengths. A concrete table
            /// constructor records an exact interval; `Resize` records whatever
            /// interval analysis knows about the new length, even when it is not
            /// a compile-time constant.
            Tables: Map<int, Interval>
            Copies: Map<int, int>
        }

    let private emptyWay: Map<int, Interval> = Map.empty

    let private unknownFacts =
        { Positive = [ emptyWay ]
          Negative = [ emptyWay ] }

    let private constantFacts value =
        if value = 0L then
            { Positive = []
              Negative = [ emptyWay ] }
        else
            { Positive = [ emptyWay ]
              Negative = [] }

    let private unknownValue =
        { Bounds = top
          Origin = UnknownOrigin
          Facts = None }

    let private topValueWithFacts facts =
        { Bounds = top
          Origin = UnknownOrigin
          Facts = Some facts }

    let private mergeWay (first: Map<int, Interval>) (second: Map<int, Interval>) =
        let merged =
            second
            |> Map.fold
                (fun state key bound ->
                    let existing = Map.tryFind key state |> Option.defaultValue top
                    Map.add key (intersect existing bound) state)
                first

        if merged |> Map.exists (fun _ bound -> isEmpty bound) then
            None
        else
            Some merged

    let private crossWays limit (first: Map<int, Interval> list) (second: Map<int, Interval> list) =
        if List.length first * List.length second > limit then
            None
        else
            let ways =
                [ for leftWay in first do
                      for rightWay in second do
                          match mergeWay leftWay rightWay with
                          | Some way -> yield way
                          | None -> () ]

            Some ways

    let private composeFacts (condition: Facts) (thenFacts: Facts) (elseFacts: Facts) =
        let limit = 16

        match
            crossWays limit condition.Positive thenFacts.Positive,
            crossWays limit condition.Negative elseFacts.Positive,
            crossWays limit condition.Positive thenFacts.Negative,
            crossWays limit condition.Negative elseFacts.Negative
        with
        | Some positiveThen, Some positiveElse, Some negativeThen, Some negativeElse ->
            { Positive = positiveThen @ positiveElse
              Negative = negativeThen @ negativeElse }
        | _ -> unknownFacts

    let private flipComparison operation : NumericOp option =
        match operation with
        | NumericOp.LessThan -> Some NumericOp.GreaterThan
        | NumericOp.GreaterThan -> Some NumericOp.LessThan
        | NumericOp.LessOrEqual -> Some NumericOp.GreaterOrEqual
        | NumericOp.GreaterOrEqual -> Some NumericOp.LessOrEqual
        | NumericOp.Equal -> Some NumericOp.Equal
        | NumericOp.NotEqual -> Some NumericOp.NotEqual
        | _ -> None

    let private comparisonConstraint operation positive (other: Interval) =
        let subtractOne value = safeSubtract value 1L
        let addOne value = safeAdd value 1L

        let lower, upper =
            match operation, positive with
            | NumericOp.LessThan, true -> None, Option.bind subtractOne other.Upper
            | NumericOp.LessThan, false -> other.Lower, None
            | NumericOp.LessOrEqual, true -> None, other.Upper
            | NumericOp.LessOrEqual, false -> Option.bind addOne other.Lower, None
            | NumericOp.GreaterThan, true -> Option.bind addOne other.Lower, None
            | NumericOp.GreaterThan, false -> None, Option.bind subtractOne other.Upper
            | NumericOp.GreaterOrEqual, true -> other.Lower, None
            | NumericOp.GreaterOrEqual, false -> None, Option.bind subtractOne other.Upper
            | NumericOp.Equal, true -> other.Lower, other.Upper
            | NumericOp.NotEqual, false -> other.Lower, other.Upper
            | _ -> None, None

        { Lower = lower; Upper = upper }

    let private constraintWays local (constraint': Interval) =
        if isEmpty constraint' then
            []
        elif constraint'.Lower.IsNone && constraint'.Upper.IsNone then
            [ emptyWay ]
        else
            [ Map.ofList [ local, constraint' ] ]

    let private relationFacts operation (left: AbstractValue) (right: AbstractValue) =
        let make local other op =
            let positive = comparisonConstraint op true other
            let negative = comparisonConstraint op false other

            { Positive = constraintWays local positive
              Negative = constraintWays local negative }

        match left.Origin, right.Origin with
        | LocalOrigin local, LocalOrigin other when local = other -> unknownFacts
        | LocalOrigin local, _ -> make local right.Bounds operation
        | _, LocalOrigin local ->
            match flipComparison operation with
            | Some flipped -> make local left.Bounds flipped
            | None -> unknownFacts
        | _ -> unknownFacts

    let private isComparison operation =
        match operation with
        | NumericOp.Equal
        | NumericOp.NotEqual
        | NumericOp.LessThan
        | NumericOp.GreaterThan
        | NumericOp.LessOrEqual
        | NumericOp.GreaterOrEqual -> true
        | _ -> false

    let private compareResult operation (left: AbstractValue) (right: AbstractValue) =
        let facts =
            if isComparison operation then
                relationFacts operation left right
            else
                unknownFacts

        { Bounds = { Lower = Some 0L; Upper = Some 1L }
          Origin = UnknownOrigin
          Facts = Some facts }

    let private checkedResult (operation: NumericOp) (left: AbstractValue) (right: AbstractValue) =
        let signedArithmetic =
            match operation with
            | NumericOp.CheckedAdd -> Some(addInterval left.Bounds right.Bounds, NumericOp.Add)
            | NumericOp.CheckedSubtract -> Some(subtractInterval left.Bounds right.Bounds, NumericOp.Subtract)
            | NumericOp.CheckedMultiply -> Some(multiplyInterval left.Bounds right.Bounds, NumericOp.Multiply)
            | _ -> None

        match signedArithmetic with
        | Some(arithmetic, replacement) ->
            if withinSignedRange arithmetic then
                { Bounds = arithmetic
                  Origin = UnknownOrigin
                  Facts = None },
                Some replacement
            else
                unknownValue, None
        | None ->
            let unsignedArithmetic =
                match operation with
                | NumericOp.CheckedUnsignedAdd -> Some(addInterval left.Bounds right.Bounds, NumericOp.Add)
                | NumericOp.CheckedUnsignedSubtract ->
                    Some(subtractInterval left.Bounds right.Bounds, NumericOp.Subtract)
                | NumericOp.CheckedUnsignedMultiply ->
                    Some(multiplyInterval left.Bounds right.Bounds, NumericOp.Multiply)
                | _ -> None

            match unsignedArithmetic with
            | Some(arithmetic, replacement) when
                isNonNegative left.Bounds
                && isNonNegative right.Bounds
                && withinUnsignedRange arithmetic
                ->
                { Bounds = (if withinSignedRange arithmetic then arithmetic else top)
                  Origin = UnknownOrigin
                  Facts = None },
                Some replacement
            | Some _ -> unknownValue, None
            | None -> unknownValue, None

    let private remainderInterval (dividend: Interval) (divisor: Interval) =
        match divisor.Lower, divisor.Upper with
        | Some lower, Some upper when lower = upper && lower > 0L && isNonNegative dividend ->
            let bound = lower - 1L

            { Lower = Some 0L
              Upper =
                match dividend.Upper with
                | Some upper -> Some(min upper bound)
                | None -> Some bound }
        | _ -> top

    let private divideInterval (dividend: Interval) (divisor: Interval) =
        match divisor.Lower, divisor.Upper, dividend.Lower, dividend.Upper with
        | Some divisorLower, Some divisorUpper, Some lower, Some upper when
            divisorLower = divisorUpper && divisorLower > 0L && lower >= 0L
            ->
            { Lower = Some(lower / divisorLower)
              Upper = Some(upper / divisorLower) }
        | _ -> top

    let private shiftComputation (operation: NumericOp) (left: AbstractValue) (right: AbstractValue) =
        match left.Bounds.Lower, left.Bounds.Upper, right.Bounds.Lower, right.Bounds.Upper with
        | Some leftValue, Some leftUpper, Some rightValue, Some rightUpper when
            leftValue = leftUpper && rightValue = rightUpper
            ->
            let leftInt = int leftValue
            let rightInt = int rightValue
            let shift = rightInt &&& 31

            let result =
                match operation with
                | NumericOp.ShiftLeft -> int64 (leftInt <<< shift)
                | NumericOp.ShiftRight -> int64 (leftInt >>> shift)
                | NumericOp.UnsignedShiftRight -> int64 (int (uint32 leftInt >>> shift))
                | NumericOp.BitwiseAnd -> int64 (leftInt &&& rightInt)
                | NumericOp.BitwiseOr -> int64 (leftInt ||| rightInt)
                | NumericOp.BitwiseXor -> int64 (leftInt ^^^ rightInt)
                | _ -> leftValue

            Some(exact result)
        | _ -> None

    let private computeNumeric (operation: NumericOp) (left: AbstractValue) (right: AbstractValue) =
        match operation with
        | NumericOp.CheckedAdd
        | NumericOp.CheckedSubtract
        | NumericOp.CheckedMultiply
        | NumericOp.CheckedUnsignedAdd
        | NumericOp.CheckedUnsignedSubtract
        | NumericOp.CheckedUnsignedMultiply -> checkedResult operation left right
        | NumericOp.Add ->
            let arithmetic = addInterval left.Bounds right.Bounds

            { Bounds = (if withinSignedRange arithmetic then arithmetic else top)
              Origin = UnknownOrigin
              Facts = None },
            None
        | NumericOp.Subtract ->
            let arithmetic = subtractInterval left.Bounds right.Bounds

            { Bounds = (if withinSignedRange arithmetic then arithmetic else top)
              Origin = UnknownOrigin
              Facts = None },
            None
        | NumericOp.Multiply ->
            let arithmetic = multiplyInterval left.Bounds right.Bounds

            { Bounds = (if withinSignedRange arithmetic then arithmetic else top)
              Origin = UnknownOrigin
              Facts = None },
            None
        | NumericOp.Remainder ->
            { Bounds = remainderInterval left.Bounds right.Bounds
              Origin = UnknownOrigin
              Facts = None },
            None
        | NumericOp.Divide ->
            { Bounds = divideInterval left.Bounds right.Bounds
              Origin = UnknownOrigin
              Facts = None },
            None
        | NumericOp.UnsignedDivide ->
            let bounds =
                if isNonNegative left.Bounds && isNonNegative right.Bounds then
                    divideInterval left.Bounds right.Bounds
                else
                    top

            { Bounds = bounds
              Origin = UnknownOrigin
              Facts = None },
            None
        | NumericOp.UnsignedRemainder ->
            let bounds =
                if isNonNegative left.Bounds && isNonNegative right.Bounds then
                    remainderInterval left.Bounds right.Bounds
                else
                    top

            { Bounds = bounds
              Origin = UnknownOrigin
              Facts = None },
            None
        | NumericOp.Equal
        | NumericOp.NotEqual
        | NumericOp.LessThan
        | NumericOp.GreaterThan
        | NumericOp.LessOrEqual
        | NumericOp.GreaterOrEqual -> compareResult operation left right, None
        | NumericOp.UnsignedLessThan
        | NumericOp.UnsignedLessOrEqual
        | NumericOp.UnsignedGreaterOrEqual
        | NumericOp.UnsignedGreaterThan ->
            { Bounds = { Lower = Some 0L; Upper = Some 1L }
              Origin = UnknownOrigin
              Facts = Some unknownFacts },
            None
        | NumericOp.Negate ->
            let bounds =
                match left.Bounds.Lower, left.Bounds.Upper with
                | Some lower, Some upper ->
                    match safeSubtract 0L upper, safeSubtract 0L lower with
                    | Some negatedLower, Some negatedUpper ->
                        let result =
                            { Lower = Some negatedLower
                              Upper = Some negatedUpper }

                        if withinSignedRange result then result else top
                    | _ -> top
                | _ -> top

            { Bounds = bounds
              Origin = UnknownOrigin
              Facts = None },
            None
        | NumericOp.BitwiseAnd
        | NumericOp.BitwiseOr
        | NumericOp.BitwiseXor
        | NumericOp.ShiftLeft
        | NumericOp.ShiftRight
        | NumericOp.UnsignedShiftRight ->
            let bounds =
                match shiftComputation operation left right with
                | Some result -> result
                | None -> top

            { Bounds = bounds
              Origin = UnknownOrigin
              Facts = None },
            None
        | NumericOp.IsZero ->
            let bounds =
                match left.Bounds.Lower, left.Bounds.Upper with
                | Some lower, Some upper when lower = 0L && upper = 0L -> exact 1L
                | Some lower, Some upper when upper < 0L || lower > 0L -> exact 0L
                | _ -> { Lower = Some 0L; Upper = Some 1L }

            let facts =
                match left.Facts with
                | Some value ->
                    { Positive = value.Negative
                      Negative = value.Positive }
                | None -> unknownFacts

            { Bounds = bounds
              Origin = UnknownOrigin
              Facts = Some facts },
            None
        | NumericOp.SaturatingAddSigned
        | NumericOp.SaturatingSubtractSigned
        | NumericOp.SaturatingMultiplySigned
        | NumericOp.SaturatingAddUnsigned
        | NumericOp.SaturatingSubtractUnsigned
        | NumericOp.SaturatingMultiplyUnsigned -> unknownValue, None

    let private numericArity operation =
        match operation with
        | NumericOp.IsZero
        | NumericOp.Negate -> 1
        | _ -> 2

    let rec private containsLoopControl (instructions: WasmInstruction list) =
        instructions
        |> List.exists (function
            | LoopBreak _
            | LoopContinue _ -> true
            | IfBlock(yes, no)
            | IfValue(_, yes, no) -> containsLoopControl yes || containsLoopControl no
            | WhileBlock(condition, body) -> containsLoopControl condition || containsLoopControl body
            | ForBlock(condition, body, step) ->
                containsLoopControl condition
                || containsLoopControl body
                || containsLoopControl step
            | NewTable(_, _, elements)
            | NewManagedTable(_, _, elements) -> elements |> List.exists containsLoopControl
            | NewRecord(_, fields)
            | NewManagedRecord(_, fields) -> fields |> List.exists (fun (_, body) -> containsLoopControl body)
            | NewRecordTable(_, _, elements)
            | NewManagedRecordTable(_, _, elements) ->
                elements
                |> List.exists (List.exists (fun (_, body) -> containsLoopControl body))
            | _ -> false)

    let private modifiedLocals (instructions: WasmInstruction list) =
        let result = System.Collections.Generic.HashSet<int>()

        let rec addList (items: WasmInstruction list) =
            for instruction in items do
                match instruction with
                | LocalSet local
                | LocalTee local -> result.Add local.Index |> ignore
                | IfBlock(yes, no)
                | IfValue(_, yes, no) ->
                    addList yes
                    addList no
                | WhileBlock(condition, body) ->
                    addList condition
                    addList body
                | ForBlock(condition, body, step) ->
                    addList condition
                    addList body
                    addList step
                | NewTable(temporary, _, elements)
                | NewManagedTable(temporary, _, elements) ->
                    result.Add temporary.Index |> ignore
                    elements |> List.iter addList
                | NewRecord(temporary, fields)
                | NewManagedRecord(temporary, fields) ->
                    result.Add temporary.Index |> ignore
                    fields |> List.iter (snd >> addList)
                | NewRecordTable(temporary, _, elements)
                | NewManagedRecordTable(temporary, _, elements) ->
                    result.Add temporary.Index |> ignore

                    elements |> List.iter (List.iter (fun (_, body) -> addList body))
                | _ -> ()

        addList instructions
        result |> Seq.toList

    let private hasControl (instructions: WasmInstruction list) = containsLoopControl instructions

    let eliminate (function': WasmFunction) =
        let parameters = function'.Signature.Parameters.Length

        let entryLocals =
            [ for index in parameters .. parameters + function'.Locals.Length - 1 -> index, exact 0L ]
            |> Map.ofList

        let sites = System.Collections.Generic.Dictionary<int list, bool>()
        let branchSites = System.Collections.Generic.Dictionary<int list, bool * bool>()
        let tableSites = System.Collections.Generic.Dictionary<int list, bool>()
        let mutable failed = false

        let fail reason =
            ignore reason
            failed <- true

        let markSite (path: int list) proven =
            match sites.TryGetValue path with
            | true, previous -> sites.[path] <- previous && proven
            | _ -> sites.[path] <- proven

        let markBranches (path: int list) (positivePossible: bool) (negativePossible: bool) =
            branchSites.[path] <- (positivePossible, negativePossible)

        let markTableSite (path: int list) proven =
            match tableSites.TryGetValue path with
            | true, previous -> tableSites.[path] <- previous && proven
            | _ -> tableSites.[path] <- proven

        let pop (state: State) =
            match state.Stack with
            | value :: rest -> Some(value, { state with Stack = rest })
            | [] ->
                fail "stack underflow"
                None

        let popMany count (state: State) =
            let rec collect remaining current accumulated =
                if remaining = 0 then
                    Some(List.rev accumulated, current)
                else
                    match pop current with
                    | Some(value, rest) -> collect (remaining - 1) rest (value :: accumulated)
                    | None -> None

            collect count state []

        let push value (state: State) =
            { state with
                Stack = value :: state.Stack }

        let setLocal index bounds (state: State) =
            let referencingCopies =
                state.Copies
                |> Map.filter (fun _ source -> source = index)
                |> Map.keys
                |> Set.ofSeq

            let tables =
                Set.fold (fun current key -> Map.remove key current) (Map.remove index state.Tables) referencingCopies

            { state with
                Locals = Map.add index bounds state.Locals
                Tables = tables
                Copies = state.Copies |> Map.filter (fun key source -> key <> index && source <> index) }

        let invalidateStackAlias index (state: State) =
            { state with
                Stack =
                    state.Stack
                    |> List.map (fun value ->
                        match value.Origin with
                        | LocalOrigin aliased when aliased = index -> { value with Origin = UnknownOrigin }
                        | _ -> value) }

        let assignLocalFrom (value: AbstractValue) (index: int) (state: State) =
            let next = setLocal index value.Bounds state

            match value.Origin with
            | LocalOrigin source when source <> index ->
                let canonical = Map.tryFind source next.Copies |> Option.defaultValue source

                let next =
                    { next with
                        Copies = Map.add index canonical next.Copies }

                match Map.tryFind canonical next.Tables with
                | Some length ->
                    { next with
                        Tables = Map.add index length next.Tables }
                | None -> next
            | _ -> next

        let topLocals (state: State) (indices: int list) =
            indices
            |> List.fold (fun (current: State) index -> setLocal index top current) state

        let localBounds index (state: State) =
            Map.tryFind index state.Locals |> Option.defaultValue top

        let tableIndexProven (state: State) (tableIndex: int) (indexIndex: int) =
            match Map.tryFind tableIndex state.Tables with
            | Some length ->
                match state.Locals |> Map.tryFind indexIndex with
                | Some bounds ->
                    match bounds.Lower, bounds.Upper, length.Lower with
                    | Some lower, Some upper, Some lengthLower ->
                        lower >= 0L && upper < lengthLower && lengthLower <= i32Max
                    | _ -> false
                | None -> false
            | _ -> false

        let invalidateTableValue (state: State) (value: AbstractValue) =
            match value.Origin with
            | LocalOrigin index ->
                let affected =
                    state.Copies
                    |> Map.filter (fun _ source -> source = index)
                    |> Map.keys
                    |> Set.ofSeq
                    |> Set.add index

                { state with
                    Tables = Set.fold (fun current key -> Map.remove key current) state.Tables affected }
            | _ -> state

        let joinStates (first: State) (second: State) =
            if List.length first.Stack <> List.length second.Stack then
                None
            else
                let locals =
                    let keys =
                        Set.union (first.Locals |> Map.keys |> Set.ofSeq) (second.Locals |> Map.keys |> Set.ofSeq)

                    keys
                    |> Set.fold
                        (fun state key ->
                            let left = Map.tryFind key first.Locals |> Option.defaultValue top
                            let right = Map.tryFind key second.Locals |> Option.defaultValue top
                            let joined = join left right

                            if joined.Lower.IsNone && joined.Upper.IsNone then
                                Map.remove key state
                            else
                                Map.add key joined state)
                        Map.empty

                let stack =
                    List.map2
                        (fun left right ->
                            { Bounds = join left.Bounds right.Bounds
                              Origin =
                                match left.Origin, right.Origin with
                                | firstOrigin, secondOrigin when firstOrigin = secondOrigin -> firstOrigin
                                | _ -> UnknownOrigin
                              Facts = None })
                        first.Stack
                        second.Stack

                let tables =
                    second.Tables
                    |> Map.filter (fun key length ->
                        match Map.tryFind key first.Tables with
                        | Some other -> other = length
                        | None -> false)

                let copies =
                    second.Copies
                    |> Map.filter (fun key source ->
                        match Map.tryFind key first.Copies with
                        | Some other -> other = source
                        | None -> false)

                Some
                    { Locals = locals
                      Stack = stack
                      Tables = tables
                      Copies = copies }

        let applyWay (state: State) (way: Map<int, Interval>) =
            let updated =
                way
                |> Map.fold
                    (fun current key bound ->
                        let existing = Map.tryFind key current |> Option.defaultValue top
                        Map.add key (intersect existing bound) current)
                    state.Locals

            if updated |> Map.exists (fun _ bound -> isEmpty bound) then
                None
            else
                Some { state with Locals = updated }

        let refineLocals (state: State) (ways: Map<int, Interval> list) =
            let states = ways |> List.choose (applyWay state)

            match states with
            | [] -> None
            | first :: rest ->
                rest
                |> List.fold
                    (fun current next ->
                        match current with
                        | Some currentState ->
                            match joinStates currentState next with
                            | Some joined ->
                                Some
                                    { joined with
                                        Stack = currentState.Stack }
                            | None -> None
                        | None -> None)
                    (Some first)

        let factsOf (value: AbstractValue) =
            value.Facts |> Option.defaultValue unknownFacts

        let splitCondition (state: State) =
            match pop state with
            | Some(condition, rest) ->
                let facts = factsOf condition

                let positive =
                    refineLocals
                        { Locals = rest.Locals
                          Stack = []
                          Tables = rest.Tables
                          Copies = rest.Copies }
                        facts.Positive

                let negative =
                    refineLocals
                        { Locals = rest.Locals
                          Stack = []
                          Tables = rest.Tables
                          Copies = rest.Copies }
                        facts.Negative

                (positive |> Option.map (fun refined -> { refined with Stack = rest.Stack }),
                 negative |> Option.map (fun refined -> { refined with Stack = rest.Stack }))
            | None -> None, None

        let rec analyzeList (state: State) (path: int list) (instructions: WasmInstruction list) : State option =
            let rec loop current index remaining =
                match remaining with
                | [] -> Some current
                | instruction :: rest ->
                    match analyzeInstruction current (path @ [ index ]) instruction with
                    | None -> None
                    | Some next -> loop next (index + 1) rest

            loop state 0 instructions

        and analyzeInstruction (state: State) (path: int list) (instruction: WasmInstruction) : State option =
            match instruction with
            | SourcePoint _
            | SourceFile _ -> Some state
            | Constant(WasmConstant.I32 value) ->
                Some(
                    push
                        { Bounds = exact (int64 value)
                          Origin = ConstantOrigin(int64 value)
                          Facts = Some(constantFacts (int64 value)) }
                        state
                )
            | Constant(WasmConstant.F32 _) -> Some(push unknownValue state)
            | LocalGet local ->
                Some(
                    push
                        { Bounds = localBounds local.Index state
                          Origin = LocalOrigin local.Index
                          Facts = None }
                        state
                )
            | LocalSet local ->
                match pop state with
                | Some(value, rest) -> Some(assignLocalFrom value local.Index (invalidateStackAlias local.Index rest))
                | None -> None
            | LocalTee local ->
                match pop state with
                | Some(value, rest) ->
                    let cleared = invalidateStackAlias local.Index rest

                    Some(
                        push
                            { value with
                                Origin = LocalOrigin local.Index }
                            (assignLocalFrom value local.Index cleared)
                    )
                | None -> None
            | GlobalGet _ -> Some(push unknownValue state)
            | GlobalSet _ ->
                match pop state with
                | Some(_, rest) -> Some rest
                | None -> None
            | Numeric(numericType, operation) ->
                let arity = numericArity operation

                match popMany arity state with
                | Some(operands, rest) ->
                    let padded =
                        match List.rev operands with
                        | [ single ] -> [ single; unknownValue ]
                        | values -> values

                    let left, right =
                        match padded with
                        | left :: right :: _ -> left, right
                        | _ -> unknownValue, unknownValue

                    if numericType <> ValType.I32 then
                        Some(push unknownValue rest)
                    else
                        let result, replacement = computeNumeric operation left right

                        match replacement with
                        | Some _ -> markSite path true
                        | None ->
                            match operation with
                            | NumericOp.CheckedAdd
                            | NumericOp.CheckedSubtract
                            | NumericOp.CheckedMultiply
                            | NumericOp.CheckedUnsignedAdd
                            | NumericOp.CheckedUnsignedSubtract
                            | NumericOp.CheckedUnsignedMultiply -> markSite path false
                            | _ -> ()

                        Some(push result rest)
                | None -> None
            | Reinterpret _ ->
                match pop state with
                | Some(_, rest) -> Some(push unknownValue rest)
                | None -> None
            | Drop _ ->
                match pop state with
                | Some(_, rest) -> Some rest
                | None -> None
            | FunctionCall call
            | HostFunctionCall call ->
                match popMany call.Signature.Parameters.Length state with
                | Some(_, rest) ->
                    let rest = { rest with Tables = Map.empty }

                    Some(
                        call.Signature.Results
                        |> List.fold (fun current _ -> push unknownValue current) rest
                    )
                | None -> None
            | FunctionReturn valueType ->
                match valueType with
                | Some _ ->
                    match pop state with
                    | Some _ -> None
                    | None -> None
                | None -> None
            | Unreachable
            | LoopBreak _
            | LoopContinue _ -> None
            | StringEqual ->
                match popMany 2 state with
                | Some(_, rest) -> Some(push unknownValue rest)
                | None -> None
            | Load _
            | LoadNonNull _
            | ManagedRetain
            | ManagedIsUnique
            | ManagedDec ->
                match pop state with
                | Some(_, rest) -> Some(push unknownValue rest)
                | None -> None
            | Store _ ->
                match popMany 2 state with
                | Some(_, rest) -> Some { rest with Tables = Map.empty }
                | None -> None
            | ManagedRelease
            | ManagedFree
            | SliceRelease _ ->
                match pop state with
                | Some(_, rest) -> Some rest
                | None -> None
            | TableFreePayload _ ->
                match pop state with
                | Some(tableValue, rest) -> Some(invalidateTableValue rest tableValue)
                | None -> None
            | TableGet _ ->
                match popMany 2 state with
                | Some(_, rest) -> Some(push unknownValue rest)
                | None -> None
            | TableSet _ ->
                match popMany 3 state with
                | Some(_, rest) -> Some rest
                | None -> None
            | TableGetInline(tableLocal, indexLocal, _)
            | TableGetInlineNonNull(tableLocal, indexLocal, _) ->
                markTableSite path (tableIndexProven state tableLocal.Index indexLocal.Index)
                Some(push unknownValue state)
            | TableGetInlineUnchecked _ -> Some(push unknownValue state)
            | TableSetInline(tableLocal, indexLocal, _, _)
            | TableSetInlineNonNull(tableLocal, indexLocal, _, _) ->
                markTableSite path (tableIndexProven state tableLocal.Index indexLocal.Index)
                Some state
            | TableSetInlineUnchecked _ -> Some state
            | TableGrow _ ->
                match popMany 2 state with
                | Some(operands, rest) ->
                    let tableValue =
                        match List.rev operands with
                        | value :: _ -> value
                        | [] -> unknownValue

                    Some(push unknownValue (invalidateTableValue rest tableValue))
                | None -> None
            | TableRemove _ ->
                match popMany 2 state with
                | Some(operands, rest) ->
                    let tableValue =
                        match List.rev operands with
                        | value :: _ -> value
                        | [] -> unknownValue

                    Some(invalidateTableValue rest tableValue)
                | None -> None
            | TableCopyPayload _ ->
                match popMany 2 state with
                | Some(operands, rest) ->
                    let tableValues = List.rev operands

                    Some(
                        tableValues
                        |> List.fold (fun current value -> invalidateTableValue current value) rest
                    )
                | None -> None
            | TableResize _ ->
                match popMany 2 state with
                | Some(operands, rest) ->
                    match List.rev operands with
                    | tableValue :: newLength :: _ ->
                        let updated =
                            match tableValue.Origin with
                            | LocalOrigin index ->
                                let source = Map.tryFind index rest.Copies |> Option.defaultValue index

                                let affected =
                                    rest.Copies
                                    |> Map.filter (fun _ value -> value = source)
                                    |> Map.keys
                                    |> Seq.append [ index; source ]
                                    |> Set.ofSeq

                                match newLength.Bounds.Lower, newLength.Bounds.Upper with
                                | Some lower, upper when lower >= 0L && lower <= i32Max ->
                                    { rest with
                                        Tables =
                                            affected
                                            |> Set.fold
                                                (fun current key ->
                                                    Map.add key { Lower = Some lower; Upper = upper } current)
                                                rest.Tables }
                                | _ ->
                                    { rest with
                                        Tables =
                                            affected |> Set.fold (fun current key -> Map.remove key current) rest.Tables }
                            | _ -> rest

                        Some updated
                    | _ -> Some rest
                | None -> None
            | SliceCreateAuto _
            | SliceCreateManual _ ->
                match popMany 3 state with
                | Some(_, rest) -> Some(push unknownValue rest)
                | None -> None
            | NewTable(temporary, _, elements)
            | NewManagedTable(temporary, _, elements) ->
                let mutable inner = { state with Stack = [] }

                for index, elementCode in List.indexed elements do
                    match analyzeList inner (path @ [ index ]) elementCode with
                    | Some analyzed -> inner <- { analyzed with Stack = [] }
                    | None -> ()

                let clearedStack =
                    state.Stack |> List.map (fun value -> { value with Origin = UnknownOrigin })

                let next =
                    push
                        unknownValue
                        { state with
                            Locals = Map.add temporary.Index top inner.Locals
                            Stack = clearedStack
                            Tables =
                                inner.Tables
                                |> Map.remove temporary.Index
                                |> Map.add temporary.Index (exact (int64 elements.Length))
                            Copies = Map.remove temporary.Index inner.Copies }

                Some next
            | NewRecord(temporary, fields)
            | NewManagedRecord(temporary, fields) ->
                let mutable inner = { state with Stack = [] }

                for index, (_, fieldCode) in List.indexed fields do
                    match analyzeList inner (path @ [ index ]) fieldCode with
                    | Some analyzed -> inner <- { analyzed with Stack = [] }
                    | None -> ()

                let clearedStack =
                    state.Stack |> List.map (fun value -> { value with Origin = UnknownOrigin })

                Some(
                    push
                        unknownValue
                        { state with
                            Locals = Map.add temporary.Index top inner.Locals
                            Stack = clearedStack
                            Tables = Map.remove temporary.Index inner.Tables
                            Copies = Map.remove temporary.Index inner.Copies }
                )
            | NewRecordTable(temporary, _, elements)
            | NewManagedRecordTable(temporary, _, elements) ->
                let mutable inner = { state with Stack = [] }

                for elementIndex, fields in List.indexed elements do
                    for fieldIndex, (_, fieldCode) in List.indexed fields do
                        match analyzeList inner (path @ [ elementIndex; fieldIndex ]) fieldCode with
                        | Some analyzed -> inner <- { analyzed with Stack = [] }
                        | None -> ()

                let clearedStack =
                    state.Stack |> List.map (fun value -> { value with Origin = UnknownOrigin })

                Some(
                    push
                        unknownValue
                        { state with
                            Locals = Map.add temporary.Index top inner.Locals
                            Stack = clearedStack
                            Tables =
                                inner.Tables
                                |> Map.remove temporary.Index
                                |> Map.add temporary.Index (exact (int64 elements.Length))
                            Copies = Map.remove temporary.Index inner.Copies }
                )
            | IfBlock(yes, no) ->
                let positive, negative = splitCondition state

                if not failed then
                    markBranches path positive.IsSome negative.IsSome

                let yesState =
                    positive |> Option.bind (fun branch -> analyzeList branch (path @ [ 0 ]) yes)

                let noState =
                    negative |> Option.bind (fun branch -> analyzeList branch (path @ [ 1 ]) no)

                match yesState, noState with
                | Some left, Some right ->
                    match joinStates left right with
                    | Some joined -> Some joined
                    | None ->
                        fail "if branch stack mismatch"
                        None
                | Some left, None -> Some left
                | None, Some right -> Some right
                | None, None -> None
            | IfValue(resultType, yes, no) ->
                let positive, negative = splitCondition state

                if not failed then
                    markBranches path positive.IsSome negative.IsSome

                let yesState =
                    positive
                    |> Option.map (fun branch -> analyzeList branch (path @ [ 0 ]) yes)
                    |> Option.flatten

                let noState =
                    negative
                    |> Option.map (fun branch -> analyzeList branch (path @ [ 1 ]) no)
                    |> Option.flatten

                match yesState, noState with
                | Some left, Some right ->
                    match pop left, pop right with
                    | Some(leftValue, leftRest), Some(rightValue, rightRest) ->
                        if resultType <> ValType.I32 then
                            let joinedStack =
                                match joinStates leftRest rightRest with
                                | Some joined -> joined
                                | None ->
                                    fail "if-value stack mismatch"

                                    { Locals = leftRest.Locals
                                      Stack = []
                                      Tables = leftRest.Tables
                                      Copies = leftRest.Copies }

                            Some(push unknownValue joinedStack)
                        else
                            let conditionFacts =
                                match pop state with
                                | Some(condition, _) -> factsOf condition
                                | None -> unknownFacts

                            let thenFacts = factsOf leftValue
                            let elseFacts = factsOf rightValue
                            let facts = composeFacts conditionFacts thenFacts elseFacts

                            match joinStates leftRest rightRest with
                            | Some joined ->
                                Some(
                                    push
                                        { Bounds = join leftValue.Bounds rightValue.Bounds
                                          Origin = UnknownOrigin
                                          Facts = Some facts }
                                        joined
                                )
                            | None ->
                                fail "if-value merge failed"
                                None
                    | _ -> None
                | Some left, None ->
                    match pop left with
                    | Some(value, rest) -> Some(push value rest)
                    | None -> None
                | None, Some right ->
                    match pop right with
                    | Some(value, rest) -> Some(push value rest)
                    | None -> None
                | None, None -> None
            | WhileBlock(condition, body) -> analyzeLoop state (path @ [ 0 ]) condition (path @ [ 1 ]) body [] [] false
            | ForBlock(condition, body, step) ->
                analyzeLoop state (path @ [ 0 ]) condition (path @ [ 1 ]) body (path @ [ 2 ]) step true

        and analyzeLoop
            (entryState: State)
            (conditionPath: int list)
            (condition: WasmInstruction list)
            (bodyPath: int list)
            (body: WasmInstruction list)
            (stepPath: int list)
            (step: WasmInstruction list)
            (isFor: bool)
            : State option =
            let control = hasControl body || hasControl step
            let modified = modifiedLocals condition @ modifiedLocals body @ modifiedLocals step

            let initialHeader =
                if control then
                    topLocals entryState modified
                else
                    entryState

            let mutable header = initialHeader
            let mutable iterations = 0
            let mutable converged = false
            let mutable lastCondition: State option = None

            while not converged && not failed && iterations < 128 do
                iterations <- iterations + 1

                match analyzeList header conditionPath condition with
                | None ->
                    converged <- true
                    lastCondition <- None
                | Some afterCondition ->
                    lastCondition <- Some afterCondition
                    let positive, negative = splitCondition afterCondition

                    let afterBody =
                        positive |> Option.bind (fun branch -> analyzeList branch bodyPath body)

                    let afterStep =
                        match afterBody with
                        | Some bodyState when isFor -> analyzeList bodyState stepPath step
                        | other -> other

                    let nextHeader =
                        match afterStep with
                        | None -> initialHeader
                        | Some backEdge ->
                            match joinStates initialHeader backEdge with
                            | Some joined -> joined
                            | None ->
                                fail "loop backedge stack mismatch"
                                initialHeader

                    if nextHeader = header then
                        converged <- true
                    else
                        let widened =
                            if iterations >= 24 then
                                let locals =
                                    nextHeader.Locals
                                    |> Map.map (fun key next ->
                                        match Map.tryFind key header.Locals with
                                        | Some previous ->
                                            { Lower =
                                                match previous.Lower, next.Lower with
                                                | Some old, Some fresh when fresh < old -> None
                                                | Some _, None -> None
                                                | None, Some fresh -> Some fresh
                                                | None, None -> None
                                                | Some old, Some _ -> Some old
                                              Upper =
                                                match previous.Upper, next.Upper with
                                                | Some old, Some fresh when fresh > old -> None
                                                | Some _, None -> None
                                                | None, Some fresh -> Some fresh
                                                | None, None -> None
                                                | Some old, Some _ -> Some old }
                                        | None -> top)

                                { nextHeader with Locals = locals }
                            else
                                nextHeader

                        header <- widened

            if not converged then
                fail "loop did not converge"

            if failed then
                None
            else
                let exitState =
                    match lastCondition with
                    | None -> None
                    | Some afterCondition ->
                        let _, negative = splitCondition afterCondition

                        if control then
                            let baseState = initialHeader

                            match negative with
                            | Some exit -> joinStates baseState exit
                            | None -> Some baseState
                        else
                            negative

                match exitState with
                | Some state when control -> Some(topLocals state modified)
                | other -> other

        let analyzed =
            analyzeList
                { Locals = entryLocals
                  Stack = []
                  Tables = Map.empty
                  Copies = Map.empty }
                []
                function'.Body

        match analyzed, failed with
        | _, false ->
            let tableProven (path: int list) =
                match tableSites.TryGetValue path with
                | true, proven -> proven
                | _ -> false

            let rec rewriteList (path: int list) (instructions: WasmInstruction list) =
                instructions
                |> List.mapi (fun index instruction -> rewriteInstruction (path @ [ index ]) instruction)
                |> List.collect id

            and rewriteInstruction (path: int list) (instruction: WasmInstruction) =
                match instruction, sites.TryGetValue path with
                | Numeric(ValType.I32, NumericOp.CheckedAdd), (true, true) -> [ Numeric(ValType.I32, NumericOp.Add) ]
                | Numeric(ValType.I32, NumericOp.CheckedSubtract), (true, true) ->
                    [ Numeric(ValType.I32, NumericOp.Subtract) ]
                | Numeric(ValType.I32, NumericOp.CheckedMultiply), (true, true) ->
                    [ Numeric(ValType.I32, NumericOp.Multiply) ]
                | Numeric(ValType.I32, NumericOp.CheckedUnsignedAdd), (true, true) ->
                    [ Numeric(ValType.I32, NumericOp.Add) ]
                | Numeric(ValType.I32, NumericOp.CheckedUnsignedSubtract), (true, true) ->
                    [ Numeric(ValType.I32, NumericOp.Subtract) ]
                | Numeric(ValType.I32, NumericOp.CheckedUnsignedMultiply), (true, true) ->
                    [ Numeric(ValType.I32, NumericOp.Multiply) ]
                | TableGetInline(tableLocal, indexLocal, elementType), _ when tableProven path ->
                    [ TableGetInlineUnchecked(tableLocal, indexLocal, elementType) ]
                | TableGetInlineNonNull(tableLocal, indexLocal, elementType), _ when tableProven path ->
                    [ TableGetInlineUnchecked(tableLocal, indexLocal, elementType) ]
                | TableSetInline(tableLocal, indexLocal, valueLocal, elementType), _ when tableProven path ->
                    [ TableSetInlineUnchecked(tableLocal, indexLocal, valueLocal, elementType) ]
                | TableSetInlineNonNull(tableLocal, indexLocal, valueLocal, elementType), _ when tableProven path ->
                    [ TableSetInlineUnchecked(tableLocal, indexLocal, valueLocal, elementType) ]
                | IfBlock(yes, no), _ ->
                    match branchSites.TryGetValue path with
                    | true, (false, true) when not (containsLoopControl no) ->
                        [ Drop ValType.I32 ] @ rewriteList (path @ [ 1 ]) no
                    | true, (true, false) when not (containsLoopControl yes) ->
                        [ Drop ValType.I32 ] @ rewriteList (path @ [ 0 ]) yes
                    | _ -> [ IfBlock(rewriteList (path @ [ 0 ]) yes, rewriteList (path @ [ 1 ]) no) ]
                | IfValue(resultType, yes, no), _ ->
                    match branchSites.TryGetValue path with
                    | true, (false, true) when not (containsLoopControl no) ->
                        [ Drop ValType.I32 ] @ rewriteList (path @ [ 1 ]) no
                    | true, (true, false) when not (containsLoopControl yes) ->
                        [ Drop ValType.I32 ] @ rewriteList (path @ [ 0 ]) yes
                    | _ -> [ IfValue(resultType, rewriteList (path @ [ 0 ]) yes, rewriteList (path @ [ 1 ]) no) ]
                | WhileBlock(condition, body), _ ->
                    [ WhileBlock(rewriteList (path @ [ 0 ]) condition, rewriteList (path @ [ 1 ]) body) ]
                | ForBlock(condition, body, step), _ ->
                    [ ForBlock(
                          rewriteList (path @ [ 0 ]) condition,
                          rewriteList (path @ [ 1 ]) body,
                          rewriteList (path @ [ 2 ]) step
                      ) ]
                | NewTable(temporary, elementType, elements), _ ->
                    [ NewTable(
                          temporary,
                          elementType,
                          elements |> List.mapi (fun index code -> rewriteList (path @ [ index ]) code)
                      ) ]
                | NewManagedTable(temporary, elementType, elements), _ ->
                    [ NewManagedTable(
                          temporary,
                          elementType,
                          elements |> List.mapi (fun index code -> rewriteList (path @ [ index ]) code)
                      ) ]
                | NewRecord(temporary, fields), _ ->
                    [ NewRecord(
                          temporary,
                          fields
                          |> List.mapi (fun index (fieldType, code) -> fieldType, rewriteList (path @ [ index ]) code)
                      ) ]
                | NewManagedRecord(temporary, fields), _ ->
                    [ NewManagedRecord(
                          temporary,
                          fields
                          |> List.mapi (fun index (fieldType, code) -> fieldType, rewriteList (path @ [ index ]) code)
                      ) ]
                | NewRecordTable(temporary, fieldTypes, elements), _ ->
                    [ NewRecordTable(
                          temporary,
                          fieldTypes,
                          elements
                          |> List.mapi (fun elementIndex fields ->
                              fields
                              |> List.mapi (fun fieldIndex (fieldType, code) ->
                                  fieldType, rewriteList (path @ [ elementIndex; fieldIndex ]) code))
                      ) ]
                | NewManagedRecordTable(temporary, fieldTypes, elements), _ ->
                    [ NewManagedRecordTable(
                          temporary,
                          fieldTypes,
                          elements
                          |> List.mapi (fun elementIndex fields ->
                              fields
                              |> List.mapi (fun fieldIndex (fieldType, code) ->
                                  fieldType, rewriteList (path @ [ elementIndex; fieldIndex ]) code))
                      ) ]
                | other, _ -> [ other ]

            let changes = sites.Values |> Seq.filter id |> Seq.length

            { function' with
                Body = rewriteList [] function'.Body },
            changes
        | _ -> function', 0
