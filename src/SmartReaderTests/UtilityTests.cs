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
