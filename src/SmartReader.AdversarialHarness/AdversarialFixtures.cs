using System.Text;

namespace SmartReader.AdversarialHarness;

public static class AdversarialFixtures
{
    public const int DefaultDepth = 50_000;
    public const int IisLikeStackSize = 256 * 1024;
    public const int DefaultThreadStackSize = 1024 * 1024;

    public static string CreateNestedMarkup(int depth, string leafMarkup)
    {
        var sb = new StringBuilder(depth * 11 + leafMarkup.Length + 16);

        for (var i = 0; i < depth; i++)
            sb.Append("<div>");

        sb.Append(leafMarkup);

        for (var i = 0; i < depth; i++)
            sb.Append("</div>");

        return sb.ToString();
    }

    public static string CreateDeepNestingDocument(int depth = DefaultDepth)
    {
        var leaf = "deeply nested leaf text, with enough words to make the node visible to content heuristics.";
        return "<!doctype html><html><head><title>deep nesting probe</title></head><body>"
            + CreateNestedMarkup(depth, leaf)
            + "</body></html>";
    }

    public static string CreateNoscriptDeepChainDocument(int depth = DefaultDepth)
    {
        var nestedImage = CreateNestedMarkup(depth, "<img src=\"real.jpg\" alt=\"real image\">");

        return CreateArticleDocument(
            title: "noscript depth probe",
            body: "<section><img src=\"placeholder.jpg\" alt=\"placeholder\">"
                + "<noscript>" + nestedImage + "</noscript></section>");
    }

    public static string CreateDeepPhrasingDocument(int depth = 2_000, string tag = "del")
    {
        // nested phrasing elements (A/DEL/INS) exercise the recursive IsPhrasingContent
        // check when the pipeline decides whether containing divs should become paragraphs.
        // depth beyond ~511 is flattened by the HTML parser itself, which is exactly the
        // worst case the depth guard has to make safe on small stacks.
        var chain = new StringBuilder(depth * (tag.Length * 2 + 5) + 64);
        for (var i = 0; i < depth; i++)
            chain.Append('<').Append(tag).Append('>');
        chain.Append("phrasing leaf text");
        for (var i = 0; i < depth; i++)
            chain.Append("</").Append(tag).Append('>');

        return CreateArticleDocument(
            title: "phrasing depth probe",
            body: "<div>" + chain + "</div>");
    }

    public static string CreateArticleDocument(
        string title = "Adversarial baseline article",
        string head = "",
        string body = "",
        int paragraphCount = 8)
    {
        var paragraphs = new StringBuilder();
        for (var i = 0; i < paragraphCount; i++)
        {
            paragraphs.Append("<p>Paragraph ")
                .Append(i)
                .Append(" of the adversarial baseline article contains enough ordinary text, commas, and words to participate in readability scoring without being the focus of the probe. This sentence is repeated so the fixture remains deterministic.</p>");
        }

        return "<!doctype html><html><head><title>" + title + "</title>" + head + "</head><body><article>"
            + paragraphs
            + body
            + "</article></body></html>";
    }

    public static string CreateMalformedHreflangDocument()
    {
        return CreateArticleDocument(
            title: "malformed hreflang probe",
            head: "<link rel=\"alternate\" hreflang=\"it\" href=\"#fragment-only\">");
    }

    public static string CreateJsonLdDocument(string jsonLd)
    {
        return CreateArticleDocument(
            title: "HTML fallback title",
            head: "<script type=\"application/ld+json\">" + jsonLd + "</script>");
    }

    public static string CreateScoreInjectionDocument(string? score)
    {
        var encodedScore = score?.Replace("&", "&amp;").Replace("\"", "&quot;");
        var scoreAttribute = encodedScore is null ? "" : " readability-score=\"" + encodedScore + "\"";
        var legitimateParagraphs = new StringBuilder();
        for (var i = 0; i < 5; i++)
        {
            legitimateParagraphs.Append("<p>LEGITIMATE-CANDIDATE-MARKER paragraph ")
                .Append(i)
                .Append(" contains substantially more ordinary article text, commas, descriptive words, and explanatory content, so it should ordinarily outscore the injected candidate.</p>");
        }

        return "<!doctype html><html><head><title>score injection probe</title></head><body><article>"
            + "<div id=\"legitimate-candidate\">" + legitimateParagraphs + "</div>"
            + "<div id=\"injected-candidate\" class=\"injected-candidate-class\"" + scoreAttribute + ">"
            + "<p>INJECTED-CANDIDATE-MARKER with just enough text to be scored as a paragraph.</p>"
            + "<p>hook</p>"
            + "</div></article></body></html>";
    }

    public static string CreateDatatableDocument()
    {
        return CreateArticleDocument(
            title: "datatable injection probe",
            body: "<table datatable=\"true\"><tr><td>one</td><td>two</td></tr><tr><td>three</td><td>four</td></tr></table>");
    }

    public static string CreateDeepDataTableAncestorDocument(int depth = 4_000, int leafCount = 20_000)
    {
        // Sections are used for the deep chain so that chain nodes are not themselves
        // examined by conditional cleaning; the cost being probed is the per-leaf
        // ancestor walk, not subtree scans of the chain.
        var leaves = new StringBuilder(leafCount * 23);
        for (var i = 0; i < leafCount; i++)
            leaves.Append("<ul><li>x</li></ul>");

        var chain = new StringBuilder(depth * 19 + leaves.Length + 16);
        for (var i = 0; i < depth; i++)
            chain.Append("<section>");
        chain.Append(leaves);
        for (var i = 0; i < depth; i++)
            chain.Append("</section>");

        return CreateArticleDocument(
            title: "deep data table ancestor probe",
            body: "<table summary=\"probe data table\"><tr><td>cell text</td><td>"
                + chain
                + "</td></tr><tr><td>more</td><td>cells</td></tr></table>");
    }

    public static string CreateCredentialLeakDocument()
    {
        return CreateArticleDocument(
            title: "credential leak probe",
            head: "<link rel=\"alternate\" hreflang=\"it\" href=\"/it/article\">",
            body: "<p><a href=\"/relative-target\">a relative link that should not carry credentials</a> surrounded by enough ordinary article text, commas, and words to keep the link density low.</p>");
    }

    public static string CreatePreCleanDocument()
    {
        return CreateArticleDocument(
            title: "pre-clean probe",
            body: "<div><p>   </p><p>&nbsp;</p></div>",
            paragraphCount: 0);
    }

    public static string CreateActiveContentDocument()
    {
        const string png = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

        const string commaRichText = "This form contains enough article-like text, with commas, repeated commas, more commas, additional commas, extra commas, further commas, still more commas, another comma, one more comma, and a final comma, so the conditional cleaner keeps it.";

        return CreateArticleDocument(
            title: "active content probe",
            body: "<meta http-equiv=\"refresh\" content=\"0;url=https://example.invalid/refresh\">"
                + "<p onclick=\"alert(1)\"><a href=\"javascript:alert(1)\">javascript link</a></p>"
                + "<p><a href=\"vbscript:evil\">vbscript link</a></p>"
                + "<p><a href=\"file:///etc/passwd\">file link</a></p>"
                + "<img src=\"" + png + "\" alt=\"data image\">"
                + "<video poster=\"data:text/html;base64,PHNjcmlwdD5hbGVydCgxKTwvc2NyaXB0Pg==\"></video>"
                + "<iframe src=\"https://evil.example/?//youtube.com\" srcdoc=\"<script>alert(1)</script>\"></iframe>"
                + "<embed src=\"https://evil.example/?//youtube.com\">"
                + "<object data=\"https://evil.example/?//youtube.com\"></object>"
                + "<form action=\"javascript:alert(1)\"><p>" + commaRichText + "</p><button>submit</button></form>"
                + "<svg><a xlink:href=\"javascript:alert(1)\"><text>svg link</text></a></svg>");
    }

    public static string CreateImageDocument(Uri imageUri)
    {
        return CreateArticleDocument(
            title: "image fetch probe",
            body: "<figure><img src=\"" + imageUri + "\" alt=\"probe image\"><figcaption>probe image caption</figcaption></figure>");
    }

    public static string CreateDataUriImageDocument()
    {
        const string png = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";
        return CreateImageDocument(new Uri(png));
    }

    public static string CreateGiantSrcsetDocument(int length = 1_000_000)
    {
        var srcset = "/image.jpg " + new string('1', length);
        return CreateArticleDocument(
            title: "giant srcset probe",
            body: "<img src=\"/image.jpg\" srcset=\"" + srcset + "\" alt=\"srcset probe\">");
    }

    public static string CreateGiantClassDocument(int length = 1_000_000)
    {
        var className = "content " + string.Join(' ', Enumerable.Repeat("zzzzzzzzzz", Math.Max(1, length / 11)));
        return CreateArticleDocument(
            title: "giant class probe",
            body: "<div class=\"" + className + "\"><p>class probe text, with enough ordinary words to be scored by readability.</p></div>");
    }

    public static string CreateGiantMetaDocument(int length = 1_000_000)
    {
        var title = "og title " + new string('x', length);
        var property = "og:" + new string(' ', Math.Max(1, length / 10)) + "title";
        return CreateArticleDocument(
            title: "giant meta probe",
            head: "<meta property=\"" + property + "\" content=\"" + title + "\">");
    }

    public static string CreateGiantOgTitleDocument(int length = 10_000)
    {
        var title = "- " + new string('x', length);
        return CreateArticleDocument(
            title: "giant og:title probe",
            head: "<meta property=\"og:title\" content=\"" + title + "\">"
                + "<meta property=\"og:site_name\" content=\"SiteName\">");
    }

    public static string CreateHugeTitleAndHeadingsDocument(int titleTokens = 1_500, int headingCount = 80, int headingTokens = 500)
    {
        static string Tokens(string prefix, int count)
        {
            var sb = new StringBuilder(count * 8);
            for (var i = 0; i < count; i++)
            {
                sb.Append(prefix).Append(i).Append(' ');
            }
            return sb.ToString();
        }

        var headings = new StringBuilder();
        for (var i = 0; i < headingCount; i++)
        {
            headings.Append("<h2>").Append(Tokens("heading" + i + "token", headingTokens)).Append("</h2>");
        }

        return CreateArticleDocument(
            title: Tokens("titletoken", titleTokens),
            body: headings.ToString(),
            paragraphCount: 2);
    }

    public static string CreateHugeHtmlPage(int paddingBytes)
    {
        return "<!doctype html><html><head><title>huge response probe</title></head><body><article>"
            + "<p>short article body, with enough ordinary text and commas to parse as an article.</p>"
            + "<!--" + new string('x', paddingBytes) + "-->"
            + "</article></body></html>";
    }

    public static string CreateSmallStackDocument(int depth)
    {
        return CreateDeepNestingDocument(depth);
    }
}
