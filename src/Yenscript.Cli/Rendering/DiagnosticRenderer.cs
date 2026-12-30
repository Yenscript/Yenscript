using System.Globalization;
using Yenscript.Core;

namespace Yenscript.Cli.Rendering;

public static class DiagnosticRenderer
{
    private const int MaxLineLength = 120;

    private const string AnsiReset = "\u001b[0m";
    private const string AnsiBoldRed = "\u001b[1;31m";
    private const string AnsiYellow = "\u001b[1;33m";
    private const string AnsiCyan = "\u001b[36m";
    private const string AnsiGray = "\u001b[90m";

    public static void Render(
        TextWriter writer,
        string path,
        string source,
        Diagnostic diagnostic,
        bool? color = null)
        => RenderAt(writer, path, source, diagnostic, "", "", ShouldUseColor(writer, color));

    public static void RenderTree(
        TextWriter writer,
        string path,
        string source,
        DiagnosticTree.Tree tree,
        bool showCascades = true,
        bool? color = null)
    {
        var useColor = ShouldUseColor(writer, color);

        void RenderNode(DiagnosticTree.Node node, string basePrefix, bool root, bool isLast)
        {
            var branch = root ? "" : isLast ? "╰─ " : "├─ ";
            var continuation = root ? basePrefix : basePrefix + (isLast ? "   " : "│  ");

            RenderAt(writer, path, source, node.Diagnostic, basePrefix + branch, continuation, useColor);

            if (!showCascades)
                return;

            for (var index = 0; index < node.Children.Length; index++)
                RenderNode(node.Children[index], continuation, false, index == node.Children.Length - 1);
        }

        for (var index = 0; index < tree.Roots.Length; index++)
        {
            if (index > 0)
                writer.WriteLine();

            RenderNode(tree.Roots[index], "", true, index == tree.Roots.Length - 1);
        }
    }

    private static string Paint(bool useColor, string ansi, string text)
        => useColor ? ansi + text + AnsiReset : text;

    private static bool ShouldUseColor(TextWriter writer, bool? color)
    {
        if (color.HasValue)
            return color.Value;

        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR")))
            return false;

        if (string.Equals(Environment.GetEnvironmentVariable("TERM"), "dumb", StringComparison.OrdinalIgnoreCase))
            return false;

        if (ReferenceEquals(writer, Console.Error))
            return !Console.IsErrorRedirected;

        if (ReferenceEquals(writer, Console.Out))
            return !Console.IsOutputRedirected;

        return false;
    }

    private static void RenderAt(
        TextWriter writer,
        string path,
        string source,
        Diagnostic diagnostic,
        string headerPrefix,
        string continuationPrefix,
        bool color)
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

        var isWarning = diagnostic.Severity == Severity.Warning;
        var label = isWarning ? "warning" : "error";
        var severityColor = isWarning ? AnsiYellow : AnsiBoldRed;

        var header =
            Paint(color, severityColor, label)
            + Paint(color, AnsiCyan, "[" + diagnostic.Code + "]")
            + ": "
            + diagnostic.Message.TrimEnd();

        writer.WriteLine(headerPrefix + header);
        writer.WriteLine(
            continuationPrefix
            + Paint(color, AnsiGray, "  --> " + displayPath + ":" + line + ":" + column));

        var lineNumber = line.ToString(CultureInfo.InvariantCulture);
        var numberWidth = Math.Max(2, lineNumber.Length);
        var numberPad = new string(' ', numberWidth);
        var gutter = Paint(color, AnsiGray, numberPad + " |");

        writer.WriteLine(continuationPrefix + gutter);
        writer.WriteLine(
            continuationPrefix
            + Paint(color, AnsiGray, lineNumber.PadLeft(numberWidth) + " | ")
            + displayText);

        var prefix = displayText[..Math.Min(displayColumn - 1, displayText.Length)];
        var width = 1;

        var end = diagnostic.EndPosition?.Value;

        if (end is not null && end.Line == line && end.Column > column)
        {
            var displayEndColumn = end.Column - windowStart + leftEllipsisLength;
            width = Math.Max(
                1,
                Math.Min(displayEndColumn - displayColumn, Math.Max(1, displayText.Length - displayColumn + 1)));
        }

        writer.WriteLine(
            continuationPrefix
            + Paint(color, AnsiGray, numberPad + " | ")
            + new string(prefix.Select(c => c == '\t' ? '\t' : ' ').ToArray())
            + Paint(color, severityColor, new string('^', width)));
    }
}
