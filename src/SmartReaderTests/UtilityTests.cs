using SmartReader;
using System;
using Xunit;

namespace SmartReaderTests
{
    public class UtilityTests
    {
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
    }
}
