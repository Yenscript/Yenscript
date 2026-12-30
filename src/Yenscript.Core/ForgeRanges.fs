namespace Yenscript.Core

/// Range analysis over integer expressions and branch conditions. The analysis
/// is deliberately conservative: it reasons about linear forms whose variables
/// and table lengths are independent non-negative integers, and only reports a
/// table bound when both the lower bound and the upper bound are proven.
module ForgeRanges =
    type private Linear =
        { Coefficients: Map<string, int64>
          Constant: int64 }

    let private constantLinear value =
        { Coefficients = Map.empty
          Constant = value }

    let private normalize (linear: Linear) =
        { linear with
            Coefficients = linear.Coefficients |> Map.filter (fun _ coefficient -> coefficient <> 0L) }

    let private addLinear left right =
        try
            let coefficients =
                right.Coefficients
                |> Map.fold
                    (fun state key coefficient ->
                        let existing = Map.tryFind key state |> Option.defaultValue 0L
                        Map.add key (Checked.(+) existing coefficient) state)
                    left.Coefficients

            Some(
                normalize
                    { Coefficients = coefficients
                      Constant = Checked.(+) left.Constant right.Constant }
            )
        with :? System.OverflowException ->
            None

    let private subtractLinear left right =
        try
            let coefficients =
                right.Coefficients
                |> Map.fold
                    (fun state key coefficient ->
                        let existing = Map.tryFind key state |> Option.defaultValue 0L
                        Map.add key (Checked.(+) existing (-coefficient)) state)
                    left.Coefficients

            Some(
                normalize
                    { Coefficients = coefficients
                      Constant = Checked.(+) left.Constant (-right.Constant) }
            )
        with :? System.OverflowException ->
            None

    let private scaleLinear factor (linear: Linear) =
        try
            Some(
                normalize
                    { Coefficients =
                        linear.Coefficients
                        |> Map.map (fun _ coefficient -> Checked.(*) coefficient factor)
                      Constant = Checked.(*) linear.Constant factor }
            )
        with :? System.OverflowException ->
            None

    let private lengthKey table = "len:" + table

    let private isLengthKey (key: string) =
        key.StartsWith("len:", System.StringComparison.Ordinal)

    let rec private linearForm (expr: Expr) : Linear option =
        match expr.Kind with
        | Integer value -> Some(constantLinear (int64 value))
        | Name name ->
            Some
                { Coefficients = Map.ofList [ name, 1L ]
                  Constant = 0L }
        | Member({ Kind = Name table }, "Length") ->
            Some
                { Coefficients = Map.ofList [ lengthKey table, 1L ]
                  Constant = 0L }
        | Binary(operator, left, right) ->
            match linearForm left, linearForm right with
            | Some leftLinear, Some rightLinear ->
                match operator with
                | "+" -> addLinear leftLinear rightLinear
                | "-" -> subtractLinear leftLinear rightLinear
                | "*" when leftLinear.Coefficients.IsEmpty -> scaleLinear leftLinear.Constant rightLinear
                | "*" when rightLinear.Coefficients.IsEmpty -> scaleLinear rightLinear.Constant leftLinear
                | _ -> None
            | _ -> None
        | Unary("-", operand) -> linearForm operand |> Option.bind (scaleLinear -1L)
        | _ -> None

    /// Evaluates an expression that is a compile-time integer constant after
    /// linear algebra (for example `2 * (1 + 3)`). Variables and table lengths
    /// keep the expression non-constant.
    let constantInt (expr: Expr) =
        linearForm expr
        |> Option.bind (fun linear ->
            if linear.Coefficients.IsEmpty then
                Some linear.Constant
            else
                None)

    let private comparisonForm (expr: Expr) =
        match expr.Kind with
        | Binary(operator, left, right) ->
            match linearForm left, linearForm right with
            | Some leftLinear, Some rightLinear ->
                match operator with
                | ">=" -> subtractLinear leftLinear rightLinear
                | ">" ->
                    subtractLinear leftLinear rightLinear
                    |> Option.bind (fun difference -> subtractLinear difference (constantLinear 1L))
                | "<=" -> subtractLinear rightLinear leftLinear
                | "<" ->
                    subtractLinear rightLinear leftLinear
                    |> Option.bind (fun difference -> subtractLinear difference (constantLinear 1L))
                | _ -> None
            | _ -> None
        | _ -> None

    let rec private conjunctions (expr: Expr) =
        match expr.Kind with
        | Binary("&&", left, right) -> conjunctions left @ conjunctions right
        | _ -> [ expr ]

    let private analyze (condition: Expr) =
        let lowerBounds =
            System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal)

        let upperBounds = ResizeArray<string * string>()

        for conjunct in conjunctions condition do
            match comparisonForm conjunct with
            | None -> ()
            | Some inequality ->
                for KeyValue(variable, coefficient) in inequality.Coefficients do
                    if not (isLengthKey variable) then
                        let hasOtherVariables =
                            inequality.Coefficients
                            |> Seq.exists (fun pair ->
                                pair.Key <> variable && not (isLengthKey pair.Key) && pair.Value <> 0L)

                        if not hasOtherVariables then
                            let lengthCoefficients =
                                inequality.Coefficients
                                |> Seq.filter (fun pair -> isLengthKey pair.Key)
                                |> Seq.toList

                            if coefficient > 0L then
                                let allLengthsNonPositive =
                                    lengthCoefficients |> List.forall (fun pair -> pair.Value <= 0L)

                                if allLengthsNonPositive && inequality.Constant < coefficient then
                                    lowerBounds.Add variable |> ignore
                            elif coefficient < 0L then
                                let anyLength = not lengthCoefficients.IsEmpty

                                if anyLength && inequality.Constant < 0L then
                                    for KeyValue(lengthAtom, lengthCoefficient) in inequality.Coefficients do
                                        if isLengthKey lengthAtom then
                                            let otherLengthsNonPositive =
                                                lengthCoefficients
                                                |> List.forall (fun pair -> pair.Key = lengthAtom || pair.Value <= 0L)

                                            if lengthCoefficient <= -coefficient && otherLengthsNonPositive then
                                                upperBounds.Add(variable, lengthAtom.Substring(4))

        lowerBounds, upperBounds

    /// Variables that the condition proves non-negative.
    let nonNegativeVariables (condition: Expr) =
        let lowerBounds, _ = analyze condition
        lowerBounds |> Seq.toList

    /// `(index, table)` upper-bound relations derived from the condition,
    /// without requiring a separate lower-bound proof.
    let tableUpperBounds (condition: Expr) =
        let _, upperBounds = analyze condition

        upperBounds |> Seq.distinct |> Seq.toList

    /// Returns `(index, table)` pairs for which `condition` proves both
    /// `index >= 0` and `index < table.Length`. Conditions are interpreted as
    /// conjunctions of comparisons; disjunctions and unsupported arithmetic are
    /// ignored rather than guessed.
    let tableBounds (condition: Expr) =
        let lowerBounds, upperBounds = analyze condition

        upperBounds
        |> Seq.filter (fun (variable, _) -> lowerBounds.Contains variable)
        |> Seq.distinct
        |> Seq.toList
