using Xunit;
using Yenscript.Cli.Io;

namespace Yenscript.Cli.Tests;

public sealed class MetadataFuzzTests
{
    private static readonly byte[][] Seeds =
    [
        [0, 97, 115, 109, 1, 0, 0, 0],
        [0, 97, 115, 109, 1, 0, 0, 0, 1, 4, 1, 96, 0, 0, 3, 2, 1, 0, 10, 5, 1, 3, 0, 1, 11],
        [
            0, 97, 115, 109, 1, 0, 0, 0,
            1, 4, 1, 0x60, 0, 0,
            3, 2, 1, 0,
            10, 10, 1, 8, 0, 0x43, 0, 0, 0, 0, 0x1a, 0x0b
        ],
        [0, 97, 115, 109, 1, 0, 0, 0, 7, 7, 1, 3, 97, 100, 100, 0, 0],
    ];

    [Fact]
    public void MetadataReaderSurvivesMalformedBinaryMutations()
    {
        var random = new Random(0x5EED);
        const string wat = "nop ;; ys:4:7:4:8";

        for (var iteration = 0; iteration < 5000; iteration++)
        {
            var bytes = Seeds[random.Next(Seeds.Length)].ToArray();
            var mutations = random.Next(1, 9);

            for (var mutation = 0; mutation < mutations; mutation++)
            {
                switch (random.Next(5))
                {
                    case 0 when bytes.Length > 0:
                        bytes[random.Next(bytes.Length)] ^= (byte)random.Next(1, 256);
                        break;
                    case 1 when bytes.Length > 0:
                        bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
                        break;
                    case 2 when bytes.Length > 8:
                        Array.Resize(ref bytes, random.Next(0, bytes.Length));
                        break;
                    case 3:
                        if (bytes.Length < 4096)
                        {
                            var extension = new byte[random.Next(1, 17)];
                            random.NextBytes(extension);
                            bytes = [.. bytes, .. extension];
                        }
                        break;
                    case 4 when bytes.Length > 0:
                        var index = random.Next(bytes.Length);
                        bytes[index] = (byte)(bytes[index] + 1);
                        break;
                }
            }

            try
            {
                WasmMetadata.Create(bytes, wat, "main.ys", "");
            }
            catch (IOException)
            {
                // Malformed input is expected to be rejected with the metadata
                // reader's documented boundary error.
            }
            catch (Exception error)
            {
                throw new Xunit.Sdk.XunitException(
                    $"Metadata reader leaked {error.GetType().Name} at mutation {iteration}: {error.Message}");
            }
        }
    }

    [Fact]
    public void MetadataReaderRejectsRandomBinaryNoise()
    {
        var random = new Random(0xBADF00D);
        for (var iteration = 0; iteration < 1000; iteration++)
        {
            var bytes = new byte[random.Next(0, 512)];
            random.NextBytes(bytes);

            try
            {
                WasmMetadata.Create(bytes, "", "main.ys", "");
            }
            catch (IOException)
            {
            }
            catch (Exception error)
            {
                throw new Xunit.Sdk.XunitException(
                    $"Metadata reader leaked {error.GetType().Name} for random input {iteration}: {error.Message}");
            }
        }
    }
}
