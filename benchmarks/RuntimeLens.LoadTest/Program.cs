using System.Globalization;
using RuntimeLens.LoadTest;

const string Usage = """
    Compares the same ASP.NET Core application with and without RuntimeLens under load.

    dotnet run -c Release --project benchmarks/RuntimeLens.LoadTest -- [options]

      --modes        none,memory,sqlite,sampled,offline   configurations to compare
      --rates        1000,5000,10000                      requests per second; full speed always follows
      --seconds      5                                    duration of one measurement
      --rounds       3                                    repetitions; the medians are reported
      --connections  64                                   parallel connections
    """;

// The application runs in its own process, so that its CPU time and allocations are not mixed with those of the load generator.
Console.OutputEncoding = System.Text.Encoding.UTF8;
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

if (args is ["--server", var mode, var port, var directory])
{
    await LoadTestServer.RunAsync(mode, int.Parse(port), directory);
    return 0;
}

var options = new Dictionary<string, string>
{
    ["--modes"] = "none,memory,sqlite,sampled,offline",
    ["--rates"] = "1000,5000,10000",
    ["--seconds"] = "5",
    ["--rounds"] = "3",
    ["--connections"] = "64"
};
for (var i = 0; i < args.Length; i += 2)
{
    if (i + 1 >= args.Length || !options.ContainsKey(args[i]))
    {
        Console.WriteLine(Usage);
        return args[i] is "--help" or "-h" ? 0 : 1;
    }
    options[args[i]] = args[i + 1];
}

await new LoadTestRunner(
    options["--modes"].Split(','),
    options["--rates"].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray(),
    TimeSpan.FromSeconds(double.Parse(options["--seconds"])),
    int.Parse(options["--rounds"]),
    int.Parse(options["--connections"])).RunAsync();
return 0;
