using Yenscript.Core;

namespace Yenscript.Cli.Rendering;

public static class DiagnosticRenderer
{
    public static void Render(TextWriter writer, string path, string source, Diagnostic diagnostic)
    {
        var line = Math.Max(1, diagnostic.Position.Line);
        var column = Math.Max(1, diagnostic.Position.Column);
        var file = diagnostic.File?.Value;
        var displayPath = file ?? path;

        if (file is not null
            && !string.Equals(file, path, StringComparison.OrdinalIgnoreCase)
            && File.Exists(file))
        {
            source = File.ReadAllText(file);
        }

        var lines = source.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var text = line <= lines.Length ? lines[line - 1] : "";
        var label = diagnostic.Severity == Severity.Warning ? "warning" : "error";
        writer.WriteLine($"{label}[{diagnostic.Code}]: {diagnostic.Message.TrimEnd()}");
        writer.WriteLine($"  --> {displayPath}:{line}:{column}");
        writer.WriteLine("   |");
        writer.WriteLine($"{line,2} | {text}");
        var prefix = text[..Math.Min(column - 1, text.Length)];
        var width = 1;

        var end = diagnostic.EndPosition?.Value;

        if (end is not null && end.Line == line && end.Column > column)
            width = Math.Min(end.Column - column, Math.Max(1, text.Length - column + 1));

        writer.WriteLine(
            $"   | {new string(prefix.Select(c => c == '\t' ? '\t' : ' ').ToArray())}{new string('^', width)}");
    }
}
