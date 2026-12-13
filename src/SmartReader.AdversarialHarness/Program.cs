using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using SmartReader;
using SmartReader.AdversarialHarness;

var compactJson = new JsonSerializerOptions
{
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase
};

if (args.Length == 0 || args[0] is "-h" or "--help")
{
    PrintUsage();
    return args.Length == 0 ? 2 : 0;
}

try
{
    switch (args[0])
    {
        case "case":
        {
            if (args.Length < 2)
                return PrintError("Missing case name.");

            var probeCase = ProbeCases.Find(args[1]);
            if (probeCase is null)
                return PrintError($"Unknown case '{args[1]}'.");

            var outcome = await probeCase.Run().ConfigureAwait(false);
            Console.WriteLine(JsonSerializer.Serialize(outcome, compactJson));
            return 0;
        }

        case "depth-probe":
        {
            if (args.Length < 4)
                return PrintError("Usage: depth-probe <div|noscript> <depth> <stack-size-bytes>");

            var outcome = ProbeCases.RunDepthProbe(args[1], int.Parse(args[2]), int.Parse(args[3]));
            Console.WriteLine(JsonSerializer.Serialize(outcome, compactJson));
            return 0;
        }

        case "dom-depth-probe":
        {
            if (args.Length < 3)
                return PrintError("Usage: dom-depth-probe <depth> <stack-size-bytes>");

            var outcome = ProbeCases.RunDomDepthProbe(int.Parse(args[1]), int.Parse(args[2]));
            Console.WriteLine(JsonSerializer.Serialize(outcome, compactJson));
            return 0;
        }

        case "anglesharp-probe":
        {
            if (args.Length < 4)
                return PrintError("Usage: anglesharp-probe <operation> <depth> <stack-size-bytes>");

            var outcome = ProbeCases.RunAngleSharpProbe(args[1], int.Parse(args[2]), int.Parse(args[3]));
            Console.WriteLine(JsonSerializer.Serialize(outcome, compactJson));
            return 0;
        }

        case "baseline":
        {
            var outputPath = GetOptionValue(args, "--output") ?? "adversarial-baseline.json";
            var selectedNames = GetOptionValue(args, "--cases")?
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var selectedCases = ProbeCases.All
                .Where(probeCase => selectedNames is null || selectedNames.Contains(probeCase.Name))
                .ToArray();

            if (selectedCases.Length == 0)
                return PrintError("No baseline cases matched the requested filter.");

            var results = new List<ProbeOutcome>();
            foreach (var probeCase in selectedCases)
            {
                results.Add(await RunChildCaseAsync(probeCase).ConfigureAwait(false));
            }

            var document = new
            {
                generatedAtUtc = DateTimeOffset.UtcNow,
                runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                smartReaderVersion = typeof(Reader).Assembly.GetName().Version?.ToString(),
                angleSharpVersion = typeof(AngleSharp.Html.Parser.HtmlParser).Assembly.GetName().Version?.ToString(),
                caseCount = results.Count,
                cases = results
            };

            var fullPath = Path.GetFullPath(outputPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            await File.WriteAllTextAsync(fullPath, JsonSerializer.Serialize(document, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                WriteIndented = true
            })).ConfigureAwait(false);

            Console.WriteLine($"Wrote {results.Count} adversarial baseline results to {fullPath}");
            return 0;
        }

        default:
            return PrintError($"Unknown command '{args[0]}'.");
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex);
    return 1;
}

static void PrintUsage()
{
    Console.WriteLine("""
SmartReader adversarial reproduction harness

Commands:
  case <name>                                      Run one registered probe in this process and write one JSON line.
  depth-probe <div|noscript> <depth> <stack-size>  Run a parsed-markup SmartReader depth probe on a sized thread.
  dom-depth-probe <depth> <stack-size>             Run an iteratively-built DOM SmartReader depth probe.
  anglesharp-probe <operation> <depth> <stack>     Run one AngleSharp recursion probe on a sized thread.
  baseline [--output path] [--cases a,b]           Run registered probes out-of-process and write a baseline JSON file.

Registered cases:
""");
    foreach (var probeCase in ProbeCases.All)
        Console.WriteLine($"  {probeCase.Name} ({probeCase.Category}, timeout {probeCase.TimeoutMilliseconds} ms)");
}

static int PrintError(string message)
{
    Console.Error.WriteLine(message);
    return 2;
}

static string? GetOptionValue(string[] arguments, string option)
{
    for (var i = 0; i < arguments.Length - 1; i++)
    {
        if (string.Equals(arguments[i], option, StringComparison.OrdinalIgnoreCase))
            return arguments[i + 1];
    }

    return null;
}

static async Task<ProbeOutcome> RunChildCaseAsync(ProbeCaseDefinition probeCase)
{
    var harnessAssembly = Assembly.GetExecutingAssembly().Location;
    var processPath = Environment.ProcessPath;
    var useAppHost = !string.IsNullOrEmpty(processPath)
        && !Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase);

    var startInfo = new ProcessStartInfo
    {
        FileName = useAppHost ? processPath! : (Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? processPath ?? "dotnet"),
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true
    };

    if (!useAppHost)
        startInfo.ArgumentList.Add(harnessAssembly);

    startInfo.ArgumentList.Add("case");
    startInfo.ArgumentList.Add(probeCase.Name);

    using var process = new Process { StartInfo = startInfo };
    var startedAt = Stopwatch.GetTimestamp();

    try
    {
        if (!process.Start())
        {
            return ChildInfrastructureFailure(probeCase, "Process.Start returned false.");
        }
    }
    catch (Exception ex)
    {
        return ChildInfrastructureFailure(probeCase, ex.Message, ex.GetType().FullName);
    }

    var stdoutTask = process.StandardOutput.ReadToEndAsync();
    var stderrTask = process.StandardError.ReadToEndAsync();
    var timedOut = false;

    try
    {
        using var timeout = new CancellationTokenSource(probeCase.TimeoutMilliseconds);
        await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
    }
    catch (OperationCanceledException)
    {
        timedOut = true;
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch
        {
        }

        try
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
        }
        catch
        {
        }
    }

    var stdout = await stdoutTask.ConfigureAwait(false);
    var stderr = await stderrTask.ConfigureAwait(false);
    var elapsed = (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
    var exitCode = process.HasExited ? process.ExitCode : (int?)null;

    if (timedOut)
    {
        return new ProbeOutcome
        {
            Name = probeCase.Name,
            Category = probeCase.Category,
            Status = "timed-out",
            ExitCode = exitCode,
            ElapsedMilliseconds = elapsed,
            ErrorMessage = $"The child process did not finish within {probeCase.TimeoutMilliseconds} ms.",
            Details = new Dictionary<string, object?>
            {
                ["stdout"] = TruncateProcessOutput(stdout),
                ["stderr"] = TruncateProcessOutput(stderr)
            }
        };
    }

    var firstJsonLine = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => line.Trim())
        .FirstOrDefault(line => line.StartsWith('{'));

    if (firstJsonLine is not null)
    {
        try
        {
            var outcome = JsonSerializer.Deserialize<ProbeOutcome>(firstJsonLine, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            }) ?? new ProbeOutcome { Name = probeCase.Name, Category = probeCase.Category, Status = "failed" };

            outcome.ExitCode = exitCode;
            if (outcome.ElapsedMilliseconds == 0)
                outcome.ElapsedMilliseconds = elapsed;

            if (!string.IsNullOrWhiteSpace(stderr))
                outcome.Details["stderr"] = TruncateProcessOutput(stderr);

            return outcome;
        }
        catch (JsonException ex)
        {
            return ChildInfrastructureFailure(probeCase, ex.Message, ex.GetType().FullName, exitCode, elapsed, stdout, stderr);
        }
    }

    return new ProbeOutcome
    {
        Name = probeCase.Name,
        Category = probeCase.Category,
        Status = exitCode is 0 ? "failed" : "crashed",
        ExitCode = exitCode,
        ElapsedMilliseconds = elapsed,
        ErrorType = exitCode is 0 ? null : "ProcessCrash",
        ErrorMessage = exitCode is 0
            ? "The child process completed without writing a probe result."
            : $"The child process exited with code {exitCode} without writing a probe result.",
        Details = new Dictionary<string, object?>
        {
            ["stdout"] = TruncateProcessOutput(stdout),
            ["stderr"] = TruncateProcessOutput(stderr)
        }
    };
}

static ProbeOutcome ChildInfrastructureFailure(
    ProbeCaseDefinition probeCase,
    string message,
    string? errorType = null,
    int? exitCode = null,
    long elapsedMilliseconds = 0,
    string? stdout = null,
    string? stderr = null)
{
    return new ProbeOutcome
    {
        Name = probeCase.Name,
        Category = probeCase.Category,
        Status = "failed",
        ExitCode = exitCode,
        ElapsedMilliseconds = elapsedMilliseconds,
        ErrorType = errorType ?? "HarnessInfrastructureError",
        ErrorMessage = message,
        Details = new Dictionary<string, object?>
        {
            ["stdout"] = TruncateProcessOutput(stdout),
            ["stderr"] = TruncateProcessOutput(stderr)
        }
    };
}

static string? TruncateProcessOutput(string? value)
{
    if (value is null)
        return null;

    const int limit = 2_000;
    return value.Length <= limit ? value : value[..limit] + "…";
}
