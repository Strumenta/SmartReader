using System.Diagnostics;
using AngleSharp.Common;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using SmartReader;

namespace SmartReader.AdversarialHarness;

public static class ProbeCases
{
    private static readonly string[] AngleSharpOperations =
    {
        "parse",
        "inner-html",
        "text-content",
        "get-elements-by-tag-name",
        "query-selector-all",
        "descendants",
        "dispose",
        "get-title"
    };

    public static IReadOnlyList<ProbeCaseDefinition> All { get; } = CreateCases();

    public static ProbeCaseDefinition? Find(string name)
    {
        return All.FirstOrDefault(probeCase => string.Equals(probeCase.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private static List<ProbeCaseDefinition> CreateCases()
    {
        var cases = new List<ProbeCaseDefinition>();

        foreach (var (kind, stackSize, stackName) in new[]
        {
            ("div", AdversarialFixtures.IisLikeStackSize, "256k"),
            ("div", AdversarialFixtures.DefaultThreadStackSize, "1m"),
            ("noscript", AdversarialFixtures.IisLikeStackSize, "256k"),
            ("noscript", AdversarialFixtures.DefaultThreadStackSize, "1m"),
            ("phrasing", AdversarialFixtures.IisLikeStackSize, "256k"),
            ("phrasing", AdversarialFixtures.DefaultThreadStackSize, "1m")
        })
        {
            cases.Add(new ProbeCaseDefinition(
                $"smartreader-depth-{kind}-{stackName}",
                "depth",
                60_000,
                () => Task.FromResult(RunDepthProbe(kind, AdversarialFixtures.DefaultDepth, stackSize))));
        }

        foreach (var (stackSize, stackName) in new[]
        {
            (AdversarialFixtures.IisLikeStackSize, "256k"),
            (AdversarialFixtures.DefaultThreadStackSize, "1m")
        })
        {
            cases.Add(new ProbeCaseDefinition(
                $"smartreader-depth-dom-div-{stackName}",
                "depth",
                60_000,
                () => Task.FromResult(RunDomDepthProbe(AdversarialFixtures.DefaultDepth, stackSize))));
        }

        foreach (var operation in AngleSharpOperations)
        {
            cases.Add(new ProbeCaseDefinition(
                $"anglesharp-{operation}-256k",
                "anglesharp-recursion",
                60_000,
                () => Task.FromResult(RunAngleSharpProbe(operation, AdversarialFixtures.DefaultDepth, AdversarialFixtures.IisLikeStackSize))));
        }

        AddRobustnessCases(cases);
        AddPerformanceCases(cases);
        AddNetworkCases(cases);

        return cases;
    }

    private static void AddRobustnessCases(List<ProbeCaseDefinition> cases)
    {
        cases.Add(new ProbeCaseDefinition(
            "robustness-malformed-hreflang",
            "robustness",
            10_000,
            () => RunParseProbe(
                "robustness-malformed-hreflang",
                "robustness",
                "https://example.com/en/article",
                AdversarialFixtures.CreateMalformedHreflangDocument())));

        const string missingVocabJson = """
        {
          "@context": { "schema": "https://schema.org" },
          "@type": "NewsArticle",
          "headline": "JSON-LD object context title",
          "author": { "@type": "Person", "name": "JSON-LD Author" },
          "datePublished": "2024-01-02T00:00:00Z"
        }
        """;

        cases.Add(new ProbeCaseDefinition(
            "robustness-jsonld-object-context-missing-vocab",
            "robustness",
            10_000,
            () => RunParseProbe(
                "robustness-jsonld-object-context-missing-vocab",
                "robustness",
                "https://example.com/article",
                AdversarialFixtures.CreateJsonLdDocument(missingVocabJson),
                article => new Dictionary<string, object?>
                {
                    ["title"] = article.Title,
                    ["author"] = article.Author,
                    ["usedJsonLdTitle"] = article.Title.Contains("JSON-LD", StringComparison.Ordinal)
                })));

        const string typeArrayJson = """
        {
          "@context": "https://schema.org",
          "@type": [ "NewsArticle", "Article" ],
          "headline": "JSON-LD type array title",
          "author": { "@type": "Person", "name": "JSON-LD Author" },
          "datePublished": "2024-01-02T00:00:00Z"
        }
        """;

        cases.Add(new ProbeCaseDefinition(
            "robustness-jsonld-type-array",
            "robustness",
            10_000,
            () => RunParseProbe(
                "robustness-jsonld-type-array",
                "robustness",
                "https://example.com/article",
                AdversarialFixtures.CreateJsonLdDocument(typeArrayJson),
                article => new Dictionary<string, object?>
                {
                    ["title"] = article.Title,
                    ["author"] = article.Author,
                    ["usedJsonLdTitle"] = article.Title.Contains("JSON-LD", StringComparison.Ordinal)
                })));

        foreach (var path in new[] { "/2024/13/article", "/0000/01/article" })
        {
            var probeName = path.StartsWith("/2024/", StringComparison.Ordinal)
                ? "robustness-invalid-url-date-2024-13"
                : "robustness-invalid-url-date-0000-01";
            cases.Add(new ProbeCaseDefinition(
                probeName,
                "robustness",
                10_000,
                () => RunParseProbe(
                    probeName,
                    "robustness",
                    "https://example.com" + path,
                    AdversarialFixtures.CreateArticleDocument())));
        }

        cases.Add(new ProbeCaseDefinition(
            "robustness-preset-readability-score-invalid",
            "robustness",
            10_000,
            () => RunParseProbe(
                "robustness-preset-readability-score-invalid",
                "robustness",
                "https://example.com/article",
                AdversarialFixtures.CreateScoreInjectionDocument("x"))));

        cases.Add(new ProbeCaseDefinition(
            "robustness-preset-readability-score-huge",
            "robustness",
            10_000,
            () => Task.FromResult(RunHugeScoreInjectionProbe())));

        cases.Add(new ProbeCaseDefinition(
            "robustness-preset-datatable-true",
            "robustness",
            10_000,
            () => Task.FromResult(RunDataTableProbe())));

        cases.Add(new ProbeCaseDefinition(
            "robustness-credential-leak",
            "security",
            10_000,
            () => RunParseProbe(
                "robustness-credential-leak",
                "security",
                "https://user:password@example.com/articles/credential-probe",
                AdversarialFixtures.CreateCredentialLeakDocument(),
                article =>
                {
                    var alternativeUri = article.AlternativeLanguageUris.Values.FirstOrDefault();
                    return new Dictionary<string, object?>
                    {
                        ["alternativeLanguageUri"] = alternativeUri?.ToString(),
                        ["alternativeLanguageUriUserInfo"] = alternativeUri?.UserInfo,
                        ["alternativeLanguageUriContainsCredentials"] = !string.IsNullOrEmpty(alternativeUri?.UserInfo),
                        ["contentContainsCredentials"] = article.Content.Contains("user:password", StringComparison.Ordinal)
                    };
                })));

        cases.Add(new ProbeCaseDefinition(
            "robustness-preclean-text-constructor",
            "robustness",
            10_000,
            () => Task.FromResult(RunPreCleanProbe())));

        cases.Add(new ProbeCaseDefinition(
            "robustness-maxelems-noscript-bypass",
            "robustness",
            10_000,
            () => Task.FromResult(RunMaxElemsNoscriptProbe())));

        cases.Add(new ProbeCaseDefinition(
            "security-active-content-survival",
            "security",
            10_000,
            () => RunParseProbe(
                "security-active-content-survival",
                "security",
                "https://example.com/article",
                AdversarialFixtures.CreateActiveContentDocument(),
                article => new Dictionary<string, object?>
                {
                    ["containsJavascriptHref"] = article.Content.Contains("javascript:", StringComparison.OrdinalIgnoreCase),
                    ["containsVbscriptHref"] = article.Content.Contains("vbscript:", StringComparison.OrdinalIgnoreCase),
                    ["containsFileHref"] = article.Content.Contains("file://", StringComparison.OrdinalIgnoreCase),
                    ["containsDataUri"] = article.Content.Contains("data:", StringComparison.OrdinalIgnoreCase),
                    ["containsIframe"] = article.Content.Contains("<iframe", StringComparison.OrdinalIgnoreCase),
                    ["containsSrcdoc"] = article.Content.Contains("srcdoc", StringComparison.OrdinalIgnoreCase),
                    ["containsEmbed"] = article.Content.Contains("<embed", StringComparison.OrdinalIgnoreCase),
                    ["containsObject"] = article.Content.Contains("<object", StringComparison.OrdinalIgnoreCase),
                    ["containsForm"] = article.Content.Contains("<form", StringComparison.OrdinalIgnoreCase),
                    ["containsJavascriptFormAction"] = article.Content.Contains("action=\"javascript:", StringComparison.OrdinalIgnoreCase),
                    ["containsOnClickAttribute"] = article.Content.Contains("onclick=", StringComparison.OrdinalIgnoreCase),
                    ["containsMetaRefresh"] = article.Content.Contains("<meta", StringComparison.OrdinalIgnoreCase)
                        && article.Content.Contains("refresh", StringComparison.OrdinalIgnoreCase),
                    ["containsXlinkHref"] = article.Content.Contains("xlink:href", StringComparison.OrdinalIgnoreCase)
                })));
    }

    private static void AddPerformanceCases(List<ProbeCaseDefinition> cases)
    {
        cases.Add(new ProbeCaseDefinition(
            "performance-giant-srcset",
            "performance-regex",
            15_000,
            () => RunParseProbe(
                "performance-giant-srcset",
                "performance-regex",
                "https://example.com/article",
                AdversarialFixtures.CreateGiantSrcsetDocument())));

        cases.Add(new ProbeCaseDefinition(
            "performance-giant-class",
            "performance-regex",
            15_000,
            () => RunParseProbe(
                "performance-giant-class",
                "performance-regex",
                "https://example.com/article",
                AdversarialFixtures.CreateGiantClassDocument())));

        cases.Add(new ProbeCaseDefinition(
            "performance-giant-meta",
            "performance-regex",
            15_000,
            () => RunParseProbe(
                "performance-giant-meta",
                "performance-regex",
                "https://example.com/article",
                AdversarialFixtures.CreateGiantMetaDocument())));

        cases.Add(new ProbeCaseDefinition(
            "performance-giant-og-title",
            "performance-regex",
            15_000,
            () => RunParseProbe(
                "performance-giant-og-title",
                "performance-regex",
                "https://example.com/article",
                AdversarialFixtures.CreateGiantOgTitleDocument())));

        cases.Add(new ProbeCaseDefinition(
            "performance-huge-title-h2-textsimilarity",
            "performance-algorithmic",
            20_000,
            () => RunParseProbe(
                "performance-huge-title-h2-textsimilarity",
                "performance-algorithmic",
                "https://example.com/article",
                AdversarialFixtures.CreateHugeTitleAndHeadingsDocument())));

        cases.Add(new ProbeCaseDefinition(
            "performance-deep-data-table-ancestors",
            "performance-algorithmic",
            30_000,
            () => Task.FromResult(RunDeepDataTableAncestorProbe())));

        foreach (var fileName in new[] { "testFile1.html", "testFile2.html" })
        {
            var probeName = "performance-" + Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant();
            cases.Add(new ProbeCaseDefinition(
                probeName,
                "performance-large-document",
                30_000,
                () => RunPerformanceFileProbe(probeName, fileName)));
        }
    }

    private static void AddNetworkCases(List<ProbeCaseDefinition> cases)
    {
        cases.Add(new ProbeCaseDefinition(
            "network-malformed-charset",
            "network-robustness",
            15_000,
            () => Task.FromResult(RunMalformedCharsetProbe())));

        cases.Add(new ProbeCaseDefinition(
            "robustness-invalid-user-agent",
            "network-robustness",
            15_000,
            () => Task.FromResult(RunInvalidUserAgentProbe())));

        cases.Add(new ProbeCaseDefinition(
            "network-huge-body-unbounded",
            "network-resource",
            30_000,
            () => Task.FromResult(RunHugeBodyProbe())));

        cases.Add(new ProbeCaseDefinition(
            "network-slow-drip-cancellation",
            "network-resource",
            8_000,
            RunSlowDripProbe));

        cases.Add(new ProbeCaseDefinition(
            "network-redirect-loop",
            "network-resource",
            15_000,
            () => Task.FromResult(RunRedirectLoopProbe())));

        cases.Add(new ProbeCaseDefinition(
            "network-cookie-roundtrip",
            "network-isolation",
            15_000,
            () => Task.FromResult(RunCookieRoundTripProbe())));

        cases.Add(new ProbeCaseDefinition(
            "network-non-image-conversion",
            "network-image",
            15_000,
            RunNonImageConversionProbe));

        cases.Add(new ProbeCaseDefinition(
            "network-data-uri-image-probe",
            "network-image",
            15_000,
            RunDataUriImageProbe));
    }

    public static ProbeOutcome RunDepthProbe(string kind, int depth, int stackSize)
    {
        var name = $"smartreader-depth-{kind}-{GetStackSizeName(stackSize)}";
        var html = kind.ToLowerInvariant() switch
        {
            "noscript" => AdversarialFixtures.CreateNoscriptDeepChainDocument(depth),
            "phrasing" => AdversarialFixtures.CreateDeepPhrasingDocument(depth),
            _ => AdversarialFixtures.CreateDeepNestingDocument(depth)
        };
        var parsedInputMaxDepth = GetMaxElementDepth(CreateParser().ParseDocument(html).DocumentElement!);
        int? nestedMarkupParsedMaxDepth = string.Equals(kind, "noscript", StringComparison.OrdinalIgnoreCase)
            ? GetMaxElementDepth(CreateParser().ParseDocument(AdversarialFixtures.CreateNestedMarkup(depth, "<img src=\"real.jpg\">")).DocumentElement!)
            : null;

        return RunOnThread(name, "depth", stackSize, () =>
        {
            var stopwatch = Stopwatch.StartNew();
            var article = Reader.ParseArticle("https://example.com/deep/article", text: html);
            stopwatch.Stop();

            var details = ArticleDetails(article, includeContentLength: true);
            details["parsedInputMaxDepth"] = parsedInputMaxDepth;
            if (nestedMarkupParsedMaxDepth is not null)
                details["nestedMarkupParsedMaxDepth"] = nestedMarkupParsedMaxDepth;
            details["inputDepth"] = depth;
            details["stackSize"] = stackSize;
            return CompletedOutcome(name, "depth", stopwatch.ElapsedMilliseconds, details);
        });
    }

    public static ProbeOutcome RunDomDepthProbe(int depth, int stackSize)
    {
        var name = $"smartreader-depth-dom-div-{GetStackSizeName(stackSize)}";
        var document = CreateDeepDocumentIteratively(depth, includeTitle: true);
        var inputMaxDepth = GetMaxElementDepth(document.DocumentElement!);

        return RunOnThread(name, "depth", stackSize, () =>
        {
            var stopwatch = Stopwatch.StartNew();
            var article = new Reader("https://example.com/deep/article", document).GetArticle();
            stopwatch.Stop();

            var details = ArticleDetails(article, includeContentLength: true);
            details["inputMaxDepth"] = inputMaxDepth;
            details["inputDepth"] = depth;
            details["stackSize"] = stackSize;
            details["construction"] = "iteratively-built AngleSharp DOM";
            return CompletedOutcome(name, "depth", stopwatch.ElapsedMilliseconds, details);
        });
    }

    public static ProbeOutcome RunAngleSharpProbe(string operation, int depth, int stackSize)
    {
        if (!AngleSharpOperations.Contains(operation, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException($"Unknown AngleSharp operation '{operation}'.", nameof(operation));

        operation = operation.ToLowerInvariant();
        var name = $"anglesharp-{operation}-{GetStackSizeName(stackSize)}";
        var html = AdversarialFixtures.CreateDeepNestingDocument(depth);
        IHtmlDocument? preparedDocument = null;

        if (operation != "parse")
            preparedDocument = CreateDeepDocumentIteratively(depth);

        return RunOnThread(name, "anglesharp-recursion", stackSize, () =>
        {
            var stopwatch = Stopwatch.StartNew();
            var details = new Dictionary<string, object?>
            {
                ["operation"] = operation,
                ["depth"] = depth,
                ["stackSize"] = stackSize,
                ["preparedMaxElementDepth"] = preparedDocument is null ? null : GetMaxElementDepth(preparedDocument.DocumentElement!)
            };

            switch (operation)
            {
                case "parse":
                {
                    var parser = CreateParser();
                    var document = parser.ParseDocument(html);
                    details["elementCount"] = document.GetElementsByTagName("div").Length;
                    details["maxElementDepth"] = GetMaxElementDepth(document.DocumentElement!);
                    break;
                }
                case "inner-html":
                    details["valueLength"] = preparedDocument!.DocumentElement!.InnerHtml.Length;
                    break;
                case "text-content":
                    details["valueLength"] = preparedDocument!.DocumentElement!.TextContent.Length;
                    break;
                case "get-elements-by-tag-name":
                    details["elementCount"] = preparedDocument!.GetElementsByTagName("div").Length;
                    break;
                case "query-selector-all":
                    details["elementCount"] = preparedDocument!.QuerySelectorAll("div").Length;
                    break;
                case "descendants":
                    details["elementCount"] = preparedDocument!.DocumentElement!.Descendants<IElement>().Count();
                    break;
                case "dispose":
                    ((IDisposable)preparedDocument!).Dispose();
                    details["disposed"] = true;
                    break;
                case "get-title":
                    details["valueLength"] = preparedDocument!.Title?.Length ?? 0;
                    break;
            }

            stopwatch.Stop();
            return CompletedOutcome(name, "anglesharp-recursion", stopwatch.ElapsedMilliseconds, details);
        });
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

    private static HtmlParser CreateParser()
    {
        return new HtmlParser(new HtmlParserOptions { IsScripting = true });
    }

    private static string GetStackSizeName(int stackSize)
    {
        return stackSize switch
        {
            256 * 1024 => "256k",
            1024 * 1024 => "1m",
            _ => $"{stackSize / 1024}k"
        };
    }

    private static IHtmlDocument CreateDeepDocumentIteratively(int depth, bool includeTitle = false)
    {
        var parser = CreateParser();
        var head = includeTitle ? "<head><title>deep dom probe</title></head>" : "";
        var document = parser.ParseDocument("<!doctype html><html>" + head + "<body></body></html>");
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

    private static ProbeOutcome RunOnThread(string name, string category, int stackSize, Func<ProbeOutcome> probe)
    {
        ProbeOutcome? outcome = null;
        Exception? error = null;

        var thread = new Thread(() =>
        {
            try
            {
                outcome = probe();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        }, stackSize);

        thread.Start();
        thread.Join();

        if (error is not null)
            return ExceptionOutcome(name, category, 0, error);

        return outcome ?? new ProbeOutcome
        {
            Name = name,
            Category = category,
            Status = "failed",
            ErrorMessage = "The probe thread completed without producing a result."
        };
    }

    private static Task<ProbeOutcome> RunParseProbe(
        string name,
        string category,
        string uri,
        string html,
        Func<Article, Dictionary<string, object?>>? enrich = null)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var article = Reader.ParseArticle(uri, text: html);
            stopwatch.Stop();

            var details = ArticleDetails(article, includeContentLength: true);
            details["inputCharacters"] = html.Length;
            if (enrich is not null)
            {
                foreach (var pair in enrich(article))
                    details[pair.Key] = pair.Value;
            }

            return Task.FromResult(CompletedOutcome(name, category, stopwatch.ElapsedMilliseconds, details));
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return Task.FromResult(ExceptionOutcome(name, category, stopwatch.ElapsedMilliseconds, ex));
        }
    }

    private static Task<ProbeOutcome> RunPerformanceFileProbe(string name, string fileName)
    {
        var path = FindTestPerformanceFile(fileName);
        if (path is null)
        {
            return Task.FromResult(new ProbeOutcome
            {
                Name = name,
                Category = "performance-large-document",
                Status = "failed",
                ErrorMessage = $"Could not locate {fileName}."
            });
        }

        return RunParseProbe(
            name,
            "performance-large-document",
            "https://localhost/article",
            File.ReadAllText(path),
            _ => new Dictionary<string, object?>
            {
                ["fixtureFile"] = "src/SmartReaderTests/test-performance/" + fileName,
                ["inputBytes"] = new FileInfo(path).Length
            });
    }

    private static string? FindTestPerformanceFile(string fileName)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var inSrc = Path.Combine(directory.FullName, "SmartReaderTests", "test-performance", fileName);
            if (File.Exists(inSrc))
                return inSrc;

            var throughSrc = Path.Combine(directory.FullName, "src", "SmartReaderTests", "test-performance", fileName);
            if (File.Exists(throughSrc))
                return throughSrc;

            directory = directory.Parent;
        }

        return null;
    }

    private static ProbeOutcome RunHugeScoreInjectionProbe()
    {
        const string name = "robustness-preset-readability-score-huge";
        const string category = "robustness";
        var stopwatch = Stopwatch.StartNew();

        try
        {
            var injectedHtml = AdversarialFixtures.CreateScoreInjectionDocument("1e300");
            var controlHtml = AdversarialFixtures.CreateScoreInjectionDocument(null);
            var article = Reader.ParseArticle("https://example.com/article", text: injectedHtml);
            var control = Reader.ParseArticle("https://example.com/article", text: controlHtml);
            stopwatch.Stop();

            var details = ArticleDetails(article, includeContentLength: true);
            details["inputCharacters"] = injectedHtml.Length;
            details["contentContainsInjectedMarker"] = article.Content.Contains("INJECTED-CANDIDATE-MARKER", StringComparison.Ordinal);
            details["contentContainsLegitimateMarker"] = article.Content.Contains("LEGITIMATE-CANDIDATE-MARKER", StringComparison.Ordinal);
            details["controlContentContainsInjectedMarker"] = control.Content.Contains("INJECTED-CANDIDATE-MARKER", StringComparison.Ordinal);
            details["controlContentContainsLegitimateMarker"] = control.Content.Contains("LEGITIMATE-CANDIDATE-MARKER", StringComparison.Ordinal);
            details["controlContentLength"] = control.Content?.Length ?? 0;

            return CompletedOutcome(name, category, stopwatch.ElapsedMilliseconds, details);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return ExceptionOutcome(name, category, stopwatch.ElapsedMilliseconds, ex);
        }
    }

    private static ProbeOutcome RunDataTableProbe()
    {
        const string name = "robustness-preset-datatable-true";
        const string category = "robustness";
        var stopwatch = Stopwatch.StartNew();

        try
        {
            var reader = new Reader("https://example.com/article", AdversarialFixtures.CreateDatatableDocument())
            {
                Debug = true
            };
            var article = reader.GetArticle();
            stopwatch.Stop();

            var details = ArticleDetails(article, includeContentLength: true);
            details["contentContainsDataTableTrue"] = article.Content.Contains("datatable=\"true\"", StringComparison.OrdinalIgnoreCase)
                || article.Content.Contains("dataTable=\"true\"", StringComparison.OrdinalIgnoreCase);
            details["contentContainsTable"] = article.Content.Contains("<table", StringComparison.OrdinalIgnoreCase);

            return CompletedOutcome(name, category, stopwatch.ElapsedMilliseconds, details);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return ExceptionOutcome(name, category, stopwatch.ElapsedMilliseconds, ex);
        }
    }

    private static ProbeOutcome RunDeepDataTableAncestorProbe()
    {
        const string name = "performance-deep-data-table-ancestors";
        const string category = "performance-algorithmic";
        var stopwatch = Stopwatch.StartNew();

        try
        {
            const int depth = 4_000;
            var html = AdversarialFixtures.CreateDeepDataTableAncestorDocument(depth: depth);
            var reader = new Reader("https://example.com/article", html)
            {
                MaxTreeDepth = depth + 512
            };
            var article = reader.GetArticle();
            stopwatch.Stop();

            var details = ArticleDetails(article, includeContentLength: true);
            details["inputCharacters"] = html.Length;
            details["chainDepth"] = depth;
            details["contentContainsListMarkup"] = article.Content.Contains("<ul>", StringComparison.Ordinal);

            return CompletedOutcome(name, category, stopwatch.ElapsedMilliseconds, details);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return ExceptionOutcome(name, category, stopwatch.ElapsedMilliseconds, ex);
        }
    }

    private static ProbeOutcome RunMaxElemsNoscriptProbe()
    {
        const string name = "robustness-maxelems-noscript-bypass";
        const string category = "robustness";
        var stopwatch = Stopwatch.StartNew();

        try
        {
            // depth must stay moderate: AngleSharp itself breaks single-child chains
            // deeper than ~510, in which case the noscript content is never inserted
            const int generatedDepth = 200;
            var reader = new Reader(
                "https://example.com/article",
                AdversarialFixtures.CreateNoscriptDeepChainDocument(generatedDepth))
            {
                MaxElemsToParse = 100
            };
            var article = reader.GetArticle();
            stopwatch.Stop();

            var details = ArticleDetails(article, includeContentLength: true);
            details["generatedNoscriptDepth"] = generatedDepth;
            details["maxElemsToParse"] = reader.MaxElemsToParse;
            details["nestedMarkupParsedMaxDepth"] = GetMaxElementDepth(
                CreateParser().ParseDocument(AdversarialFixtures.CreateNestedMarkup(generatedDepth, "<img src=\"real.jpg\">")).DocumentElement!);
            details["completedDespitePostUnwrapElementGrowth"] = article.Completed;

            return CompletedOutcome(name, category, stopwatch.ElapsedMilliseconds, details);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return ExceptionOutcome(name, category, stopwatch.ElapsedMilliseconds, ex);
        }
    }

    private static ProbeOutcome RunPreCleanProbe()
    {
        const string name = "robustness-preclean-text-constructor";
        const string category = "robustness";
        var stopwatch = Stopwatch.StartNew();

        try
        {
            var paragraphsAtStart = -1;
            var reader = new Reader("https://example.com/article", AdversarialFixtures.CreatePreCleanDocument())
            {
                PreCleanPage = true
            };
            reader.AddCustomOperationStart(_ => paragraphsAtStart = _.GetElementsByTagName("p").Length);
            var article = reader.GetArticle();
            stopwatch.Stop();

            var details = ArticleDetails(article, includeContentLength: true);
            details["preCleanPage"] = reader.PreCleanPage;
            details["paragraphCountAtCustomStart"] = paragraphsAtStart;
            details["expectedParagraphCountIfPreCleanWasHonored"] = 0;

            return CompletedOutcome(name, category, stopwatch.ElapsedMilliseconds, details);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return ExceptionOutcome(name, category, stopwatch.ElapsedMilliseconds, ex);
        }
    }

    private static ProbeOutcome RunInvalidUserAgentProbe()
    {
        const string name = "robustness-invalid-user-agent";
        const string category = "network-robustness";
        var stopwatch = Stopwatch.StartNew();

        try
        {
            using var server = AdversarialHttpServer.Start();
            var reader = new Reader(new Uri(server.BaseUri, "/article").ToString())
                .SetCustomUserAgent("not-a-token\r\ninvalid-user-agent");
            var article = reader.GetArticle();
            stopwatch.Stop();

            var details = ArticleDetails(article, includeContentLength: true);
            details["articleHits"] = server.GetHits("/article");
            return CompletedOutcome(name, category, stopwatch.ElapsedMilliseconds, details);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return ExceptionOutcome(name, category, stopwatch.ElapsedMilliseconds, ex);
        }
    }

    private static ProbeOutcome RunMalformedCharsetProbe()
    {
        const string name = "network-malformed-charset";
        const string category = "network-robustness";
        var stopwatch = Stopwatch.StartNew();

        try
        {
            using var server = AdversarialHttpServer.Start();
            var reader = new Reader(new Uri(server.BaseUri, "/charset").ToString())
            {
                ForceHeaderEncoding = true
            };
            var article = reader.GetArticle();
            stopwatch.Stop();

            var details = ArticleDetails(article, includeContentLength: true);
            details["charsetHits"] = server.GetHits("/charset");
            details["forceHeaderEncoding"] = true;
            return CompletedOutcome(name, category, stopwatch.ElapsedMilliseconds, details);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return ExceptionOutcome(name, category, stopwatch.ElapsedMilliseconds, ex);
        }
    }

    private static ProbeOutcome RunHugeBodyProbe()
    {
        const string name = "network-huge-body-unbounded";
        const string category = "network-resource";
        var stopwatch = Stopwatch.StartNew();

        try
        {
            using var server = AdversarialHttpServer.Start();
            GC.Collect();
            var memoryBefore = GC.GetTotalMemory(true);
            var article = Reader.ParseArticle(new Uri(server.BaseUri, "/huge").ToString());
            var memoryBeforeCollection = GC.GetTotalMemory(false);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var retainedMemoryAfter = GC.GetTotalMemory(true);
            stopwatch.Stop();

            var details = ArticleDetails(article, includeContentLength: true);
            details["hugeHits"] = server.GetHits("/huge");
            details["responsePaddingBytes"] = 12 * 1024 * 1024;
            details["managedMemoryDeltaBeforeCollectionBytes"] = memoryBeforeCollection - memoryBefore;
            details["retainedManagedMemoryDeltaBytes"] = retainedMemoryAfter - memoryBefore;
            return CompletedOutcome(name, category, stopwatch.ElapsedMilliseconds, details);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return ExceptionOutcome(name, category, stopwatch.ElapsedMilliseconds, ex);
        }
    }

    private static async Task<ProbeOutcome> RunSlowDripProbe()
    {
        const string name = "network-slow-drip-cancellation";
        const string category = "network-resource";
        var stopwatch = Stopwatch.StartNew();

        try
        {
            using var server = AdversarialHttpServer.Start();
            using var cancellation = new CancellationTokenSource(750);
            var reader = new Reader(new Uri(server.BaseUri, "/slow").ToString());
            var articleTask = reader.GetArticleAsync(cancellation.Token);
            var completedTask = await Task.WhenAny(articleTask, Task.Delay(2_500)).ConfigureAwait(false);
            stopwatch.Stop();

            var details = new Dictionary<string, object?>
            {
                ["slowHits"] = server.GetHits("/slow"),
                ["cancellationMilliseconds"] = 750,
                ["waitMilliseconds"] = 2_500,
                ["postCancellationObservationMilliseconds"] = 1_750,
                ["articleTaskCompletedWithinWait"] = completedTask == articleTask
            };

            if (completedTask == articleTask)
            {
                var article = await articleTask.ConfigureAwait(false);
                foreach (var pair in ArticleDetails(article, includeContentLength: true))
                    details[pair.Key] = pair.Value;
            }

            return CompletedOutcome(name, category, stopwatch.ElapsedMilliseconds, details);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return ExceptionOutcome(name, category, stopwatch.ElapsedMilliseconds, ex);
        }
    }

    private static ProbeOutcome RunRedirectLoopProbe()
    {
        const string name = "network-redirect-loop";
        const string category = "network-resource";
        var stopwatch = Stopwatch.StartNew();

        try
        {
            using var server = AdversarialHttpServer.Start();
            var article = Reader.ParseArticle(new Uri(server.BaseUri, "/redirect").ToString());
            stopwatch.Stop();

            var details = ArticleDetails(article, includeContentLength: true);
            details["redirectHits"] = server.GetHits("/redirect");
            return CompletedOutcome(name, category, stopwatch.ElapsedMilliseconds, details);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return ExceptionOutcome(name, category, stopwatch.ElapsedMilliseconds, ex);
        }
    }

    private static ProbeOutcome RunCookieRoundTripProbe()
    {
        const string name = "network-cookie-roundtrip";
        const string category = "network-isolation";
        var stopwatch = Stopwatch.StartNew();

        try
        {
            using var firstServer = AdversarialHttpServer.Start();
            using var secondServer = AdversarialHttpServer.Start();
            var first = Reader.ParseArticle(new Uri(firstServer.BaseUri, "/set-cookie").ToString());
            var second = Reader.ParseArticle(new Uri(secondServer.BaseUri, "/cookie-echo").ToString());
            stopwatch.Stop();

            var cookie = secondServer.GetCookie("/cookie-echo");
            var details = ArticleDetails(second, includeContentLength: true);
            details["firstArticleCompleted"] = first.Completed;
            details["firstServerPort"] = firstServer.BaseUri.Port;
            details["secondServerPort"] = secondServer.BaseUri.Port;
            details["setCookieHits"] = firstServer.GetHits("/set-cookie");
            details["cookieEchoHits"] = secondServer.GetHits("/cookie-echo");
            details["cookieHeader"] = cookie;
            details["cookieRoundTrippedAcrossReaderInstancesAndPorts"] = cookie?.Contains("adversarial=1", StringComparison.Ordinal) == true;
            return CompletedOutcome(name, category, stopwatch.ElapsedMilliseconds, details);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return ExceptionOutcome(name, category, stopwatch.ElapsedMilliseconds, ex);
        }
    }

    private static async Task<ProbeOutcome> RunNonImageConversionProbe()
    {
        const string name = "network-non-image-conversion";
        const string category = "network-image";
        var stopwatch = Stopwatch.StartNew();

        try
        {
            using var server = AdversarialHttpServer.Start();
            var imageUri = new Uri(server.BaseUri, "/fake.jpg");
            var article = Reader.ParseArticle(
                new Uri(server.BaseUri, "/article").ToString(),
                text: AdversarialFixtures.CreateImageDocument(imageUri));

            await article.ConvertImagesToDataUriAsync(minSize: 1_000).ConfigureAwait(false);
            stopwatch.Stop();

            var details = ArticleDetails(article, includeContentLength: true);
            details["fakeImageHits"] = server.GetHits("/fake.jpg");
            details["convertedToDataUri"] = article.Content.Contains("data:image/jpeg;base64,", StringComparison.Ordinal);
            details["inlinedNonImageBytes"] = article.Content.Contains("this is not image bytes", StringComparison.Ordinal)
                || article.Content.Contains("dGhpcyBpcyBub3QgaW1hZ2UgYnl0ZXM", StringComparison.Ordinal);
            return CompletedOutcome(name, category, stopwatch.ElapsedMilliseconds, details);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return ExceptionOutcome(name, category, stopwatch.ElapsedMilliseconds, ex);
        }
    }

    private static async Task<ProbeOutcome> RunDataUriImageProbe()
    {
        const string name = "network-data-uri-image-probe";
        const string category = "network-image";
        var stopwatch = Stopwatch.StartNew();

        try
        {
            var article = Reader.ParseArticle(
                "https://example.com/article",
                text: AdversarialFixtures.CreateDataUriImageDocument());

            using var cancellation = new CancellationTokenSource(2_000);
            var images = await article.GetImagesAsync(minSize: 1, cancellation.Token).ConfigureAwait(false);
            await article.ConvertImagesToDataUriAsync(minSize: 1).ConfigureAwait(false);
            stopwatch.Stop();

            var details = ArticleDetails(article, includeContentLength: true);
            details["imageCount"] = images.Count;
            details["contentContainsDataUri"] = article.Content.Contains("data:image/png;base64,", StringComparison.Ordinal);
            return CompletedOutcome(name, category, stopwatch.ElapsedMilliseconds, details);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return ExceptionOutcome(name, category, stopwatch.ElapsedMilliseconds, ex);
        }
    }

    private static Dictionary<string, object?> ArticleDetails(Article article, bool includeContentLength)
    {
        var firstError = article.Errors.FirstOrDefault();
        var details = new Dictionary<string, object?>
        {
            ["articleCompleted"] = article.Completed,
            ["isReadable"] = article.IsReadable,
            ["title"] = Truncate(article.Title),
            ["errorCount"] = article.Errors.Count,
            ["articleErrorType"] = firstError?.GetType().FullName,
            ["articleErrorMessage"] = Truncate(firstError?.Message)
        };

        if (includeContentLength)
            details["contentLength"] = article.Content?.Length ?? 0;

        return details;
    }

    private static string? Truncate(string? value, int length = 400)
    {
        if (value is null || value.Length <= length)
            return value;

        return value[..length] + "…";
    }

    private static ProbeOutcome CompletedOutcome(
        string name,
        string category,
        long elapsedMilliseconds,
        Dictionary<string, object?> details)
    {
        return new ProbeOutcome
        {
            Name = name,
            Category = category,
            Status = "completed",
            ElapsedMilliseconds = elapsedMilliseconds,
            Details = details
        };
    }

    private static ProbeOutcome ExceptionOutcome(string name, string category, long elapsedMilliseconds, Exception exception)
    {
        return new ProbeOutcome
        {
            Name = name,
            Category = category,
            Status = "exception",
            ElapsedMilliseconds = elapsedMilliseconds,
            ErrorType = exception.GetType().FullName,
            ErrorMessage = Truncate(exception.Message),
            Details = new Dictionary<string, object?>
            {
                ["exceptionType"] = exception.GetType().FullName,
                ["exceptionMessage"] = Truncate(exception.Message)
            }
        };
    }
}
