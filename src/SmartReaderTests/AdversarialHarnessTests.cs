using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using SmartReader;
using SmartReader.AdversarialHarness;
using System;
using System.Collections.Generic;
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
                "smartreader-depth-phrasing-256k",
                "smartreader-depth-phrasing-1m",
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
                "performance-deep-data-table-ancestors",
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
        public async Task TestDomDepthProbeCompletesOutOfProcessOnSmallStack()
        {
            var result = await RunHarnessAsync("dom-depth-probe", "50000", (256 * 1024).ToString());

            Assert.Equal(0, result.ExitCode);
            var outcome = DeserializeOutcome(result.StandardOutput);
            Assert.Equal("completed", outcome.Status);
            Assert.True(GetBooleanDetail(outcome, "articleCompleted"));
            Assert.Equal(0, GetInt32Detail(outcome, "errorCount"));
            Assert.Equal(50000, GetInt32Detail(outcome, "inputDepth"));
            Assert.Equal(256 * 1024, GetInt32Detail(outcome, "stackSize"));
        }

        [Fact]
        public void TestDeepDomInputIsFlattenedBeforeCustomOperations()
        {
            var document = CreateDeepDocumentIteratively(600);
            int? maxDepthAtCustomOperation = null;
            var reader = new Reader("https://example.com/deep/article", document);
            reader.AddCustomOperationStart(element => maxDepthAtCustomOperation = GetMaxElementDepth(element));

            var article = reader.GetArticle();

            Assert.True(article.Completed, string.Join(" | ", article.Errors.Select(error => error.GetType().FullName + ": " + error.Message)));
            Assert.Empty(article.Errors);
            Assert.Equal(511, maxDepthAtCustomOperation);
            Assert.Contains("leaf", article.Content, StringComparison.Ordinal);
        }

        [Fact]
        public void TestMaxTreeDepthIsConfigurable()
        {
            var document = CreateDeepDocumentIteratively(100);
            int? maxDepthAtCustomOperation = null;
            var reader = new Reader("https://example.com/deep/article", document)
            {
                MaxTreeDepth = 32
            };
            reader.AddCustomOperationStart(element => maxDepthAtCustomOperation = GetMaxElementDepth(element));

            var article = reader.GetArticle();

            Assert.True(article.Completed, string.Join(" | ", article.Errors.Select(error => error.GetType().FullName + ": " + error.Message)));
            Assert.Equal(31, maxDepthAtCustomOperation);
        }

        [Fact]
        public void TestNoscriptFragmentIsFlattenedAfterUnwrap()
        {
            var parser = new HtmlParser(new HtmlParserOptions { IsScripting = true });
            var document = parser.ParseDocument(AdversarialFixtures.CreateNoscriptDeepChainDocument(100));

            NodeUtility.UnwrapNoscriptImages(document);
            var moved = NodeUtility.FlattenDeepTree(document.DocumentElement!, 32);

            Assert.True(moved > 0);
            Assert.True(GetMaxElementDepth(document.DocumentElement!) <= 31);
            Assert.Contains(document.GetElementsByTagName("img"), image => image.GetAttribute("src") == "real.jpg");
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
                Assert.True(probe.GetProperty("details").TryGetProperty("articleErrorType", out _));
            }
            finally
            {
                if (File.Exists(outputPath))
                    File.Delete(outputPath);
            }
        }

        [Theory]
        [InlineData("x")]
        [InlineData("1e300")]
        public void TestPresetReadabilityScoreDoesNotInfluenceExtraction(string score)
        {
            var control = Reader.ParseArticle(
                "https://example.com/article",
                text: AdversarialFixtures.CreateScoreInjectionDocument(null));
            var article = Reader.ParseArticle(
                "https://example.com/article",
                text: AdversarialFixtures.CreateScoreInjectionDocument(score));

            Assert.True(article.Completed, string.Join(" | ", article.Errors.Select(error => error.GetType().FullName + ": " + error.Message)));
            Assert.Empty(article.Errors);
            Assert.Equal(control.Content, article.Content);
            Assert.DoesNotContain("INJECTED-CANDIDATE-MARKER", article.Content, StringComparison.Ordinal);
            Assert.Contains("LEGITIMATE-CANDIDATE-MARKER", article.Content, StringComparison.Ordinal);
        }

        [Fact]
        public void TestReadabilityScoreAttributeIsRemovedEvenInDebugMode()
        {
            var html = AdversarialFixtures.CreateScoreInjectionDocument(null).Replace(
                "<div id=\"legitimate-candidate\">",
                "<div id=\"legitimate-candidate\" readability-score=\"x\">",
                StringComparison.Ordinal);
            var logMessages = new List<string>();
            var article = new Reader("https://example.com/article", html)
            {
                Debug = true,
                LoggerDelegate = logMessages.Add
            }.GetArticle();

            Assert.True(article.Completed, string.Join(" | ", article.Errors.Select(error => error.GetType().FullName + ": " + error.Message)));
            Assert.DoesNotContain("readability-score", article.Content, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(logMessages, message => message.Contains("readability-score=", StringComparison.Ordinal));
        }

        [Fact]
        public void TestPresetDataTableTrueDoesNotInfluenceExtraction()
        {
            const string tableWrapper = "<div id=\"layout-table-wrapper\"><table datatable=\"true\"><tr><td></td><td></td></tr><tr><td></td><td></td></tr></table></div>";
            var injectedHtml = AdversarialFixtures.CreateArticleDocument(body: tableWrapper);
            var controlHtml = AdversarialFixtures.CreateArticleDocument(body: tableWrapper.Replace(" datatable=\"true\"", "", StringComparison.Ordinal));
            var article = new Reader("https://example.com/article", injectedHtml) { Debug = true }.GetArticle();
            var control = new Reader("https://example.com/article", controlHtml) { Debug = true }.GetArticle();

            Assert.True(article.Completed, string.Join(" | ", article.Errors.Select(error => error.GetType().FullName + ": " + error.Message)));
            Assert.Equal(control.Content, article.Content);
            Assert.DoesNotContain("<table", article.Content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("datatable", article.Content, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void TestPresetDataTableZeroDoesNotOverrideTableDetection()
        {
            const string table = "<table datatable=\"0\" summary=\"tabular data\"><tr><th>one</th><th>two</th></tr><tr><td>three</td><td>four</td></tr></table>";
            var injectedHtml = AdversarialFixtures.CreateArticleDocument(body: table);
            var controlHtml = AdversarialFixtures.CreateArticleDocument(body: table.Replace(" datatable=\"0\"", "", StringComparison.Ordinal));
            var article = Reader.ParseArticle("https://example.com/article", text: injectedHtml);
            var control = Reader.ParseArticle("https://example.com/article", text: controlHtml);

            Assert.True(article.Completed, string.Join(" | ", article.Errors.Select(error => error.GetType().FullName + ": " + error.Message)));
            Assert.Equal(control.Content, article.Content);
            Assert.Contains("<table", article.Content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("datatable", article.Content, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void TestDeeplyNestedContentInsideDataTableIsProtected()
        {
            const int depth = 30;
            var nestedJunk = string.Concat(Enumerable.Repeat("<section>", depth))
                + "<ul id=\"nested-junk-list\"><li><input type=\"text\"></li><li><input type=\"text\"></li><li><input type=\"text\"></li></ul>"
                + string.Concat(Enumerable.Repeat("</section>", depth));
            var body = "<table summary=\"deep data table\"><tr><td>alpha</td><td>" + nestedJunk + "</td></tr><tr><td>beta</td><td>gamma</td></tr></table>"
                + string.Concat(Enumerable.Repeat("<section>", depth))
                + "<ul id=\"outside-junk-list\"><li><input type=\"text\"></li><li><input type=\"text\"></li><li><input type=\"text\"></li></ul>"
                + string.Concat(Enumerable.Repeat("</section>", depth));

            var article = Reader.ParseArticle(
                "https://example.com/article",
                text: AdversarialFixtures.CreateArticleDocument(body: body));

            Assert.True(article.Completed, string.Join(" | ", article.Errors.Select(error => error.GetType().FullName + ": " + error.Message)));
            Assert.Contains("nested-junk-list", article.Content, StringComparison.Ordinal);
            Assert.DoesNotContain("outside-junk-list", article.Content, StringComparison.Ordinal);
        }

        [Fact]
        public void TestNoscriptInjectedElementsAreCaughtByElementLimit()
        {
            // the parsed document has only a handful of elements before unwrapping,
            // but the noscript fragment injects a deep chain of divs afterwards.
            // depth must stay moderate: AngleSharp itself breaks single-child chains
            // deeper than ~510, in which case no insertion happens at all
            var html = AdversarialFixtures.CreateNoscriptDeepChainDocument(200);

            var limited = new Reader("https://example.com/article", html)
            {
                MaxElemsToParse = 100
            }.GetArticle();

            Assert.False(limited.Completed);
            Assert.Contains(limited.Errors, error => error.Message.StartsWith("Aborting parsing document;", StringComparison.Ordinal));

            var unlimited = new Reader("https://example.com/article", html)
            {
                MaxElemsToParse = 0
            }.GetArticle();

            Assert.True(unlimited.Completed, string.Join(" | ", unlimited.Errors.Select(error => error.GetType().FullName + ": " + error.Message)));
        }

        [Fact]
        public void TestMaxElemsToParseHasGenerousSafeDefault()
        {
            var reader = new Reader("https://example.com/article", AdversarialFixtures.CreateArticleDocument());

            Assert.Equal(100_000, reader.MaxElemsToParse);
        }

        [Fact]
        public void TestMaxInputCharsHasGenerousSafeDefault()
        {
            var reader = new Reader("https://example.com/article", AdversarialFixtures.CreateArticleDocument());

            Assert.Equal(20_000_000, reader.MaxInputChars);
        }

        [Fact]
        public void TestTextInputExceedingMaxInputCharsAbortsBeforeParsing()
        {
            var html = AdversarialFixtures.CreateArticleDocument();
            var reader = new Reader("https://example.com/article", html);
            reader.MaxInputChars = html.Length - 1;
            var article = reader.GetArticle();

            Assert.False(article.Completed);
            Assert.Contains(article.Errors, error => error.Message.Contains("exceeds MaxInputChars", StringComparison.Ordinal));

            var unlimitedReader = new Reader("https://example.com/article", html);
            unlimitedReader.MaxInputChars = html.Length;
            var unlimitedArticle = unlimitedReader.GetArticle();

            Assert.True(unlimitedArticle.Completed, string.Join(" | ", unlimitedArticle.Errors.Select(error => error.Message)));
        }

        [Fact]
        public void TestStreamInputExceedingMaxInputCharsAbortsBeforeParsing()
        {
            var html = AdversarialFixtures.CreateArticleDocument();
            var bytes = System.Text.Encoding.UTF8.GetBytes(html);
            var reader = new Reader("https://example.com/article", new MemoryStream(bytes));
            reader.MaxInputChars = bytes.Length - 1;
            var article = reader.GetArticle();

            Assert.False(article.Completed);
            Assert.Contains(article.Errors, error => error.Message.Contains("exceeds MaxInputChars", StringComparison.Ordinal));
        }

        [Fact]
        public void TestMaxInputCharsCanBeDisabled()
        {
            var html = AdversarialFixtures.CreateArticleDocument();
            var reader = new Reader("https://example.com/article", html);
            reader.MaxInputChars = 0;
            var article = reader.GetArticle();

            Assert.True(article.Completed, string.Join(" | ", article.Errors.Select(error => error.Message)));
        }

        [Fact]
        public async Task TestPhrasingDepthProbeCompletesOutOfProcessOnSmallStack()
        {
            var result = await RunHarnessAsync("depth-probe", "phrasing", "2000", (256 * 1024).ToString());

            Assert.Equal(0, result.ExitCode);
            var outcome = DeserializeOutcome(result.StandardOutput);
            Assert.Equal("completed", outcome.Status);
            Assert.True(GetBooleanDetail(outcome, "articleCompleted"));
            Assert.Equal(0, GetInt32Detail(outcome, "errorCount"));
        }

        [Fact]
        public void TestDeepPhrasingDocumentParsesSuccessfully()
        {
            var article = Reader.ParseArticle(
                "https://example.com/article",
                text: AdversarialFixtures.CreateDeepPhrasingDocument(1_000));

            Assert.True(article.Completed, string.Join(" | ", article.Errors.Select(error => error.GetType().FullName + ": " + error.Message)));
            Assert.Contains("phrasing leaf text", article.TextContent, StringComparison.Ordinal);
        }

        [Fact]
        public async Task TestCookiesDoNotRoundTripAcrossReaderInstances()
        {
            var result = await RunHarnessAsync("case", "network-cookie-roundtrip");

            Assert.Equal(0, result.ExitCode);
            var outcome = DeserializeOutcome(result.StandardOutput);
            Assert.Equal("completed", outcome.Status);
            Assert.False(GetBooleanDetail(outcome, "cookieRoundTrippedAcrossReaderInstancesAndPorts"));
        }

        [Fact]
        public async Task TestNonImageResponseIsNotConvertedToDataUri()
        {
            var result = await RunHarnessAsync("case", "network-non-image-conversion");

            Assert.Equal(0, result.ExitCode);
            var outcome = DeserializeOutcome(result.StandardOutput);
            Assert.Equal("completed", outcome.Status);
            Assert.False(GetBooleanDetail(outcome, "convertedToDataUri"));
            Assert.False(GetBooleanDetail(outcome, "inlinedNonImageBytes"));
        }

        [Fact]
        public void TestCustomEndOperationDeepTreeIsFlattened()
        {
            var reader = new Reader("https://example.com/article", AdversarialFixtures.CreateArticleDocument());
            reader.AddCustomOperationEnd(element =>
            {
                var owner = element.Owner!;
                var chainRoot = owner.CreateElement("div");
                var current = chainRoot;
                for (var i = 0; i < 2_000; i++)
                {
                    var next = owner.CreateElement("div");
                    current.AppendChild(next);
                    current = next;
                }

                while (element.FirstChild is not null)
                    current.AppendChild(element.FirstChild);
                element.AppendChild(chainRoot);
            });
            var article = reader.GetArticle();

            Assert.True(article.Completed, string.Join(" | ", article.Errors.Select(error => error.GetType().FullName + ": " + error.Message)));
            Assert.NotNull(article.Element);
            Assert.True(GetMaxElementDepth(article.Element!) < 512 + 10,
                $"expected flattened output, depth was {GetMaxElementDepth(article.Element!)}");
        }

        [Fact]
        public void TestDeepDataTableAncestorFixtureCompletesWithProtectionIntact()
        {
            const int depth = 2_000;
            var html = AdversarialFixtures.CreateDeepDataTableAncestorDocument(depth: depth, leafCount: 200);
            var reader = new Reader("https://example.com/article", html)
            {
                MaxTreeDepth = depth + 512
            };
            var article = reader.GetArticle();

            Assert.True(article.Completed, string.Join(" | ", article.Errors.Select(error => error.GetType().FullName + ": " + error.Message)));
            Assert.Empty(article.Errors);
            Assert.Contains("<ul>", article.Content, StringComparison.Ordinal);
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

        private static bool GetBooleanDetail(ProbeOutcome outcome, string name)
        {
            return ((JsonElement)outcome.Details[name]!).GetBoolean();
        }

        private static IHtmlDocument CreateDeepDocumentIteratively(int depth)
        {
            var parser = new HtmlParser(new HtmlParserOptions { IsScripting = true });
            var document = parser.ParseDocument("<!doctype html><html><head><title>deep dom test</title></head><body></body></html>");
            IElement current = document.Body!;

            for (var i = 0; i < depth; i++)
            {
                var child = document.CreateElement("div");
                current.AppendChild(child);
                current = child;
            }

            current.TextContent = "leaf";
            return document;
        }

        private static int GetMaxElementDepth(INode root)
        {
            var maxDepth = 0;
            var nodes = new Stack<(INode Node, int Depth)>();
            nodes.Push((root, 0));

            while (nodes.Count > 0)
            {
                var (node, depth) = nodes.Pop();
                if (node is IElement)
                    maxDepth = Math.Max(maxDepth, depth);

                foreach (var child in node.ChildNodes)
                    nodes.Push((child, depth + 1));
            }

            return maxDepth;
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
