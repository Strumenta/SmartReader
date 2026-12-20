using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using SmartReader;
using System;
using System.Linq;
using Xunit;

namespace SmartReaderTests
{
    public class UtilityTests
    {
        private static string InnerTextOf(string markup)
        {
            var parser = new AngleSharp.Html.Parser.HtmlParser(new AngleSharp.Html.Parser.HtmlParserOptions());
            var doc = parser.ParseDocument($"<html><body>{markup}</body></html>");
            return SmartReader.NodeUtility.GetInnerText(doc.Body!);
        }

        [Theory]
        // upstream splits class attributes on /\s+/, so a preserved class survives
        // even when tab- or newline-separated from its neighbors
        [InlineData("page\thello", "page")]
        [InlineData("page\nhello", "page")]
        [InlineData("hello\tpage\tworld", "page")]
        [InlineData("page hello", "page")]
        public void TestCleanClassesSplitsOnAllWhitespace(string classAttr, string expected)
        {
            var parser = new HtmlParser(new HtmlParserOptions());
            var doc = parser.ParseDocument($"<html><body><div class=\"{classAttr}\">x</div></body></html>");
            var node = doc.QuerySelector("div")!;

            Readability.CleanClasses(node, new[] { "page" });

            Assert.Equal(expected, node.GetAttribute("class"));
        }

        [Theory]
        // SmartReader-specific extension: the prep loop removes paragraphs whose
        // only content is whitespace, including non-breaking spaces - the parser
        // decodes entities, so the DOM never contains the literal "&nbsp;" text.
        // numeric entities bypass the raw-html preprocessing (which only matches
        // the literal "&nbsp;") and decode to U+00A0 in the DOM
        [InlineData("<p>&#160;</p>")]
        [InlineData("<p>&#xA0;</p>")]
        [InlineData("<p> &#160;</p>")]
        public void TestWhitespaceOnlyParagraphsAreRemoved(string emptyParagraph)
        {
            var longParagraph = $"<p>{new string('y', 300)}</p>";
            var candidate = string.Concat(Enumerable.Repeat(longParagraph, 8));

            var html = "<html><head><title>A plain test article title here</title></head><body><div>"
                + candidate
                + emptyParagraph
                + "</div></body></html>";

            var article = Reader.ParseArticle("https://localhost/story", text: html);

            Assert.True(article.Completed, string.Join(" | ", article.Errors.Select(e => e.Message)));

            var parser = new HtmlParser(new HtmlParserOptions());
            var contentDoc = parser.ParseDocument($"<html><body>{article.Content}</body></html>");
            var whitespaceOnly = contentDoc.QuerySelectorAll("p")
                .Where(p => p.TextContent.Trim().Length == 0)
                .ToList();

            Assert.Empty(whitespaceOnly);
        }

        [Fact]
        public void TestGetInnerTextCollapsesUnicodeWhitespaceRuns()
        {
            // upstream /\s{2,}/g is Unicode-aware: runs of NBSP, em-space and mixed
            // whitespace collapse to a single regular space
            Assert.Equal("word word", InnerTextOf("<p>word&nbsp;&nbsp;&nbsp;word</p>"));
            Assert.Equal("word word", InnerTextOf("<p>word  word</p>"));
            Assert.Equal("word word", InnerTextOf("<p>word  word</p>"));
            Assert.Equal("word word", InnerTextOf("<p>word   word</p>"));
        }

        [Fact]
        public void TestGetInnerTextPreservesSingleWhitespace()
        {
            // parity nuance: upstream replaces only runs of 2+, so a lone whitespace
            // character - even a non-ASCII one - is preserved as-is
            Assert.Equal("word word", InnerTextOf("<p>word&nbsp;word</p>"));
        }

        [Fact]
        public void TestUnicodeWhitespaceCrossingContentThreshold()
        {
            // end-to-end: the sibling inclusion rule accepts P siblings longer than
            // 80 chars of normalized inner text. This paragraph measures 81 chars
            // when NBSP runs stay uncollapsed (the old behavior) but 77 collapsed,
            // so it must not be appended after normalization.
            var filler = new string('x', 38);
            var longParagraph = $"<p>{new string('y', 300)}</p>";
            var candidate = string.Concat(System.Linq.Enumerable.Repeat(longParagraph, 13));
            var siblingPara = $"<p>{filler}&nbsp;&nbsp;&nbsp;&nbsp;&nbsp;{filler}</p>";

            var html = "<html><head><title>A plain test article title here</title></head><body><div>"
                + $"<div>{candidate}</div>"
                + siblingPara
                + "</div></body></html>";

            var article = Reader.ParseArticle("https://localhost/story", text: html);

            Assert.True(article.Completed, string.Join(" | ", article.Errors.Select(e => e.Message)));
            Assert.DoesNotContain(filler, article.TextContent);
        }

        [Fact]
        public void TestUnicodeWhitespaceControlStillAppendedWhenGenuinelyLong()
        {
            // control: same construction but genuinely 82 chars after collapsing,
            // so the sibling is appended either way
            var filler = new string('x', 40);
            var longParagraph = $"<p>{new string('y', 300)}</p>";
            var candidate = string.Concat(System.Linq.Enumerable.Repeat(longParagraph, 13));
            var siblingPara = $"<p>{filler}&nbsp;&nbsp;{filler}</p>";

            var html = "<html><head><title>A plain test article title here</title></head><body><div>"
                + $"<div>{candidate}</div>"
                + siblingPara
                + "</div></body></html>";

            var article = Reader.ParseArticle("https://localhost/story", text: html);

            Assert.True(article.Completed, string.Join(" | ", article.Errors.Select(e => e.Message)));
            Assert.Contains(filler, article.TextContent);
        }

        [Fact]
        public void TestImageExtensionCaseSensitivityIsPinned()
        {
            // the base64-src removal scan is case-insensitive (upstream parity)
            Assert.True(NodeUtility.ContainsImageExtension("photo.JPG", ignoreCase: true));
            // the copy-selection patterns are case-sensitive (upstream parity)
            Assert.False(NodeUtility.LooksLikeLazyImageSrc("photo.JPG"));
            Assert.True(NodeUtility.LooksLikeLazyImageSrc("photo.jpg"));
            Assert.False(NodeUtility.LooksLikeLazyImageSrcset("photo.JPG 2x"));
            Assert.True(NodeUtility.LooksLikeLazyImageSrcset("photo.jpg 2x"));
        }

        [Theory]
        // overflow clipping is used on visible content (e.g. by Tailwind sites):
        // the class must not earn the element a negative weight, while a genuinely
        // hidden notice is still removed (upstream issue #903)
        [InlineData("overflow-hidden")]
        [InlineData("overflow-x-hidden")]
        [InlineData("overflow-y-hidden")]
        [InlineData("md:overflow-hidden")]
        [InlineData("dark:md:overflow-hidden")]
        [InlineData("!overflow-hidden")]
        [InlineData("overflow-hidden!")]
        public void TestOverflowHiddenContentIsNotPenalized(string overflowClass)
        {
            // mirrors the upstream overflow-hidden test page: the negative weight
            // drags the container score below the sibling-inclusion threshold
            var html = $"<html><head><title>Keeping content inside an overflow container</title></head><body><article>"
                + "<p>A reading view should keep the useful sections of an article, including sections whose containers clip overflowing content. A layout class can stop a wide image from extending beyond a column without making the explanation inside that column invisible. This introduction provides the context for the examples that follow.</p>"
                + $"<div class=\"{overflowClass}\">"
                + "<p>This explanation belongs to the article. The container uses overflow clipping to fit its contents into the page layout, while the paragraphs remain visible to readers. The class name alone does not indicate that the text is hidden, unrelated to the article, or unsuitable for the reading view.</p>"
                + "<p>A second paragraph continues the explanation inside the same container. It provides an example, adds context, and gives the reader more useful details. Keeping these paragraphs together preserves the author's intended structure when the surrounding layout and styling are removed from the page.</p>"
                + "</div>"
                + "<div class=\"hidden\"><p>This separate hidden notice is not part of the article.</p></div>"
                + "<p>The conclusion follows the clipped section and should remain after it. A complete reading view includes the introduction, the explanation in its container, and this final paragraph in their original order. Layout utilities should not cause the middle of an otherwise readable article to disappear during conditional cleanup.</p>"
                + "</article></body></html>";

            var article = Reader.ParseArticle("https://localhost/story", text: html);

            Assert.True(article.Completed, string.Join(" | ", article.Errors.Select(e => e.Message)));
            Assert.Contains("explanation belongs to the article", article.Content);
        }

        [Fact]
        public void TestMediaWikiHeadingSurvivesEditSectionLink()
        {
            // MediaWiki wraps headings in a div that also contains the [edit] link;
            // the link makes the wrapper link-heavy, so the heading is removed with
            // it - single-word headings especially (upstream issues #986, #998)
            var longParagraph = $"<p>{new string('y', 300)}</p>";
            var candidate = string.Concat(Enumerable.Repeat(longParagraph, 4));

            var html = "<html><head><title>A plain test article title here</title></head><body><div>"
                + candidate
                + "<div class=\"mw-heading mw-heading2\"><h2>Early life</h2><span class=\"mw-editsection\"><a href=\"https://localhost/w/index.php?title=Test&amp;action=edit\">edit</a></span></div>"
                + candidate
                + "</div></body></html>";

            var article = Reader.ParseArticle("https://localhost/story", text: html);

            Assert.True(article.Completed, string.Join(" | ", article.Errors.Select(e => e.Message)));
            Assert.Contains("Early life", article.Content);
            Assert.DoesNotContain("editsection", article.Content);
        }

        [Fact]
        public void TestMediaWikiEditSectionInsideHeadingIsRemoved()
        {
            // older MediaWiki markup puts the edit link inside the heading itself
            var longParagraph = $"<p>{new string('y', 300)}</p>";
            var candidate = string.Concat(Enumerable.Repeat(longParagraph, 4));

            var html = "<html><head><title>A plain test article title here</title></head><body><div>"
                + candidate
                + "<h2>Legacy markup<span class=\"mw-editsection\"><a href=\"https://localhost/edit\">edit</a></span></h2>"
                + candidate
                + "</div></body></html>";

            var article = Reader.ParseArticle("https://localhost/story", text: html);

            Assert.True(article.Completed, string.Join(" | ", article.Errors.Select(e => e.Message)));
            Assert.Contains("Legacy markup", article.Content);
            Assert.DoesNotContain("editsection", article.Content);
        }

        [Fact]
        public void TestEmptyListItemShellsAreRemoved()
        {
            // when the content of a list item is removed by the cleaning passes
            // (here: input elements), the shell must not survive as a meaningless
            // bullet; the list survives because of its real items
            var longParagraph = $"<p>{new string('y', 300)}</p>";
            var candidate = string.Concat(Enumerable.Repeat(longParagraph, 4));

            var html = "<html><head><title>A plain test article title here</title></head><body><div>"
                + candidate
                + "<ul><li>First real item with enough text</li>"
                + "<li> </li>"
                + "<li><input type=\"text\"></li>"
                + "<li>Second real item with enough text</li></ul>"
                + candidate
                + "</div></body></html>";

            var article = Reader.ParseArticle("https://localhost/story", text: html);

            Assert.True(article.Completed, string.Join(" | ", article.Errors.Select(e => e.Message)));
            Assert.Contains("First real item", article.Content);
            Assert.Contains("Second real item", article.Content);
            Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(article.Content, "<li\\b").Count);
        }

        [Fact]
        public void TestListItemWithOnlyAnImageIsKept()
        {
            // an item without text still renders something if it carries media
            var longParagraph = $"<p>{new string('y', 300)}</p>";
            var candidate = string.Concat(Enumerable.Repeat(longParagraph, 4));

            var html = "<html><head><title>A plain test article title here</title></head><body><div>"
                + candidate
                + "<ul><li>First real item with enough text</li>"
                + "<li><img src=\"https://localhost/image.jpg\" width=\"400\" height=\"300\"></li>"
                + "<li>Second real item with enough text</li></ul>"
                + candidate
                + "</div></body></html>";

            var article = Reader.ParseArticle("https://localhost/story", text: html);

            Assert.True(article.Completed, string.Join(" | ", article.Errors.Select(e => e.Message)));
            Assert.Contains("image.jpg", article.Content);
        }

        [Fact]
        public void TestEmptyListItemShellInsideDataTableIsKept()
        {
            // content inside data tables is exempt from the shell removal, as for
            // the other cleaning passes, so that tabular structure is preserved
            var longParagraph = $"<p>{new string('y', 300)}</p>";
            var candidate = string.Concat(Enumerable.Repeat(longParagraph, 4));

            var html = "<html><head><title>A plain test article title here</title></head><body><div>"
                + candidate
                + "<table summary=\"data\"><tr><th>Key</th><th>Value</th></tr>"
                + "<tr><td>alpha</td><td><ul><li><input type=\"text\"></li><li>real table content</li></ul></td></tr>"
                + "<tr><td>beta</td><td>gamma</td></tr></table>"
                + candidate
                + "</div></body></html>";

            var article = Reader.ParseArticle("https://localhost/story", text: html);

            Assert.True(article.Completed, string.Join(" | ", article.Errors.Select(e => e.Message)));
            Assert.Contains("real table content", article.Content);
            Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(article.Content, "<li\\b").Count);
        }

        [Fact]
        public void TestListWhoseItemsAreAllShellsDisappears()
        {
            // a list left without any item with content must not render as an
            // empty bullet list at all
            var longParagraph = $"<p>{new string('y', 300)}</p>";
            var candidate = string.Concat(Enumerable.Repeat(longParagraph, 4));

            var html = "<html><head><title>A plain test article title here</title></head><body><div>"
                + candidate
                + "<ul id=\"shell-list\"><li> </li><li><input type=\"text\"></li></ul>"
                + candidate
                + "</div></body></html>";

            var article = Reader.ParseArticle("https://localhost/story", text: html);

            Assert.True(article.Completed, string.Join(" | ", article.Errors.Select(e => e.Message)));
            Assert.DoesNotContain("shell-list", article.Content);
            Assert.DoesNotContain("<li", article.Content);
        }

        [Fact]
        public void TestDataTableWithHeaderInClassNameIsNotRemoved()
        {
            // Wikipedia data tables use class="wikitable sortable plainrowheaders":
            // "plainrowheaders" matches the "header" unlikely-candidate pattern,
            // and the table element itself was not exempt the way elements inside
            // a table are (upstream issue #1036)
            var longParagraph = $"<p>{new string('y', 300)}</p>";
            var candidate = string.Concat(Enumerable.Repeat(longParagraph, 8));

            var html = "<html><head><title>A plain test article title here</title></head><body><div>"
                + candidate
                + "<table class=\"wikitable sortable plainrowheaders\"><caption>Filmography</caption>"
                + "<tr><th scope=\"col\">Year</th><th scope=\"col\">Title</th></tr>"
                + "<tr><td>2001</td><td>Example film</td></tr>"
                + "</table>"
                + "</div></body></html>";

            var article = Reader.ParseArticle("https://localhost/story", text: html);

            Assert.True(article.Completed, string.Join(" | ", article.Errors.Select(e => e.Message)));
            Assert.Contains("Filmography", article.Content);
            Assert.Contains("Example film", article.Content);
        }

        [Fact]
        public void TestVideoOnlyParagraphIsNotRemoved()
        {
            // a paragraph whose only content is a video is not empty, so it must
            // survive the empty-paragraph cleanup (upstream issue #957)
            var longParagraph = $"<p>{new string('y', 300)}</p>";
            var candidate = string.Concat(Enumerable.Repeat(longParagraph, 8));

            var html = "<html><head><title>A plain test article title here</title></head><body><div>"
                + candidate
                + "<p><video src=\"https://localhost/clip.mp4\"></video></p>"
                + "<div><video><source src=\"https://localhost/nested.mp4\"></video></div>"
                + "<p></p>"
                + "</div></body></html>";

            var article = Reader.ParseArticle("https://localhost/story", text: html);

            Assert.True(article.Completed, string.Join(" | ", article.Errors.Select(e => e.Message)));
            Assert.Contains("clip.mp4", article.Content);
            Assert.Contains("nested.mp4", article.Content);
        }

        [Theory]
        // S, BDI and U are HTML5 phrasing content: without them a paragraph
        // containing them can be split around the element (upstream issue #997)
        [InlineData("s")]
        [InlineData("bdi")]
        [InlineData("u")]
        public void TestStrikethroughBdiUnderlineArePhrasingContent(string tag)
        {
            var parser = new HtmlParser(new HtmlParserOptions());
            var doc = parser.ParseDocument($"<html><body><{tag}>text</{tag}></body></html>");

            Assert.True(NodeUtility.IsPhrasingContent(doc.QuerySelector(tag)!));
        }

        [Fact]
        public void TestStyleWithMultipleVisibilityTermsReturnsCorrectVisibility()
        {
            var style = "background-color: rgb(255, 255, 255); border: 1px solid rgb(204, 204, 204); box-shadow: rgba(0, 0, 0, 0.2) 2px 2px 3px; position: absolute; transition: visibility 0s linear 0.3s, opacity 0.3s linear 0s; opacity: 0; visibility: hidden; z-index: 2000000000; left: 0px; top: -10000px;";

            Assert.Equal("hidden", NodeUtility.GetVisibilityFromStyle(style).ToString());
        }

        [Fact]
        public void TestTextSimilarity()
        {
            var similarity = Readability.TextSimilarity("Dublin Core property title", "Test document title");
            
            Assert.True(similarity < 0.75);
        }

        [Theory]
        [InlineData("same title", "same title", 1.0)]
        [InlineData("alpha beta", "gamma delta", 0.0)]
        [InlineData("Mixed CASE Words", "mixed case words", 1.0)]
        [InlineData("one one two", "one three", 0.4444444)]
        [InlineData("!!!", "one", 0.0)]
        public void TestTextSimilarityExpectedValues(string textA, string textB, double expected)
        {
            Assert.Equal(expected, Readability.TextSimilarity(textA, textB), 5);
        }

        [Fact]
        public void TestStyleWithDisplayTextDoesNotCrash()
        {
            var style = "border:0;vertical-align:middle;font-family:PFDinDisplayProLight;font-size:13px;font-style:normal;font-weight:normal;letter-spacing:normal;text-align:start;text-indent:0;text-transform:none;text-decoration:none";

            Assert.Equal("", NodeUtility.GetDisplayFromStyle(style).ToString());
        }

        [Theory]
        [InlineData("display:none", "none")]
        [InlineData("display: none", "none")]
        [InlineData("display: none;", "none")]
        [InlineData("color: red; display: none", "none")]
        [InlineData("display: none; color: red", "none")]
        [InlineData("DISPLAY: NONE", "NONE")]
        [InlineData("display : none", "none")]
        [InlineData("display: none !important", "none")]
        [InlineData("display: block", "block")]
        [InlineData("xdisplay: none", "")]
        [InlineData("color: red", "")]
        public void TestGetDisplayFromStyle(string style, string expected)
        {
            Assert.Equal(expected, NodeUtility.GetDisplayFromStyle(style).ToString());
        }

        [Theory]
        [InlineData("display: none", true)]
        [InlineData("display:none", true)]
        [InlineData("visibility: hidden", true)]
        [InlineData("visibility: collapse", true)]
        [InlineData("display: block", false)]
        [InlineData("xdisplay: none", false)]
        [InlineData("color: red", false)]
        public void TestIsHidden(string style, bool expected)
        {
            var parser = new AngleSharp.Html.Parser.HtmlParser();
            var doc = parser.ParseDocument($"<html><body><div style=\"{style}\"></div></body></html>");

            Assert.Equal(expected, NodeUtility.IsHidden(doc.Body.FirstElementChild));
        }

        [Fact]
        public void TestFlattenDeepTreeMovesOverflowingElementsToSiblings()
        {
            var document = CreateDocumentWithDivChain(8);

            var moved = NodeUtility.FlattenDeepTree(document.DocumentElement!, 5);

            Assert.Equal(5, moved);
            Assert.Equal(4, GetMaxElementDepth(document.DocumentElement!));
            Assert.Equal(8, document.GetElementsByTagName("div").Length);
            Assert.Contains("leaf text", document.Body!.TextContent, StringComparison.Ordinal);

            var secondDiv = document.GetElementById("div-2")!;
            Assert.Equal(
                new[] { "div-3", "div-4", "div-5", "div-6", "div-7", "div-8" },
                secondDiv.Children.Select(child => child.Id).ToArray());
        }

        [Fact]
        public void TestFlattenDeepTreePreservesTrailingSiblingOrder()
        {
            var parser = new HtmlParser();
            var document = parser.ParseDocument("<!doctype html><html><body><div id=\"div-1\"><div id=\"div-2\"><div id=\"div-3\"><div id=\"deep-1\">one<div id=\"deep-2\">two</div></div></div><span id=\"after\">after</span></div></div></body></html>");

            var moved = NodeUtility.FlattenDeepTree(document.DocumentElement!, 5);

            Assert.Equal(2, moved);
            Assert.Equal(4, GetMaxElementDepth(document.DocumentElement!));
            var parent = document.GetElementById("div-2")!;
            Assert.Equal(
                new[] { "div-3", "deep-1", "deep-2", "after" },
                parent.Children.Select(child => child.Id).ToArray());
            Assert.Contains("one", document.Body!.TextContent, StringComparison.Ordinal);
            Assert.Contains("two", document.Body!.TextContent, StringComparison.Ordinal);
        }

        [Fact]
        public void TestFlattenDeepTreeDisabledLeavesTreeUnchanged()
        {
            var document = CreateDocumentWithDivChain(8);
            var originalDepth = GetMaxElementDepth(document.DocumentElement!);

            var moved = NodeUtility.FlattenDeepTree(document.DocumentElement!, 0);

            Assert.Equal(0, moved);
            Assert.Equal(originalDepth, GetMaxElementDepth(document.DocumentElement!));
        }

        [Theory]
        [InlineData("image.jpg 600w, image2.jpg 1200w", "https://example.com/path/image.jpg 600w, https://example.com/path/image2.jpg 1200w")]
        [InlineData("a, b", "https://example.com/path/a, https://example.com/path/b")]
        [InlineData("image.jpg 123, other.jpg 2x", "image.jpg https://example.com/path/123, https://example.com/path/other.jpg 2x")]
        public void TestSrcsetLinearRewritePreservesLegacyBehavior(string input, string expected)
        {
            var parser = new HtmlParser();
            var document = parser.ParseDocument($"<html><body><img srcset=\"{input}\"></body></html>");

            Readability.FixRelativeUris(document.Body!, new Uri("https://example.com/path/article"), document);

            Assert.Equal(expected, document.GetElementsByTagName("img")[0]!.GetAttribute("srcset"));
        }

        [Fact]
        public void TestCleanTitleLinearRewritePreservesMultilineBehavior()
        {
            Assert.Equal("Article\nOther", Readability.CleanTitle("Article - Site\nOther - Site", "Site"));
            Assert.Equal("Article", Readability.CleanTitle("Article - Site trailing noise", "Site"));
            Assert.Equal("A double space", Readability.CleanTitle("A  double\t\tspace", "Site"));
        }

        private static IHtmlDocument CreateDocumentWithDivChain(int depth)
        {
            var parser = new HtmlParser();
            var document = parser.ParseDocument("<!doctype html><html><body></body></html>");
            IElement current = document.Body!;

            for (var i = 1; i <= depth; i++)
            {
                var child = document.CreateElement("div");
                child.Id = "div-" + i;
                current.AppendChild(child);
                current = child;
            }

            current.TextContent = "leaf text";
            return document;
        }

        private static int GetMaxElementDepth(INode root)
        {
            var maxDepth = 0;
            var nodes = new System.Collections.Generic.Stack<(INode Node, int Depth)>();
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
    }
}
