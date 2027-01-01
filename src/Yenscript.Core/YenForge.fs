namespace Yenscript.Core

/// Public entry point for the Yenscript optimizing pipeline.
/// The current backend runs the typed Wasm IR phases exposed by WasmOptimizer;
/// higher levels are reserved for the future SSA/LTO pipeline.
module YenForge =
    type OptimizationLevel =
        | O0
        | O1
        | O2
        | O3

    type ForgeOptions =
        { Level: OptimizationLevel
          CollectMetrics: bool }

    type AnalysisMetrics =
        { Values: int
          Definitions: int
          Phis: int
          ValueNumbers: int
          RedundantValueNumbers: int
          UnresolvedUses: int
          UnresolvedOperands: int
          UnsupportedInstructions: int }

    type FunctionAnalysis =
        { Name: string
          Metrics: AnalysisMetrics }

    type ModuleAnalysis =
        { Functions: FunctionAnalysis list
          Totals: AnalysisMetrics }

    let defaultOptions =
        { Level = OptimizationLevel.O3
          CollectMetrics = false }

    let pipelineName = "YenForge"

    let private wasmPhasesForLevel level =
        match level with
        | OptimizationLevel.O0 -> []
        | OptimizationLevel.O1 -> [ "structured-cse"; "peephole" ]
        | OptimizationLevel.O2
        | OptimizationLevel.O3 -> WasmOptimizer.pipelinePhases

    let private rangeOptimize (function': WasmFunction) =
        if WasmOptimizer.countInstructions function'.Body > 8192 then
            function', 0
        else
            ForgeCheckedArithmetic.eliminate function'

    let phasesForLevel level =
        match level with
        | OptimizationLevel.O1 -> wasmPhasesForLevel level @ [ "range-checked-arithmetic"; "post-range-peephole" ]
        | OptimizationLevel.O2
        | OptimizationLevel.O3 ->
            wasmPhasesForLevel level
            @ [ "range-checked-arithmetic"; "post-range-peephole"; "ssa-value-numbering" ]
        | _ -> wasmPhasesForLevel level

    let optimizeFunctionWithMetrics (options: ForgeOptions) (function': WasmFunction) =
        let baseResult =
            WasmOptimizer.optimizeFunctionWithPhases (wasmPhasesForLevel options.Level) function'

        match options.Level with
        | OptimizationLevel.O0 -> baseResult
        | OptimizationLevel.O2
        | OptimizationLevel.O3 ->
            let before = WasmOptimizer.countInstructions baseResult.Function.Body

            let rangeOptimized, _ = rangeOptimize baseResult.Function
            let rangeAfter = WasmOptimizer.countInstructions rangeOptimized.Body

            let cleaned = WasmOptimizer.runOptimizationPhase "peephole" rangeOptimized
            let cleanedAfter = WasmOptimizer.countInstructions cleaned.Body

            let instructionLimit, maxChanges =
                match options.Level with
                | OptimizationLevel.O2 -> 2048, 16
                | OptimizationLevel.O3 -> 8192, 64
                | _ -> 0, 0

            let transformed, after =
                if cleanedAfter <= instructionLimit then
                    let transformed, _ = ForgeGvn.eliminateWithLimit maxChanges cleaned
                    transformed, WasmOptimizer.countInstructions transformed.Body
                else
                    cleaned, cleanedAfter

            { Function = transformed
              Metrics =
                baseResult.Metrics
                @ [ { Name = "range-checked-arithmetic"
                      InstructionsBefore = before
                      InstructionsAfter = rangeAfter } ]
                @ [ { Name = "post-range-peephole"
                      InstructionsBefore = rangeAfter
                      InstructionsAfter = cleanedAfter } ]
                @ [ { Name = "ssa-value-numbering"
                      InstructionsBefore = cleanedAfter
                      InstructionsAfter = after } ] }
        | OptimizationLevel.O1 ->
            let before = WasmOptimizer.countInstructions baseResult.Function.Body
            let rangeOptimized, _ = rangeOptimize baseResult.Function
            let rangeAfter = WasmOptimizer.countInstructions rangeOptimized.Body

            let cleaned = WasmOptimizer.runOptimizationPhase "peephole" rangeOptimized

            { Function = cleaned
              Metrics =
                baseResult.Metrics
                @ [ { Name = "range-checked-arithmetic"
                      InstructionsBefore = before
                      InstructionsAfter = rangeAfter } ]
                @ [ { Name = "post-range-peephole"
                      InstructionsBefore = rangeAfter
                      InstructionsAfter = WasmOptimizer.countInstructions cleaned.Body } ] }

    let optimizeFunction (options: ForgeOptions) (function': WasmFunction) =
        (optimizeFunctionWithMetrics options function').Function

    let formatTrace (result: WasmOptimizer.OptimizationResult) =
        result.Metrics
        |> List.map (fun metric ->
            metric.Name
            + ": "
            + string metric.InstructionsBefore
            + " -> "
            + string metric.InstructionsAfter)
        |> String.concat "\n"

    let analyzeFunction (function': WasmFunction) =
        let useDef = ForgeUseDef.analyze function'
        let ssa = ForgeSsa.build useDef
        let values = ForgeValues.analyzeWithSsa function' ssa
        let numbered = ForgeValueNumbering.number values

        { Values = values.Values.Length
          Definitions = ssa.Definitions.Length
          Phis = ssa.Phis.Length
          ValueNumbers = numbered.Numbers.Length
          RedundantValueNumbers = numbered.Redundant
          UnresolvedUses = ssa.UnresolvedUses
          UnresolvedOperands = values.UnresolvedOperands
          UnsupportedInstructions = values.UnsupportedInstructions }

    let analyzeFunctions (functions: WasmFunction list) =
        let analyzed =
            functions
            |> List.map (fun function' ->
                { Name = function'.Name
                  Metrics = analyzeFunction function' })

        let sum pick =
            analyzed |> List.sumBy (fun entry -> pick entry.Metrics)

        { Functions = analyzed
          Totals =
            { Values = sum (fun metrics -> metrics.Values)
              Definitions = sum (fun metrics -> metrics.Definitions)
              Phis = sum (fun metrics -> metrics.Phis)
              ValueNumbers = sum (fun metrics -> metrics.ValueNumbers)
              RedundantValueNumbers = sum (fun metrics -> metrics.RedundantValueNumbers)
              UnresolvedUses = sum (fun metrics -> metrics.UnresolvedUses)
              UnresolvedOperands = sum (fun metrics -> metrics.UnresolvedOperands)
              UnsupportedInstructions = sum (fun metrics -> metrics.UnsupportedInstructions) } }

    let formatAnalysisTrace (analysis: ModuleAnalysis) =
        [ for entry in analysis.Functions do
              entry.Name
              + ": values="
              + string entry.Metrics.Values
              + ", phis="
              + string entry.Metrics.Phis
              + ", redundant-values="
              + string entry.Metrics.RedundantValueNumbers
              + ", unresolved-operands="
              + string entry.Metrics.UnresolvedOperands ]
        |> String.concat "\n"
