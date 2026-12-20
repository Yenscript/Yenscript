using System.Runtime.InteropServices;

namespace Yenscript.Cli.Io;

/// Extracts the WABT wat2wasm binary embedded in the CLI assembly.
public static class EmbeddedTools
{
    private const string WindowsResource = "Yenscript.Cli.Tools.win-x64.wat2wasm.exe";
    private const string LinuxResource = "Yenscript.Cli.Tools.linux-x64.wat2wasm";
    private const string LinuxArm64Resource = "Yenscript.Cli.Tools.linux-arm64.wat2wasm";
    private const string MacOsArm64Resource = "Yenscript.Cli.Tools.osx-arm64.wat2wasm";

    /// Extracts the matching embedded wat2wasm executable into a new temporary
    /// directory. The caller owns the directory and should delete it after use.
    public static string ExtractWat2Wasm(out string directory)
    {
        string resource;
        string fileName;
        if (OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64)
        {
            resource = WindowsResource;
            fileName = "wat2wasm.exe";
        }
        else if (OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64)
        {
            resource = LinuxResource;
            fileName = "wat2wasm";
        }
        else if (OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
        {
            resource = LinuxArm64Resource;
            fileName = "wat2wasm";
        }
        else if (OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
        {
            resource = MacOsArm64Resource;
            fileName = "wat2wasm";
        }
        else
        {
            throw new IOException(
                "Embedded wat2wasm supports Windows/Linux x64, Linux arm64, and macOS arm64; " +
                "pass --wat2wasm with an explicit tool.");
        }

        using var stream = typeof(EmbeddedTools).Assembly.GetManifestResourceStream(resource)
            ?? throw new IOException("Embedded wat2wasm resource is missing: " + resource);
        directory = Directory.CreateTempSubdirectory("yenscript-wat2wasm-").FullName;
        var path = Path.Combine(directory, fileName);
        try
        {
            using (var output = File.Create(path))
                stream.CopyTo(output);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
            return path;
        }
        catch
        {
            try { Directory.Delete(directory, true); }
            catch { }
            throw;
        }
    }
}
