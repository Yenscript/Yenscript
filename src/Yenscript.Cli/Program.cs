using System.CommandLine;
using Yenscript.Cli.Commands;
using Yenscript.Core;

namespace Yenscript.Cli;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        var root = new RootCommand("Yenscript - compile typed .ys programs to WebAssembly.");
        var build = new Command("build", "Compile one source file to .wasm, .wat and .meta.json.");
        var source = new Argument<string>("file.ys");
        var output = new Option<string>("-o", "--out") { Required = true };
        var assembler = new Option<string?>("--wat2wasm")
        {
            Description = "Optional external wat2wasm executable; defaults to the embedded WABT 1.0.42 binary."
        };
        var hideCascades = new Option<bool>("--hide-cascades")
        {
            Description = "Show only root/independent diagnostics and hide cascading errors."
        };
        static Option<int> budgetOption(string name, string description, int defaultValue) =>
            new(name)
            {
                Description = description,
                DefaultValueFactory = _ => defaultValue
            };
        var buildMaxSource = budgetOption("--max-source-bytes", "Maximum UTF-8 bytes in the main source.",
            CompileBudgets.Default.MaxSourceBytes);
        var buildMaxPackages = budgetOption("--max-package-bytes", "Maximum UTF-8 bytes across packages and modules.",
            CompileBudgets.Default.MaxPackageBytes);
        var buildMaxGenerics = budgetOption("--max-generic-specializations",
            "Maximum generated generic specializations.", CompileBudgets.Default.MaxGenericSpecializations);
        build.Arguments.Add(source);
        build.Options.Add(output);
        build.Options.Add(assembler);
        build.Options.Add(hideCascades);
        build.Options.Add(buildMaxSource);
        build.Options.Add(buildMaxPackages);
        build.Options.Add(buildMaxGenerics);
        build.SetAction((parse, token) =>
        {
            var budgets = new CompileBudgets(parse.GetValue(buildMaxSource), parse.GetValue(buildMaxPackages),
                parse.GetValue(buildMaxGenerics), token);
            return WasmBuildCommand.RunAsync(parse.GetValue(source)!,
                parse.GetValue(output)!, parse.GetValue(assembler), Console.Error, token, Console.Error,
                !parse.GetValue(hideCascades), budgets);
        });
        root.Subcommands.Add(build);
        var check = new Command("check", "Parse, type-check and lower without assembling or writing files.");
        var checkSource = new Argument<string>("file.ys");
        check.Arguments.Add(checkSource);
        check.Options.Add(hideCascades);
        var checkMaxSource = budgetOption("--max-source-bytes", "Maximum UTF-8 bytes in the main source.",
            CompileBudgets.Default.MaxSourceBytes);
        var checkMaxPackages = budgetOption("--max-package-bytes", "Maximum UTF-8 bytes across packages and modules.",
            CompileBudgets.Default.MaxPackageBytes);
        var checkMaxGenerics = budgetOption("--max-generic-specializations",
            "Maximum generated generic specializations.", CompileBudgets.Default.MaxGenericSpecializations);
        check.Options.Add(checkMaxSource);
        check.Options.Add(checkMaxPackages);
        check.Options.Add(checkMaxGenerics);
        check.SetAction((parse, token) =>
        {
            var budgets = new CompileBudgets(parse.GetValue(checkMaxSource), parse.GetValue(checkMaxPackages),
                parse.GetValue(checkMaxGenerics), token);
            return Task.FromResult(WasmBuildCommand.Check(
                parse.GetValue(checkSource)!, Console.Error, Console.Error, !parse.GetValue(hideCascades), token, budgets));
        });
        root.Subcommands.Add(check);
        return await root.Parse(args).InvokeAsync();
    }
}
