using Yenscript.Core;

namespace Yenscript.Cli.Rendering;

public static class DiagnosticRenderer
{
    private const int MaxLineLength = 120;

    public static void Render(TextWriter writer, string path, string source, Diagnostic diagnostic)
        => RenderAt(writer, path, source, diagnostic, 0);

    public static void RenderTree(
        TextWriter writer,
        string path,
        string source,
        DiagnosticTree.Tree tree,
        bool showCascades = true)
    {
        void RenderNode(DiagnosticTree.Node node, int depth)
        {
            RenderAt(writer, path, source, node.Diagnostic, depth * 2);
            if (!showCascades)
                return;

            foreach (var child in node.Children)
                RenderNode(child, depth + 1);
        }

        foreach (var root in tree.Roots)
            RenderNode(root, 0);
    }

    private static void RenderAt(
        TextWriter writer,
        string path,
        string source,
        Diagnostic diagnostic,
        int indent)
    {
        var pad = new string(' ', indent);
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
        var displayText = text;
        var displayColumn = column;
        var windowStart = 0;
        var leftEllipsisLength = 0;

        if (text.Length > MaxLineLength)
        {
            var contentWidth = MaxLineLength - 8;
            var caretIndex = Math.Clamp(column - 1, 0, Math.Max(0, text.Length - 1));
            windowStart = Math.Clamp(caretIndex - contentWidth / 2, 0, Math.Max(0, text.Length - contentWidth));
            var windowEnd = Math.Min(text.Length, windowStart + contentWidth);

            if (windowEnd == text.Length)
                windowStart = Math.Max(0, windowEnd - contentWidth);

            var leftEllipsis = windowStart > 0 ? "... " : "";
            var rightEllipsis = windowEnd < text.Length ? " ..." : "";
            leftEllipsisLength = leftEllipsis.Length;
            displayText = leftEllipsis + text[windowStart..windowEnd] + rightEllipsis;
            displayColumn = column - windowStart + leftEllipsisLength;
        }

        var label = diagnostic.Severity == Severity.Warning ? "warning" : "error";
        writer.WriteLine($"{pad}{label}[{diagnostic.Code}]: {diagnostic.Message.TrimEnd()}");
        writer.WriteLine($"{pad}  --> {displayPath}:{line}:{column}");
        writer.WriteLine($"{pad}   |");
        writer.WriteLine($"{pad}{line,2} | {displayText}");
        var prefix = displayText[..Math.Min(displayColumn - 1, displayText.Length)];
        var width = 1;

        var end = diagnostic.EndPosition?.Value;

        if (end is not null && end.Line == line && end.Column > column)
        {
            var displayEndColumn = end.Column - windowStart + leftEllipsisLength;
            width = Math.Min(displayEndColumn - displayColumn, Math.Max(1, displayText.Length - displayColumn + 1));
        }

        writer.WriteLine(
            $"{pad}   | {new string(prefix.Select(c => c == '\t' ? '\t' : ' ').ToArray())}{new string('^', width)}");
    }
}
