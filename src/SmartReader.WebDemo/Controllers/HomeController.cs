using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ganss.Xss;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Logging;
using SmartReader.WebDemo.Models;

namespace SmartReader.WebDemo.Controllers
{
    public class HomeController : Controller
    {
        private readonly ILogger<HomeController> _logger;

        public HomeController(ILogger<HomeController> logger)
        {
            _logger = logger;
        }

        public IActionResult Index()
        {
            return View();
        }

        [EnableRateLimiting("analyze")]
        public async Task<JsonResult> Analyze(string url, CancellationToken cancellationToken)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                || !string.IsNullOrEmpty(uri.UserInfo))
            {
                return Json(new { error = "Please provide a valid http(s) URL." });
            }

            Article article;

            try
            {
                using var sr = new Reader(uri.AbsoluteUri);
                article = await sr.GetArticleAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Analyze failed for {Url}", uri);
                return Json(new { error = "The analysis failed." });
            }

            // since this demo will be published, it's better to sanitize the content shown
            var sanitizer = new HtmlSanitizer();
            string content = sanitizer.Sanitize(article.Content);

            string images;
            try
            {
                using var imageCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                imageCts.CancelAfter(TimeSpan.FromSeconds(15));

                var found = await article.GetImagesAsync(cancellationToken: imageCts.Token).ConfigureAwait(false);
                images = $"{found.Count} images found";
            }
            catch (OperationCanceledException)
            {
                images = "image search timed out";
            }

            return Json(new
            {
                isReadable = article.IsReadable,
                title = article.Title,
                dir = article.Dir,
                featuredImage = article.FeaturedImage,
                byline = article.Byline,
                author = article.Author,
                publicationDate = article.PublicationDate,
                language = article.Language,
                length = article.Length,
                excerpt = article.Excerpt,
                timeToRead = article.TimeToRead,
                textContent = article.TextContent,
                content,
                images,
                error = article.Completed ? null : $"Could not extract the article: {article.Errors.FirstOrDefault()?.Message}"
            });
        }

        public IActionResult Privacy()
        {
            return View();
        }

        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public IActionResult Error()
        {
            return View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
        }
    }
}
