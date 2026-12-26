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

    let defaultOptions =
        { Level = OptimizationLevel.O2
          CollectMetrics = false }

    let pipelineName = "YenForge"

    let phasesForLevel level =
        match level with
        | OptimizationLevel.O0 -> []
        | OptimizationLevel.O1 -> [ "structured-cse"; "peephole" ]
        | OptimizationLevel.O2
        | OptimizationLevel.O3 -> WasmOptimizer.pipelinePhases

    let optimizeFunctionWithMetrics
        (options: ForgeOptions)
        (function': WasmFunction)
        =
        WasmOptimizer.optimizeFunctionWithPhases
            (phasesForLevel options.Level)
            function'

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
