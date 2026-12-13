using AngleSharp.Html.Parser;
using RichardSzalay.MockHttp;
using SmartReader;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace SmartReaderTests
{
    public class PerformanceTests
    {
        [Fact]
        public void TestGetArticleDoesNotHang1()
        {
            // setting up mocking HttpClient
            var mockHttp = new MockHttpMessageHandler();
            var sourceContent = File.ReadAllText(Path.Combine("..", "..", "..", "test-performance", @"testFile1.html"));
            mockHttp.When("https://localhost/article")
                .Respond("text/html", sourceContent);

            var reader = new Reader("https://localhost/article");

            Reader.SetBaseHttpClientHandler(mockHttp);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Article article = reader.GetArticle();                       
            
            watch.Stop();
            var elapsedMs = watch.ElapsedMilliseconds;

            Assert.True(article.Completed);
            // it should be less than 10 seconds on a standard PC, but some CI need more time
            Assert.True(elapsedMs < 20000);
        }

        [Fact]
        public void TestGetArticleDoesNotHang2()
        {
            // setting up mocking HttpClient
            var mockHttp = new MockHttpMessageHandler();
            var sourceContent = File.ReadAllText(Path.Combine("..", "..", "..", "test-performance", @"testFile2.html"));

            string cleanedHtml = sourceContent;
            mockHttp.When("https://localhost/article")
                .Respond("text/html", cleanedHtml);

            var reader = new Reader("https://localhost/article");
            reader.PreCleanPage = true;
            // the file contains ~650k elements, over the default limit:
            // disable it to keep measuring performance on huge inputs
            reader.MaxElemsToParse = 0;

            Reader.SetBaseHttpClientHandler(mockHttp);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Article article = reader.GetArticle();

            watch.Stop();
            var elapsedMs = watch.ElapsedMilliseconds;

            Assert.True(article.Completed);
            // it should be less than 10 seconds on a standard PC, but some CI need more time
            Assert.True(elapsedMs < 20000);
        }

        [Fact]
        public async Task TestGetArticleIsCancelled()
        {
            // setting up mocking HttpClient
            var mockHttp = new MockHttpMessageHandler();
            var sourceContent = File.ReadAllText(Path.Combine("..", "..", "..", "test-performance", @"testFile2.html"));

            string cleanedHtml = sourceContent;
            mockHttp.When("https://localhost/article")
                .Respond("text/html", cleanedHtml);

            var reader = new Reader("https://localhost/article");
            // the file contains ~650k elements, over the default limit:
            // disable it so the test exercises cancellation rather than the limit
            reader.MaxElemsToParse = 0;

            Reader.SetBaseHttpClientHandler(mockHttp);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            CancellationTokenSource cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(8000));
            
            Article article = await reader.GetArticleAsync(cts.Token);

            watch.Stop();
            var elapsedMs = watch.ElapsedMilliseconds;

            Assert.False(article.Completed);
            Assert.True(elapsedMs < 10000);
        }
    }
}
