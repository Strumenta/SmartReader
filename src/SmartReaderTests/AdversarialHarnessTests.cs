using SmartReader.AdversarialHarness;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace SmartReaderTests
{
    public class AdversarialHarnessTests
    {
        [Fact]
        public void TestDeepFixturesHaveExpectedShape()
        {
            var deepDocument = AdversarialFixtures.CreateDeepNestingDocument(32);
            Assert.Equal(32, CountOccurrences(deepDocument, "<div>"));
            Assert.Equal(32, CountOccurrences(deepDocument, "</div>"));
            Assert.Contains("deeply nested leaf text", deepDocument);

            var noscriptDocument = AdversarialFixtures.CreateNoscriptDeepChainDocument(16);
            Assert.Contains("<noscript>", noscriptDocument);
            Assert.Contains("real.jpg", noscriptDocument);
            Assert.Contains("placeholder.jpg", noscriptDocument);
            Assert.Equal(16, CountOccurrences(noscriptDocument, "<div>"));
        }

        [Fact]
        public void TestRegisteredCasesCoverPhase0Reproductions()
        {
            var names = ProbeCases.All.Select(probeCase => probeCase.Name).ToHashSet(StringComparer.Ordinal);

            string[] requiredCases =
            {
                "smartreader-depth-div-256k",
                "smartreader-depth-div-1m",
                "smartreader-depth-noscript-256k",
                "smartreader-depth-noscript-1m",
                "smartreader-depth-dom-div-256k",
                "smartreader-depth-dom-div-1m",
                "anglesharp-parse-256k",
                "anglesharp-inner-html-256k",
                "anglesharp-text-content-256k",
                "anglesharp-get-elements-by-tag-name-256k",
                "anglesharp-query-selector-all-256k",
                "anglesharp-descendants-256k",
                "anglesharp-dispose-256k",
                "anglesharp-get-title-256k",
                "robustness-malformed-hreflang",
                "robustness-jsonld-object-context-missing-vocab",
                "robustness-jsonld-type-array",
                "robustness-invalid-url-date-2024-13",
                "robustness-invalid-url-date-0000-01",
                "robustness-preset-readability-score-invalid",
                "robustness-preset-readability-score-huge",
                "robustness-preset-datatable-true",
                "robustness-credential-leak",
                "robustness-preclean-text-constructor",
                "robustness-maxelems-noscript-bypass",
                "performance-giant-srcset",
                "performance-giant-class",
                "performance-giant-meta",
                "performance-giant-og-title",
                "performance-huge-title-h2-textsimilarity",
                "performance-testfile1",
                "performance-testfile2",
                "network-malformed-charset",
                "robustness-invalid-user-agent",
                "network-huge-body-unbounded",
                "network-slow-drip-cancellation",
                "network-redirect-loop",
                "network-cookie-roundtrip",
                "network-non-image-conversion",
                "network-data-uri-image-probe",
                "security-active-content-survival"
            };

            foreach (var requiredCase in requiredCases)
                Assert.Contains(requiredCase, names);
        }

        [Fact]
        public async Task TestDepthProbeRunsOutOfProcess()
        {
            var result = await RunHarnessAsync("depth-probe", "div", "32", (256 * 1024).ToString());

            Assert.Equal(0, result.ExitCode);
            var outcome = DeserializeOutcome(result.StandardOutput);
            Assert.Equal("completed", outcome.Status);
            Assert.Equal(32, GetInt32Detail(outcome, "inputDepth"));
            Assert.Equal(256 * 1024, GetInt32Detail(outcome, "stackSize"));
        }

        [Fact]
        public async Task TestAngleSharpProbeRunsOutOfProcess()
        {
            var result = await RunHarnessAsync("anglesharp-probe", "text-content", "32", (256 * 1024).ToString());

            Assert.Equal(0, result.ExitCode);
            var outcome = DeserializeOutcome(result.StandardOutput);
            Assert.Equal("completed", outcome.Status);
            Assert.Equal("text-content", GetStringDetail(outcome, "operation"));
            Assert.Equal(32, GetInt32Detail(outcome, "depth"));
        }

        [Fact]
        public async Task TestBaselineModeRunsCasesOutOfProcessAndWritesJson()
        {
            var outputPath = Path.Combine(Path.GetTempPath(), "smartreader-adversarial-" + Guid.NewGuid().ToString("N") + ".json");

            try
            {
                var result = await RunHarnessAsync(
                    "baseline",
                    "--cases",
                    "robustness-invalid-url-date-2024-13",
                    "--output",
                    outputPath);

                Assert.Equal(0, result.ExitCode);
                Assert.True(File.Exists(outputPath));

                using var document = JsonDocument.Parse(File.ReadAllText(outputPath));
                var probe = document.RootElement.GetProperty("cases")[0];
                Assert.Equal("robustness-invalid-url-date-2024-13", probe.GetProperty("name").GetString());
                Assert.Equal("completed", probe.GetProperty("status").GetString());
                Assert.Equal(0, probe.GetProperty("exitCode").GetInt32());
                Assert.Equal(
                    "System.ArgumentOutOfRangeException",
                    probe.GetProperty("details").GetProperty("articleErrorType").GetString());
            }
            finally
            {
                if (File.Exists(outputPath))
                    File.Delete(outputPath);
            }
        }

        private static int CountOccurrences(string value, string needle)
        {
            var count = 0;
            var index = 0;
            while ((index = value.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
            {
                count++;
                index += needle.Length;
            }

            return count;
        }

        private static ProbeOutcome DeserializeOutcome(string stdout)
        {
            var line = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(value => value.Trim())
                .First(value => value.StartsWith('{'));

            return JsonSerializer.Deserialize<ProbeOutcome>(line, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            }) ?? throw new InvalidOperationException("The harness did not produce a probe outcome.");
        }

        private static int GetInt32Detail(ProbeOutcome outcome, string name)
        {
            return ((JsonElement)outcome.Details[name]!).GetInt32();
        }

        private static string GetStringDetail(ProbeOutcome outcome, string name)
        {
            return ((JsonElement)outcome.Details[name]!).GetString()!;
        }

        private static async Task<(int ExitCode, string StandardOutput, string StandardError)> RunHarnessAsync(params string[] args)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add(FindHarnessAssembly());
            foreach (var arg in args)
                startInfo.ArgumentList.Add(arg);

            using var process = new Process { StartInfo = startInfo };
            process.Start();

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            var exitTask = process.WaitForExitAsync();
            var completed = await Task.WhenAny(exitTask, Task.Delay(15_000)) == exitTask;

            if (!completed)
            {
                process.Kill(entireProcessTree: true);
                throw new TimeoutException("The adversarial harness did not finish within 15 seconds. " + await stderrTask);
            }

            return (process.ExitCode, await stdoutTask, await stderrTask);
        }

        private static string FindHarnessAssembly()
        {
            var baseDirectory = new DirectoryInfo(AppContext.BaseDirectory);
            var targetFramework = baseDirectory.Name;
            var configuration = baseDirectory.Parent!.Name;
            var testProjectDirectory = baseDirectory.Parent!.Parent!.Parent!.FullName;
            var srcDirectory = Directory.GetParent(testProjectDirectory)!.FullName;
            var candidate = Path.Combine(
                srcDirectory,
                "SmartReader.AdversarialHarness",
                "bin",
                configuration,
                targetFramework,
                "SmartReader.AdversarialHarness.dll");

            Assert.True(File.Exists(candidate), $"Adversarial harness assembly not found at {candidate}");
            return candidate;
        }
    }
}
