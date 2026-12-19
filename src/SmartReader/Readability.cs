using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Web;
using AngleSharp.Common;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Text;

namespace SmartReader
{
    /// <summary>
    /// <para>This class contains the heuristics and utility functions used to make an article readable.</para>
    /// <para>Put in a separate class to allow easier testing</para>
    /// </summary>
    internal static class Readability
    {
        private static readonly Regex RE_Tokenize = new Regex(@"\W+", RegexOptions.IgnoreCase | RegexOptions.Compiled, NodeUtility.RegexMatchTimeout);

        private static readonly Regex RE_UrlDate = new Regex("/(?<year>[0-9]{4})/(?<month>[0-9]{2})/((?<day>[0-9]{2})/)?",
            RegexOptions.IgnoreCase | RegexOptions.Compiled, NodeUtility.RegexMatchTimeout);

        // See: https://schema.org/Article
        private static readonly HashSet<string> JsonLdArticleTypes = new(new[]
        {
            "Article", "AdvertiserContentArticle", "NewsArticle", "AnalysisNewsArticle", "AskPublicNewsArticle",
            "BackgroundNewsArticle", "OpinionNewsArticle", "ReportageNewsArticle", "ReviewNewsArticle", "Report",
            "SatiricalArticle", "ScholarlyArticle", "MedicalScholarlyArticle", "SocialMediaPosting", "BlogPosting",
            "LiveBlogPosting", "DiscussionForumPosting", "TechArticle", "APIReference"
        });

        private static readonly char[] s_space = { ' ' };

        private static readonly string[] s_img_picture_figure_video_audio_source =
            { "img", "picture", "figure", "video", "audio", "source" };

        /// <summary>
        /// Removes the class attribute from every element in the given
        /// subtree, except those that match the classesToPreserve array
        /// </summary>
        /// <param name="node">The root node from which all classes must be removed.</param>
        /// <param name="classesToPreserve">The classes to preserve.</param>
        internal static void CleanClasses(IElement node, string[] classesToPreserve)
        {
            var className = "";

            if (node.GetAttribute("class") is { Length: > 0 } @class)
            {
                className = string.Join(" ",
                    @class.Split(s_space, StringSplitOptions.RemoveEmptyEntries)
                        .Where(x => classesToPreserve.Contains(x)));
            }

            if (!string.IsNullOrEmpty(className))
            {
                node.SetAttribute("class", className);
            }
            else
            {
                node.RemoveAttribute("class");
            }

            for (node = node.FirstElementChild!; node != null; node = node.NextElementSibling!)
            {
                CleanClasses(node, classesToPreserve);
            }
        }

        /// <summary>
        /// Converts each &lt;a&gt; and &lt;img&gt; uri in the given element, and its descendants, to an absolute URI,
        /// ignoring #ref URIs.
        /// </summary>
        /// <param name="articleContent">The node in which to fix all relative uri</param>
        /// <param name="uri">The base uri</param>
        /// <param name="doc">The document to operate on</param>
        internal static void FixRelativeUris(IElement articleContent, Uri uri, IHtmlDocument doc)
        {
            var scheme = uri.Scheme;
            var prePath = uri.GetBase();
            var pathBase = uri.Scheme + "://" + uri.Host +
                           uri.AbsolutePath.Substring(0, uri.AbsolutePath.LastIndexOf('/') + 1);

            var links = articleContent.GetElementsByTagName("a").ToArray();

            for (int i = 0; i < links.Length; i++)
            {
                var link = links[i];

                var href = link.GetAttribute("href")!;
                if (!string.IsNullOrWhiteSpace(href))
                {
                    // Remove links with javascript: URIs, since
                    // they won't work after scripts have been removed from the page.
                    if (href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
                    {
                        // if the link only contains simple text content, it can be converted to a text node
                        if (link.ChildNodes.Length == 1 && link.ChildNodes.GetItemByIndex(0).NodeType == NodeType.Text)
                        {
                            var text = doc.CreateTextNode(link.TextContent);
                            link.Parent!.ReplaceChild(text, link);
                        }
                        else
                        {
                            // if the link has multiple children, they should all be preserved
                            var container = doc.CreateElement("span");
                            while (link.FirstChild != null)
                            {
                                container.AppendChild(link.FirstChild);
                            }

                            link.Parent!.ReplaceChild(container, link);
                        }
                    }
                    else
                    {
                        link.SetAttribute("href", uri.ToAbsoluteURI(href));
                    }
                }
            }

            var medias = NodeUtility.GetAllNodesWithTag(articleContent, s_img_picture_figure_video_audio_source);

            foreach (var media in medias)
            {
                if (media.GetAttribute("src") is string src)
                {
                    media.SetAttribute("src", uri.ToAbsoluteURI(src));
                }

                if (media.GetAttribute("poster") is string poster)
                {
                    media.SetAttribute("poster", uri.ToAbsoluteURI(poster));
                }

                if (media.GetAttribute("srcset") is string srcset)
                {
                    media.SetAttribute("srcset", AbsolutizeSrcset(srcset, uri));
                }
            }
        }

        private static string AbsolutizeSrcset(string srcset, Uri uri)
        {
            var result = new StringBuilder(srcset.Length);
            var position = 0;

            while (position < srcset.Length)
            {
                if (char.IsWhiteSpace(srcset[position]))
                {
                    result.Append(srcset[position]);
                    position++;
                    continue;
                }

                if (!TryMatchSrcsetCandidate(srcset, position, out var urlEnd, out var descriptorEnd,
                        out var separatorEnd, out var hasComma))
                {
                    var tokenEnd = position;
                    while (tokenEnd < srcset.Length && !char.IsWhiteSpace(srcset[tokenEnd]))
                        tokenEnd++;

                    result.Append(srcset, position, tokenEnd - position);
                    position = tokenEnd;
                    continue;
                }

                result.Append(uri.ToAbsoluteURI(srcset.Substring(position, urlEnd - position)));

                if (descriptorEnd > urlEnd)
                    result.Append(srcset, urlEnd, descriptorEnd - urlEnd);

                var separatorStart = descriptorEnd > urlEnd ? descriptorEnd : urlEnd;
                result.Append(srcset, separatorStart, separatorEnd - separatorStart);

                if (hasComma)
                {
                    result.Append(',');
                    separatorEnd++;
                }

                position = separatorEnd;
            }

            return result.ToString();
        }

        private static bool TryMatchSrcsetCandidate(string srcset, int start, out int urlEnd,
            out int descriptorEnd, out int separatorEnd, out bool hasComma)
        {
            urlEnd = 0;
            descriptorEnd = 0;
            separatorEnd = 0;
            hasComma = false;

            var tokenEnd = start;
            while (tokenEnd < srcset.Length && !char.IsWhiteSpace(srcset[tokenEnd]))
                tokenEnd++;

            if (TryMatchSrcsetDescriptor(srcset, tokenEnd, out var candidateDescriptorEnd)
                && TryMatchSrcsetSeparator(srcset, candidateDescriptorEnd, out separatorEnd, out hasComma))
            {
                urlEnd = tokenEnd;
                descriptorEnd = candidateDescriptorEnd;
                return true;
            }

            if (TryMatchSrcsetSeparator(srcset, tokenEnd, out separatorEnd, out hasComma))
            {
                urlEnd = tokenEnd;
                descriptorEnd = tokenEnd;
                return true;
            }

            for (var candidateEnd = tokenEnd - 1; candidateEnd > start; candidateEnd--)
            {
                if (srcset[candidateEnd] != ',')
                    continue;

                urlEnd = candidateEnd;
                descriptorEnd = candidateEnd;
                separatorEnd = candidateEnd;
                hasComma = true;
                return true;
            }

            return false;
        }

        private static bool TryMatchSrcsetDescriptor(string srcset, int start, out int end)
        {
            end = start;
            if (start >= srcset.Length || !char.IsWhiteSpace(srcset[start]))
                return false;

            var position = start;
            while (position < srcset.Length && char.IsWhiteSpace(srcset[position]))
                position++;

            var numberStart = position;
            while (position < srcset.Length && (char.IsDigit(srcset[position]) || srcset[position] == '.'))
                position++;

            if (position == numberStart
                || position >= srcset.Length
                || srcset[position] is not ('x' or 'X' or 'w' or 'W'))
                return false;

            end = position + 1;
            return true;
        }

        private static bool TryMatchSrcsetSeparator(string srcset, int start, out int separatorEnd, out bool hasComma)
        {
            separatorEnd = start;
            while (separatorEnd < srcset.Length && char.IsWhiteSpace(srcset[separatorEnd]))
                separatorEnd++;

            hasComma = separatorEnd < srcset.Length && srcset[separatorEnd] == ',';
            return hasComma || separatorEnd == srcset.Length;
        }

        private static readonly char[] titleSeparators = { '|', '-', '»', '/', '>' };

        private static string RemoveSiteNameSuffix(string title, string siteName)
        {
            StringBuilder? result = null;
            var copyPosition = 0;
            var lineStart = 0;

            while (lineStart <= title.Length)
            {
                var lineEnd = title.IndexOf('\n', lineStart);
                if (lineEnd < 0)
                    lineEnd = title.Length;

                var lastCaptureEnd = -1;
                var searchStart = lineStart;
                while (searchStart < lineEnd)
                {
                    var index = title.IndexOf(siteName, searchStart, StringComparison.OrdinalIgnoreCase);
                    if (index < 0 || index + siteName.Length > lineEnd)
                        break;

                    if (index - 3 >= lineStart
                        && title[index - 3] == ' '
                        && IsCleanTitleSeparator(title[index - 2])
                        && title[index - 1] == ' ')
                    {
                        lastCaptureEnd = index - 3;
                    }

                    searchStart = index + 1;
                }

                if (lastCaptureEnd >= 0)
                {
                    result ??= new StringBuilder(title.Length);
                    result.Append(title, copyPosition, lineStart - copyPosition);
                    result.Append(title, lineStart, lastCaptureEnd - lineStart);
                    copyPosition = lineEnd;
                }

                if (lineEnd == title.Length)
                    break;

                lineStart = lineEnd + 1;
            }

            if (result is null)
                return title;

            result.Append(title, copyPosition, title.Length - copyPosition);
            return result.ToString();
        }

        private static bool IsCleanTitleSeparator(char value)
        {
            return value is '|' or '-' or '\\' or '/' or '>' or '»';
        }

        private static bool IsArticleTitleSeparator(char value)
        {
            return value is '|' or '-' or '–' or '—' or '\\' or '/' or '>' or '»';
        }

        private static bool IsHierarchicalTitleSeparator(char value)
        {
            return value is '\\' or '/' or '>' or '»';
        }

        private static bool HasSpacedTitleSeparator(string value, bool hierarchicalOnly)
        {
            return FindSpacedTitleSeparators(value, hierarchicalOnly) >= 0;
        }

        private static int FindSpacedTitleSeparators(string value, bool hierarchicalOnly, bool findLast = false)
        {
            var result = -1;
            var position = 0;

            while (position + 2 < value.Length)
            {
                var separator = value[position + 1];
                var isSeparator = hierarchicalOnly
                    ? IsHierarchicalTitleSeparator(separator)
                    : IsArticleTitleSeparator(separator);

                if (char.IsWhiteSpace(value[position])
                    && isSeparator
                    && char.IsWhiteSpace(value[position + 2]))
                {
                    result = position;
                    if (!findLast)
                        return result;

                    position += 3;
                }
                else
                {
                    position++;
                }
            }

            return result;
        }

        private static string RemoveSpacedTitleSeparators(string value)
        {
            StringBuilder? result = null;
            var copyPosition = 0;
            var position = 0;

            while (position + 2 < value.Length)
            {
                if (char.IsWhiteSpace(value[position])
                    && IsArticleTitleSeparator(value[position + 1])
                    && char.IsWhiteSpace(value[position + 2]))
                {
                    result ??= new StringBuilder(value.Length);
                    result.Append(value, copyPosition, position - copyPosition);
                    position += 3;
                    copyPosition = position;
                }
                else
                {
                    position++;
                }
            }

            if (result is null)
                return value;

            result.Append(value, copyPosition, value.Length - copyPosition);
            return result.ToString();
        }

        private static string RemoveFirstTitleSegment(string value)
        {
            // mirrors the regex ^[^sep]*[sep]: the first run of non-separator
            // characters plus exactly one separator after it, so the first
            // segment of the title is dropped along with its trailing separator
            var position = 0;
            while (position < value.Length && !IsArticleTitleSeparator(value[position]))
                position++;

            if (position >= value.Length)
                return value;

            return value.Substring(position + 1);
        }

        private static int TitleWordCount(string value)
        {
            var count = 1;
            var inWhitespace = false;

            foreach (var character in value)
            {
                if (char.IsWhiteSpace(character))
                {
                    if (!inWhitespace)
                    {
                        count++;
                        inWhitespace = true;
                    }
                }
                else
                {
                    inWhitespace = false;
                }
            }

            return count;
        }

        private static string NormalizeWhitespaceRuns(string value)
        {
            var firstRun = -1;
            for (var i = 0; i + 1 < value.Length; i++)
            {
                if (char.IsWhiteSpace(value[i]) && char.IsWhiteSpace(value[i + 1]))
                {
                    firstRun = i;
                    break;
                }
            }

            if (firstRun < 0)
                return value;

            var result = new StringBuilder(value.Length);
            result.Append(value, 0, firstRun);

            var position = firstRun;
            while (position < value.Length)
            {
                if (char.IsWhiteSpace(value[position]))
                {
                    var runEnd = position + 1;
                    while (runEnd < value.Length && char.IsWhiteSpace(value[runEnd]))
                        runEnd++;

                    if (runEnd - position > 1)
                        result.Append(' ');
                    else
                        result.Append(value[position]);

                    position = runEnd;
                }
                else
                {
                    result.Append(value[position]);
                    position++;
                }
            }

            return result.ToString();
        }

        /// <summary>
        /// Clean the article title found in a tag
        /// </summary>
        /// <param name="title">Starting title</param>
        /// <param name="siteName">Name of the site</param>
        /// <returns>
        /// The clean title
        /// </returns>
        internal static string CleanTitle(string title, string? siteName)
        {
            // eliminate any text after a separator
            if (!string.IsNullOrEmpty(siteName) && title.IndexOfAny(titleSeparators) != -1)
            {
                // we eliminate the text after the separator only if it is the site name
                title = RemoveSiteNameSuffix(title, siteName!);
            }

            title = NormalizeWhitespaceRuns(title);

            return title;
        }

        /// <summary>
        /// Simplify nested elements
        /// </summary>
        /// <param name="articleContent">The document</param>
        /// <returns>
        /// The clean title
        /// </returns>
        internal static void SimplifyNestedElements(IElement articleContent)
        {
            var node = articleContent;

            while (node != null)
            {
                if (node.Parent != null && node.TagName is "DIV" or "SECTION" && !(node.Id is string id &&
                        id.StartsWith("readability", StringComparison.Ordinal)))
                {
                    if (NodeUtility.IsElementWithoutContent(node))
                    {
                        node = NodeUtility.RemoveAndGetNext(node);
                        continue;
                    }
                    else if (NodeUtility.HasSingleTagInsideElement(node, "DIV") ||
                             NodeUtility.HasSingleTagInsideElement(node, "SECTION"))
                    {
                        var child = node.Children.GetItemByIndex(0);
                        for (var i = 0; i < node.Attributes.Length; i++)
                        {
                            NodeUtility.SafeSetAttribute(child, node.Attributes.GetItemByIndex(i)!);
                        }

                        node.Parent.ReplaceChild(child, node);
                        node = child;
                        continue;
                    }
                }

                node = NodeUtility.GetNextNode(node);
            }
        }

        /// <summary>
        /// Get the article title
        /// </summary>
        /// <param name="doc">The document</param>
        /// <returns>
        /// The clean title
        /// </returns>
        internal static string GetArticleTitle(IHtmlDocument doc)
        {
            string origTitle = doc.Title?.Trim() ?? string.Empty;
            string curTitle = origTitle;

            try
            {
                // If they had an element with id "title" in their HTML
                if (typeof(string) != curTitle.GetType())
                    curTitle = origTitle = NodeUtility.GetInnerText(doc.GetElementsByTagName("title").GetItemByIndex(0));
            }
            catch (Exception)
            {
                /* ignore exceptions setting the title. */
            }

            var titleHadHierarchicalSeparators = false;

            static int wordCount(string str)
            {
                return TitleWordCount(str);
            }

            // If there's a separator in the title, first remove the final part
            if (HasSpacedTitleSeparator(curTitle, false))
            {
                titleHadHierarchicalSeparators = HasSpacedTitleSeparator(curTitle, true);

                var lastSeparatorIndex = FindSpacedTitleSeparators(origTitle, false, true);

                // If a separator was found, get its index and return the substring.
                curTitle = lastSeparatorIndex >= 0 ? origTitle.Substring(0, lastSeparatorIndex) : origTitle;

                // If the resulting title is too short, remove the first part instead:
                if (wordCount(curTitle) < 3)
                    curTitle = RemoveFirstTitleSegment(origTitle);
            }
            else if (curTitle.Contains(": "))
            {
                // Check if we have an heading containing this exact string, so we
                // could assume it's the full title.
                var headings = NodeUtility.GetAllNodesWithTag(
                    doc.DocumentElement,
                    new string[] { "h1", "h2" }
                );
                var trimmedTitle = curTitle.Trim();
                var match = headings.Any(heading =>
                    heading.TextContent.AsSpan().Trim().SequenceEqual(trimmedTitle.AsSpan()));

                // If we don't, let's extract the title out of the original title string.
                if (!match)
                {
                    curTitle = origTitle.Substring(origTitle.LastIndexOf(':') + 1);

                    // If the title is now too short, try the first colon instead:
                    if (wordCount(curTitle) < 3)
                        curTitle = origTitle.Substring(origTitle.IndexOf(':') + 1);
                }
            }
            else if (curTitle.Length > 150 || curTitle.Length < 15)
            {
                var hOnes = doc.GetElementsByTagName("h1");

                if (hOnes.Length == 1)
                    curTitle = NodeUtility.GetInnerText(hOnes.GetItemByIndex(0));
            }

            curTitle = NormalizeWhitespaceRuns(curTitle.Trim());

            // If we now have 4 words or fewer as our title, and either no
            // 'hierarchical' separators (\, /, > or ») were found in the original
            // title or we decreased the number of words by more than 1 word, use
            // the original title.
            var curTitleWordCount = wordCount(curTitle);
            if (curTitleWordCount <= 4 && (
                    !titleHadHierarchicalSeparators ||
                    curTitleWordCount !=
                    wordCount(RemoveSpacedTitleSeparators(origTitle)) - 1))
            {
                curTitle = origTitle;
            }

            return curTitle;
        }

        /// <summary>
        /// compares second text to first one
        /// 1 = same text, 0 = completely different text
        /// works the way that it splits both texts into words and then finds words that are unique in second text
        /// the result is given by the lower length of unique parts
        /// </summary>
        /// <param name="textA">first text to compare</param>
        /// <param name="textB">second text to compare</param>
        internal static float TextSimilarity(string textA, string textB)
        {
            var tokensA = new HashSet<string>(RE_Tokenize.Split(textA.ToLowerInvariant()).Where(x => x.Length != 0));
            var tokensB = RE_Tokenize.Split(textB.ToLowerInvariant()).Where(x => x.Length != 0).ToArray();
            if (tokensA.Count == 0 || tokensB is not { Length: > 0 })
            {
                return 0;
            }

            var uniqTokensB = tokensB.Where(token => !tokensA.Contains(token));
            var distanceB = (float)string.Join(" ", uniqTokensB).Length / string.Join(" ", tokensB).Length;
            return 1 - distanceB;
        }           

        private static bool IsJsonLdArticleType(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.String)
                return JsonLdArticleTypes.Contains(element.GetString()!);

            if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String
                        && JsonLdArticleTypes.Contains(item.GetString()!))
                        return true;
                }
            }

            return false;
        }

        private static bool IsSchemaOrgContext(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.String)
                return IsSchemaOrgUrl(element.GetString()!);

            return element.ValueKind == JsonValueKind.Object
                && element.TryGetProperty("@vocab", out JsonElement vocab)
                && vocab.ValueKind == JsonValueKind.String
                && IsSchemaOrgUrl(vocab.GetString()!);
        }

        private static bool IsSchemaOrgUrl(string value)
        {
            return value is "http://schema.org" or "http://schema.org/" or "https://schema.org" or "https://schema.org/";
        }

        private static string StripJsonLdCdataMarkers(string content)
        {
            var start = 0;
            while (start < content.Length && char.IsWhiteSpace(content[start]))
                start++;

            const string cdataStart = "<![CDATA[";
            if (start + cdataStart.Length <= content.Length
                && string.Compare(content, start, cdataStart, 0, cdataStart.Length, StringComparison.Ordinal) == 0)
            {
                content = content.Substring(start + cdataStart.Length);
            }

            var end = content.Length;
            while (end > 0 && char.IsWhiteSpace(content[end - 1]))
                end--;

            if (end >= 3 && content[end - 3] == ']' && content[end - 2] == ']' && content[end - 1] == '>')
                content = content.Substring(0, end - 3);

            return content;
        }

        /// <summary>
        /// Try to extract metadata from JSON-LD object.
        /// For now, only Schema.org objects of type Article or its subtypes are supported.
        /// </summary>
        /// <param name="doc">The document</param>
        /// <returns>Dictionary with any metadata that could be extracted (possibly none)</returns>
        internal static Dictionary<string, string> GetJSONLD(IHtmlDocument doc)
        {
            var jsonLDMetadata = new Dictionary<string, string>();

            var scripts = doc.DocumentElement.GetElementsByTagName("script");

            NodeUtility.ForEachElement(scripts, jsonLdElement =>
            {
                if (jsonLDMetadata.Count == 0 && jsonLdElement?.GetAttribute("type") is "application/ld+json")
                {
                    try
                    {
                        // Strip CDATA markers if present
                        var content = StripJsonLdCdataMarkers(jsonLdElement.TextContent);
                        using JsonDocument document = JsonDocument.Parse(content);

                        var root = document.RootElement;

                        // JsonLD can contain an array of elements
                        if(root.ValueKind == JsonValueKind.Array)
                        {
                            var elements = root.EnumerateArray();
                            foreach (var obj in elements)
                            {
                                if (obj.ValueKind == JsonValueKind.Object
                                    && obj.TryGetProperty("@type", out JsonElement valueArray)
                                    && IsJsonLdArticleType(valueArray))
                                {
                                    root = obj;
                                    break;
                                }
                            }
                        }

                        if (root.ValueKind != JsonValueKind.Object)
                        {
                            return;
                        }

                        // JsonLD can contain an array of elements inside property @graph
                        if (!root.TryGetProperty("@type", out JsonElement value)
                            && root.TryGetProperty("@graph", out value)
                            && value.ValueKind == JsonValueKind.Array)
                        {
                            var graph = value.EnumerateArray();
                            foreach (var obj in graph)
                            {
                                if (obj.ValueKind == JsonValueKind.Object
                                    && obj.TryGetProperty("@type", out value)
                                    && IsJsonLdArticleType(value))
                                {
                                    root = obj;
                                    break;
                                }
                            }
                        }


                        // Handle schema.org context objects
                        var matches = root.TryGetProperty("@context", out value)
                            && IsSchemaOrgContext(value);

                        if (!matches)
                        {
                            return;
                        }

                        if (!root.TryGetProperty("@type", out value)
                            || !IsJsonLdArticleType(value))
                        {
                            return;
                        }

                        if (root.TryGetProperty("name", out JsonElement name)
                            && name.ValueKind == JsonValueKind.String
                            && root.TryGetProperty("headline", out JsonElement headline)
                            && headline.ValueKind == JsonValueKind.String)
                        {
                            // we have both name and headline element in the JSON-LD. They should both be the same but some websites like aktualne.cz
                            // put their own name into "name" and the article title to "headline" which confuses Readability. So we try to check if either
                            // "name" or "headline" closely matches the html title, and if so, use that one. If not, then we use "name" by default.

                            var title = GetArticleTitle(doc);
                            var nameMatches = TextSimilarity(name.GetString()!.Trim(), title) > 0.75;
                            var headlineMatches = TextSimilarity(headline.GetString()!.Trim(), title) > 0.75;

                            if (headlineMatches && !nameMatches)
                            {
                                jsonLDMetadata["jsonld:title"] = headline.GetString()!.Trim();
                            }
                            else
                            {
                                jsonLDMetadata["jsonld:title"] = name.GetString()!.Trim();
                            }
                        }
                        else if (root.TryGetProperty("name", out value)
                                 && value.ValueKind == JsonValueKind.String)
                        {
                            jsonLDMetadata["jsonld:title"] = value.GetString()!.Trim();
                        }
                        else if (root.TryGetProperty("headline", out value)
                                 && value.ValueKind == JsonValueKind.String)
                        {
                            jsonLDMetadata["jsonld:title"] = value.GetString()!.Trim();
                        }

                        if (root.TryGetProperty("author", out value))
                        {
                            if (value.ValueKind == JsonValueKind.Object
                                && value.TryGetProperty("name", out JsonElement authorName)
                                && authorName.ValueKind == JsonValueKind.String)
                            {
                                jsonLDMetadata["jsonld:author"] = authorName.GetString()!.Trim();
                            }
                            else if (value.ValueKind == JsonValueKind.String)
                            {
                                jsonLDMetadata["jsonld:author"] = value.GetString()!.Trim();
                            }
                            else if (value.ValueKind == JsonValueKind.Array)
                            {
                                var byline = new List<string>();
                                foreach (var author in value.EnumerateArray())
                                {
                                    if (author.ValueKind == JsonValueKind.String)
                                        byline.Add(author.GetString()!.Trim());
                                    else if (author.ValueKind == JsonValueKind.Object
                                        && author.TryGetProperty("name", out JsonElement arrayAuthorName)
                                        && arrayAuthorName.ValueKind == JsonValueKind.String)
                                        byline.Add(arrayAuthorName.GetString()!.Trim());
                                }

                                if (byline.Count > 0)
                                    jsonLDMetadata["jsonld:author"] = String.Join(", ", byline);
                            }
                        }

                        if (root.TryGetProperty("description", out value)
                            && value.ValueKind == JsonValueKind.String)
                        {
                            jsonLDMetadata["jsonld:description"] = value.GetString()!.Trim();
                        }

                        if (root.TryGetProperty("publisher", out value)
                            && value.ValueKind == JsonValueKind.Object
                            && value.TryGetProperty("name", out JsonElement publisherName)
                            && publisherName.ValueKind == JsonValueKind.String)
                        {
                            jsonLDMetadata["jsonld:siteName"] = publisherName.GetString()!.Trim();
                        }

                        if (root.TryGetProperty("datePublished", out value)
                            && value.ValueKind == JsonValueKind.String)
                        {
                            jsonLDMetadata["jsonld:datePublished"] = value.GetString()!;
                        }

                        if (root.TryGetProperty("image", out value))
                        {
                            if (value.ValueKind == JsonValueKind.String)
                            {
                                jsonLDMetadata["jsonld:image"] = value.GetString()!;
                            }
                            else if (value.ValueKind == JsonValueKind.Object
                                && value.TryGetProperty("url", out JsonElement imageUrl)
                                && imageUrl.ValueKind == JsonValueKind.String)
                            {
                                jsonLDMetadata["jsonld:image"] = imageUrl.GetString()!;
                            }
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
            });

            return jsonLDMetadata;
        }

        private static bool IsUrl(string? url)
        {
            Uri uri;
            return url != null ? Uri.TryCreate(url, UriKind.RelativeOrAbsolute, out uri) : false;
        }

#nullable enable

        /// <summary>
        /// Returns the language declared by the document (html lang attribute, xml:lang
        /// attribute or meta tags), or null when none is found.
        /// </summary>
        /// <param name="doc">The document</param>
        /// <returns>The language found, or null</returns>
        internal static string? GetDocumentLanguage(IHtmlDocument doc)
        {
            var htmlElement = doc.GetElementsByTagName("html").GetItemByIndex(0);

            string? language = htmlElement?.GetAttribute("lang");

            if (string.IsNullOrEmpty(language))
                language = htmlElement?.GetAttribute("xml:lang");

            if (string.IsNullOrEmpty(language))
                language = doc.QuerySelector("meta[http-equiv=\"Content-Language\"]")?.GetAttribute("content");

            // this is wrong, but it's used
            if (string.IsNullOrEmpty(language))
                language = doc.QuerySelector("meta[name=\"lang\"]")?.GetAttribute("value");

            return language;
        }

        private static readonly string[] metaPropertyPrefixes = { "dc", "dcterm", "og", "twitter", "article" };
        private static readonly string[] metaPropertyNames = { "author", "creator", "description", "title", "published_time", "image", "site_name" };
        private static readonly string[] metaNamePrefixes = { "dc", "dcterm", "og", "twitter", "parsely", "weibo:article", "weibo:webpage" };
        private static readonly string[] metaNames = { "author", "creator", "pub-date", "description", "title", "image", "image-url", "site_name" };

        private static string? MatchMetaProperty(string value, StringComparison comparison)
        {
            for (var start = 0; start < value.Length; start++)
            {
                foreach (var prefix in metaPropertyPrefixes)
                {
                    if (!MatchesAt(value, start, prefix, comparison))
                        continue;

                    var position = start + prefix.Length;
                    while (position < value.Length && char.IsWhiteSpace(value[position]))
                        position++;

                    if (position >= value.Length || value[position] != ':')
                        continue;

                    position++;
                    while (position < value.Length && char.IsWhiteSpace(value[position]))
                        position++;

                    foreach (var name in metaPropertyNames)
                    {
                        if (!MatchesAt(value, position, name, comparison))
                            continue;

                        var end = position + name.Length;
                        if (end == value.Length || char.IsWhiteSpace(value[end]))
                            return prefix + ":" + name;
                    }
                }
            }

            return null;
        }

        private static bool MatchesAt(string value, int index, string expected, StringComparison comparison)
        {
            return index + expected.Length <= value.Length
                && string.Compare(value, index, expected, 0, expected.Length, comparison) == 0;
        }

        private static bool IsMetaName(string value)
        {
            var start = 0;
            while (start < value.Length && char.IsWhiteSpace(value[start]))
                start++;

            var end = value.Length;
            while (end > start && char.IsWhiteSpace(value[end - 1]))
                end--;

            var length = end - start;
            if (length == 0)
                return false;

            if (length == 4 && string.Compare(value, start, "name", 0, 4, StringComparison.OrdinalIgnoreCase) == 0)
                return true;

            foreach (var name in metaNames)
            {
                if (length < name.Length
                    || string.Compare(value, end - name.Length, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) != 0)
                    continue;

                var prefixEnd = end - name.Length;
                while (prefixEnd > start && char.IsWhiteSpace(value[prefixEnd - 1]))
                    prefixEnd--;

                if (prefixEnd == start)
                    return true;

                if (value[prefixEnd - 1] is not '-' and not '.' and not ':')
                    continue;

                prefixEnd--;
                while (prefixEnd > start && char.IsWhiteSpace(value[prefixEnd - 1]))
                    prefixEnd--;

                foreach (var prefix in metaNamePrefixes)
                {
                    if (prefixEnd - start == prefix.Length
                        && string.Compare(value, start, prefix, 0, prefix.Length, StringComparison.OrdinalIgnoreCase) == 0)
                        return true;
                }
            }

            return false;
        }

        private static string RemoveWhitespace(string value)
        {
            var firstWhitespace = -1;
            for (var i = 0; i < value.Length; i++)
            {
                if (char.IsWhiteSpace(value[i]))
                {
                    firstWhitespace = i;
                    break;
                }
            }

            if (firstWhitespace < 0)
                return value;

            var result = new StringBuilder(value.Length);
            result.Append(value, 0, firstWhitespace);
            for (var i = firstWhitespace + 1; i < value.Length; i++)
            {
                if (!char.IsWhiteSpace(value[i]))
                    result.Append(value[i]);
            }

            return result.ToString();
        }

        /// <summary>
        /// Attempts to get metadata for the article.
        /// </summary>
        /// <param name="doc">The document</param>
        /// <param name="uri">The uri, possibly used to check for a date</param>
        /// <param name="language">The language that was possibly found in the headers of the response</param>
        /// <param name="jsonLD">The dictionary containing metadata found in JSON LD</param>
        /// <returns>The metadata object with all the info found</returns>
        internal static Metadata GetArticleMetadata(IHtmlDocument doc, Uri uri, string? language,
            Dictionary<string, string> jsonLD)
        {
            var metadata = new Metadata();
            Dictionary<string, string> values = jsonLD;
            var metaElements = doc.GetElementsByTagName("meta");

            // Match "description", or Twitter's "twitter:description" (Cards)
            // in name attribute.
            // name is a single value

            // Match Facebook's Open Graph title & description properties.
            // property is a space-separated list of values

            // Find description tags.
            foreach (var element in metaElements)
            {
                var elementName = element.GetAttribute("name");
                var elementProperty = element.GetAttribute("property");
                var itemProp = element.GetAttribute("itemprop");
                var content = element.GetAttribute("content");

                // avoid issues with no meta tags
                if (content is null || content.Length == 0)
                {
                    continue;
                }

                var hasCaseSensitivePropertyMatch = false;
                string name = "";

                if (elementName is "author" || elementProperty is "author" || itemProp is "author")
                {
                    values["author"] = content;
                }

                if (elementProperty is { Length: > 0 })
                {
                    var propertyMatch = MatchMetaProperty(elementProperty, StringComparison.Ordinal);
                    if (propertyMatch is not null)
                    {
                        hasCaseSensitivePropertyMatch = true;
                        name = propertyMatch;

                        // multiple authors
                        values[name] = content.Trim();
                    }
                }

                if (!hasCaseSensitivePropertyMatch
                    && elementName is { Length: > 0 }
                    && IsMetaName(elementName))
                {
                    name = elementName;

                    // Convert to lowercase, remove any whitespace, and convert dots
                    // to colons so we can match below.
                    name = RemoveWhitespace(name.ToLowerInvariant()).Replace(".", ":");
                    values[name] = content.Trim();
                }
                else if (elementProperty is { Length: > 0 }
                    && MatchMetaProperty(elementProperty, StringComparison.OrdinalIgnoreCase) is not null)
                {
                    name = elementProperty;
                }
                else if (itemProp is { Length: > 0 }
                    && itemProp.IndexOf("datePublished", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    name = itemProp;
                }

                if (!string.IsNullOrEmpty(name))
                {
                    content = element.GetAttribute("content");
                    if (content is { Length: > 0 })
                    {
                        // Convert to lowercase and remove any whitespace
                        // so we can match below.
                        name = RemoveWhitespace(name.ToLowerInvariant());
                        if (!values.ContainsKey(name))
                            values.Add(name, content.Trim());
                    }
                }
            }

            // Find the the description of the article
            IEnumerable<string?> DescriptionKeys()
            {
                yield return values.GetValueOrDefault("jsonld:description");
                yield return values.GetValueOrDefault("description");
                yield return values.GetValueOrDefault("dc:description");
                yield return values.GetValueOrDefault("dcterm:description");
                yield return values.GetValueOrDefault("og:description");
                yield return values.GetValueOrDefault("weibo:article:description");
                yield return values.GetValueOrDefault("weibo:webpage:description");
                yield return values.GetValueOrDefault("twitter:description");
            }

            metadata.Excerpt = FirstNonEmptyValueOrDefault(DescriptionKeys()) ?? "";

            IEnumerable<string?> SiteNameKeys()
            {
                yield return values.GetValueOrDefault("jsonld:siteName");
                yield return values.GetValueOrDefault("og:site_name");
            }

            // Get the name of the site
            metadata.SiteName = FirstNonEmptyValueOrDefault(SiteNameKeys()) ?? "";

            // Find the title of the article
            IEnumerable<string?> TitleKeys()
            {
                yield return values.GetValueOrDefault("jsonld:title");
                yield return values.GetValueOrDefault("dc:title");
                yield return values.GetValueOrDefault("dcterm:title");
                yield return values.GetValueOrDefault("og:title");
                yield return values.GetValueOrDefault("weibo:article:title");
                yield return values.GetValueOrDefault("weibo:webpage:title");
                yield return values.GetValueOrDefault("twitter:title");
                yield return values.GetValueOrDefault("parsely-title");
                yield return values.GetValueOrDefault("title");
            }

            metadata.Title = FirstNonEmptyValueOrDefault(TitleKeys()) ?? "";

            // Let's try to eliminate the site name from the title
            metadata.Title = CleanTitle(metadata.Title, metadata.SiteName);

            // We did not find any title,
            // we try to get it from the title tag
            if (string.IsNullOrEmpty(metadata.Title))
                metadata.Title = GetArticleTitle(doc);

            static string? FirstNonEmptyValueOrDefault(IEnumerable<string?> values)
            {
                foreach (var value in values)
                {
                    if (!string.IsNullOrEmpty(value)) return value;
                }

                return null;
            }

            // added language extraction
            IEnumerable<string?> LanguageHeuristics()
            {
                yield return language;
                yield return GetDocumentLanguage(doc);
            }

            metadata.Language = FirstNonEmptyValueOrDefault(LanguageHeuristics()) ?? "";

            // Alternative language uris
            var linkElements = doc.GetElementsByTagName("link");

            foreach (var link in linkElements)
            {
                if (link.GetAttribute("rel") == "alternate")
                {
                    var hrefValue = link.GetAttribute("href") != null 
                        ? uri.ToAbsoluteURI(link.GetAttribute("href")!) 
                        : null;
                    var hreflangValue = link.GetAttribute("hreflang");

                    if (!string.IsNullOrWhiteSpace(hrefValue)
                        && !string.IsNullOrWhiteSpace(hreflangValue)
                        && hreflangValue != "x-default"
                        && !metadata.AlternativeLanguageUris.ContainsKey(hreflangValue!)
                        && Uri.TryCreate(hrefValue, UriKind.Absolute, out var alternateLanguageUri))
                    {
                        metadata.AlternativeLanguageUris.Add(hreflangValue!, alternateLanguageUri);
                    }
                }
            }


            // Find the featured image of the article
            IEnumerable<string?> FeaturedImageKeys()
            {
                yield return values.GetValueOrDefault("jsonld:image");
                yield return values.GetValueOrDefault("og:image");
                yield return values.GetValueOrDefault("twitter:image");
                yield return values.GetValueOrDefault("weibo:article:image");
                yield return values.GetValueOrDefault("weibo:webpage:image");
                yield return values.GetValueOrDefault("parsely-image-url");
            }

            metadata.FeaturedImage = FirstNonEmptyValueOrDefault(FeaturedImageKeys()) ?? "";
            
            string? articleAuthor = values.GetValueOrDefault("article:author") != null && !IsUrl(values.GetValueOrDefault("article:author")) ?
                values.GetValueOrDefault("article:author") : null;
            // We try to find a meta tag for the author.
            // Note that there is Open Graph tag for an author,
            // but it usually contains a profile URL of the author.
            // So we do not use it
            IEnumerable<string?> AuthorKeys()
            {
                yield return values.GetValueOrDefault("jsonld:author");
                yield return values.GetValueOrDefault("dc:creator");
                yield return values.GetValueOrDefault("dcterm:creator");
                yield return values.GetValueOrDefault("author");
                yield return values.GetValueOrDefault("parsely-author");
                yield return articleAuthor;
            }

            metadata.Author = FirstNonEmptyValueOrDefault(AuthorKeys()) ?? "";

            // added date extraction
            DateTime date;

            // added language extraction
            IEnumerable<DateTime?> DateHeuristics()
            {
                yield return values.TryGetValue("jsonld:datePublished", out var jsonLdDatePublished)
                             && DateTime.TryParse(jsonLdDatePublished, out date)
                    ? (DateTime?)date
                    : null;

                yield return values.TryGetValue("article:published_time", out var articlePublishedTime)
                             && DateTime.TryParse(articlePublishedTime, out date)
                    ? (DateTime?)date
                    : null;

                yield return values.TryGetValue("date", out var dateValue)
                             && DateTime.TryParse(dateValue, out date)
                    ? (DateTime?)date
                    : null;

                yield return values.TryGetValue("datepublished", out var datePublishedValue)
                             && DateTime.TryParse(datePublishedValue, out date)
                    ? (DateTime?)date
                    : null;

                yield return values.TryGetValue("weibo:article:create_at", out var weiboArticleCreateAt)
                             && DateTime.TryParse(weiboArticleCreateAt, out date)
                    ? (DateTime?)date
                    : null;

                yield return values.TryGetValue("weibo:webpage:create_at", out var weiboWebPageCreateAt)
                             && DateTime.TryParse(weiboWebPageCreateAt, out date)
                    ? (DateTime?)date
                    : null;

                yield return values.TryGetValue("parsely-pub-date", out var parselyPubDate)
                             && DateTime.TryParse(parselyPubDate, out date)
                    ? (DateTime?)date
                    : null;
            }

            metadata.PublicationDate = DateHeuristics().FirstOrDefault(d => d is not null);

            if (metadata.PublicationDate is null)
            {
                var times = doc.GetElementsByTagName("time");

                foreach (var time in times)
                {
                    if (!string.IsNullOrEmpty(time.GetAttribute("pubDate"))
                        && DateTime.TryParse(time.GetAttribute("datetime"), out date))
                    {
                        metadata.PublicationDate = date;
                    }
                }
            }

            if (metadata.PublicationDate is null)
            {
                // as a last resort check the URL for a date
                Match maybeDate = RE_UrlDate.Match(uri.PathAndQuery);

                if (maybeDate.Success)
                {
                    int month = int.Parse(maybeDate.Groups["month"].Value, CultureInfo.InvariantCulture);
                    int year = int.Parse(maybeDate.Groups["year"].Value, CultureInfo.InvariantCulture);

                    if (year >= 1 && month >= 1 && month <= 12)
                    {
                        // the number that we think represents a day can also represents some other things
                        int numberForDay = 1;
                        if (!string.IsNullOrEmpty(maybeDate.Groups["day"].Value))
                        {
                            int day = int.Parse(maybeDate.Groups["day"].Value, CultureInfo.InvariantCulture);
                            if (day >= 1 && day <= DateTime.DaysInMonth(year, month))
                                numberForDay = day;
                        }

                        metadata.PublicationDate = new DateTime(year, month, numberForDay);
                    }
                }
            }

            // in many sites the meta value is escaped with HTML entities,
            // so here we need to unescape it
            metadata.Title = HttpUtility.HtmlDecode(metadata.Title).Trim();
            metadata.Excerpt = HttpUtility.HtmlDecode(metadata.Excerpt).Trim();
            metadata.SiteName = HttpUtility.HtmlDecode(metadata.SiteName).Trim();

            return metadata;
        }
    }
}