using System.Globalization;
using System.Text;

namespace Yenscript.Benchmarks;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length != 1)
        {
            Console.Error.WriteLine("usage: Yenscript.Benchmarks <arith|fib|sort|map_int|map_string|set_int|string_builder|allocations>");
            return 2;
        }

        switch (args[0])
        {
            case "arith": Arith(); break;
            case "fib": Fib(); break;
            case "sort": Sort(); break;
            case "map_int": MapInt(); break;
            case "map_string": MapString(); break;
            case "set_int": SetInt(); break;
            case "string_builder": StringBuilderBench(); break;
            case "allocations": Allocations(); break;
            default:
                Console.Error.WriteLine("unknown benchmark: " + args[0]);
                return 2;
        }

        return 0;
    }

    private static void Arith()
    {
        var sum = 0;
        for (var i = 0; i < 100_000_000; i += 1)
        {
            sum = sum + i * 3;
            if (sum >= 1_000_000_007) sum -= 1_000_000_007;
        }
        Console.WriteLine(sum);
    }

    private static int FibValue(int n)
    {
        if (n < 2) return n;
        return FibValue(n - 1) + FibValue(n - 2);
    }

    private static void Fib() => Console.WriteLine(FibValue(39));

    private static void Sort()
    {
        const int n = 10000;
        var a = new int[n];
        for (var i = 0; i < n; i += 1)
            a[i] = (i * 7919 + 13) % 100000;

        for (var i = 1; i < n; i += 1)
        {
            var key = a[i];
            var j = i - 1;
            while (j >= 0 && a[j] > key)
            {
                a[j + 1] = a[j];
                j -= 1;
            }
            a[j + 1] = key;
        }

        var checksum = 0;
        for (var i = 0; i < n; i += 1)
            checksum = (checksum + a[i] * (i % 17 + 1)) % 1_000_000_007;
        Console.WriteLine(checksum);
    }

    private static void MapInt()
    {
        const int n = 500000;
        var m = new Dictionary<int, int>(n);
        for (var i = 0; i < n; i += 1)
            m[i] = i * 2;

        var sum = 0;
        for (var i = 0; i < n; i += 1)
            sum = (sum + m[i]) % 1_000_000_007;
        for (var i = 0; i < 50000; i += 1)
            m[i] = m[i] + 1;
        for (var i = 0; i < n; i += 1)
            sum = (sum + m[i]) % 1_000_000_007;
        Console.WriteLine(sum);
    }

    private static void MapString()
    {
        const int n = 200000;
        var m = new Dictionary<string, int>(n);
        for (var i = 0; i < n; i += 1)
            m["key-" + i.ToString(CultureInfo.InvariantCulture)] = i;

        var sum = 0;
        for (var i = 0; i < n; i += 1)
        {
            var key = "key-" + i.ToString(CultureInfo.InvariantCulture);
            sum = (sum + m[key]) % 1_000_000_007;
        }
        Console.WriteLine(sum);
    }

    private static void SetInt()
    {
        const int n = 1_000_000;
        var s = new HashSet<int>();
        for (var i = 0; i < n; i += 1)
            s.Add(i * 7);

        var hits = 0;
        for (var i = 0; i < n; i += 1)
            if (s.Contains(i * 3)) hits += 1;
        Console.WriteLine(hits);
    }

    private static void StringBuilderBench()
    {
        var sb = new StringBuilder();
        for (var i = 0; i < 2_000_000; i += 1)
            sb.Append("abcdefghij");
        var text = sb.ToString();
        var checksum = text.Length + text[0] * 1000 + text[text.Length - 1] * 1000000;
        Console.WriteLine(checksum);
    }

    private static void Allocations()
    {
        var total = 0;
        for (var i = 0; i < 2_000_000; i += 1)
        {
            var s = "v-" + (i % 1000).ToString(CultureInfo.InvariantCulture);
            total += s.Length;
        }
        Console.WriteLine(total);
    }
}
