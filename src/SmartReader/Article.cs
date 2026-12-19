using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using AngleSharp.Dom;

namespace SmartReader
{
    /// <summary>
    /// Parsed article
    /// </summary>
    /// <remarks>
    /// You should check the property <c>IsReadable</c> to know whether an article was actually found
    /// </remarks>
    public class Article
    {
        /// <value>The original URI of the source</value>
        public Uri Uri { get; }

        /// <value>The clean title</value>
        public string Title { get; }

        /// <value>The parsed byline</value>
        public string? Byline { get; }

        /// <value>The direction of the writing</value>
        public string? Dir { get; }

        /// <value>The URI of the main image</value>
        public string? FeaturedImage { get; private set; }

        /// <value>The HTML content</value>
        /// <remarks>
        /// <para><b>This HTML is not sanitized.</b> SmartReader is a content extractor, not a
        /// sanitizer: active content from the source page can survive in this output, including
        /// inline event handlers, dangerous URI schemes in media attributes
        /// (only <c>&lt;a href="javascript:…"&gt;</c> is neutered), embedded frames kept by the
        /// video check, form actions and meta refreshes.</para>
        /// <para>If you render this HTML in a browser, webview or any HTML-capable UI, sanitize it
        /// first with an allowlist-based sanitizer (e.g. HtmlSanitizer). Do not rely on piecemeal
        /// filtering of individual schemes or attributes.</para>
        /// </remarks>
        public string Content { get; private set; }

        /// <value>The excerpt, as provided by the metadata</value>
        public string? Excerpt { get; }

        /// <value>The language, as found by the language identification algorithm</value>
        public string? Language { get; }

        /// <value>Contains URIs for pages in alternative languages, where the key is the language code</value>
        public Dictionary<string, Uri> AlternativeLanguageUris { get; set; } = new();

        /// <value>The author, which can be parsed or read in the metadata</value>
        public string? Author { get; }

        /// <value>The name of the website, which can be parsed or read in the metadata </value>
        public string? SiteName { get; }

        /// <value>The publication date, which can be parsed or read in the metadata</value>
        public DateTime? PublicationDate { get; }

        /// <value>It indicates whether an article was actually found</value>
        public bool IsReadable { get; }

        /// <value>It contains the list of errors/exceptions</value>
        public List<Exception> Errors { get; } = new List<Exception>();

        /// <value>It indicates whether the process completed correctly</value>
        public bool Completed
        {
            get
            {
                return Errors.Count == 0;
            }
        }

        /// <summary>The function that will serialize the HTML content of the article</summary>
        /// <value>Default: return InnerHTML property</value>
        /// <remarks>This is process-global state shared by every article. In multi-tenant or long-running processes, restore the previous value when you are done (e.g. with try/finally).</remarks>
        public static Func<IElement, string> Serializer { get; set; } = new Func<IElement, string>(el => el.InnerHtml);

        /// <summary>The function that will extract the text from the HTML content</summary>
        /// <value>Default: the ConvertToPlaintext method</value>
        /// <remarks>This is process-global state shared by every article. In multi-tenant or long-running processes, restore the previous value when you are done (e.g. with try/finally).</remarks>
        public static Func<IElement, string> Converter { get; set; } = ConvertToPlaintext;

        private readonly IElement? _element = null;
        private readonly Reader? _reader;
        private TimeSpan? _timeToRead = null;

        internal IElement? Element => _element;

        /// <value>The average time to read</value>
        /// <remarks>It is based on http://iovs.arvojournals.org/article.aspx?articleid=2166061</remarks>
        public TimeSpan TimeToRead => _timeToRead ??= TimeToReadCalculator.Calculate(this);

        private string? _textContent;

        /// <value>The pure-text content cleaned to be readable</value>
        public string TextContent
        {
            get
            {
                if (_element is null) return string.Empty;

                return _textContent ??= NormalizeOutputText(Converter(_element)) ?? string.Empty;
            }
        }

        /// <value>The length in chars of <c>TextContent</c></value>
        public int Length => TextContent.Length;

        private static readonly Regex RE_EliminateTabs = new Regex("\t+", RegexOptions.Compiled, NodeUtility.RegexMatchTimeout);
        private static readonly Regex RE_NormalizeNewLines = new Regex("(\\r?\\n){3,}", RegexOptions.Compiled, NodeUtility.RegexMatchTimeout);


        /// <summary>The function that identify the language. The default method just returns the
        /// second argument.</summary>
        /// <value>Default: the IdentifyLanguage method</value>
        public static Func<string, string?, string?> LanguageIdentification { get; set; } = IdentifyLanguageUsingMetadata;

        /// <summary>The function that identify the language. The default method just returns the
        /// second argument.</summary>
        /// <value>Default: the IdentifyLanguage method</value>
        public static Func<string, string?, string?> CreateSummary { get; set; } = CreateSummaryUsingMetadata;

        private readonly bool _stripInvisibleCharacters = true;

        internal Article(Uri uri, string title, string? byline, string? dir, string? language, string? author, IElement element, Metadata metadata, bool readable, Reader reader)
        {
            _element = element;
            _reader = reader;
            _stripInvisibleCharacters = reader.StripInvisibleCharacters;

            Uri = uri;
            Title = NormalizeOutputText(title)!;
            Byline = NormalizeOutputText(string.IsNullOrWhiteSpace(byline) ? metadata.Author : byline);
            Dir = dir;
            Content = Serializer(element);
            Excerpt = NormalizeOutputText(CreateSummary(TextContent, metadata.Excerpt));
            Language = LanguageIdentification(TextContent, string.IsNullOrWhiteSpace(metadata.Language) ? language : metadata.Language);
            AlternativeLanguageUris = metadata.AlternativeLanguageUris;
            PublicationDate = metadata.PublicationDate;
            Author = NormalizeOutputText(string.IsNullOrWhiteSpace(metadata.Author) ? author : metadata.Author);
            SiteName = NormalizeOutputText(metadata.SiteName);
            IsReadable = readable;
            FeaturedImage = metadata.FeaturedImage;
        }

        private string? NormalizeOutputText(string? text)
        {
            if (text is null || !_stripInvisibleCharacters)
                return text;

            return TextUtility.StripInvisibleCharacters(text);
        }

        /// <summary>
        /// The constructor used when we fail to find an actual article
        /// </summary>
        internal Article(Uri uri, string title, bool readable)
        {
            IsReadable = readable;
            Uri = uri;
            Title = NormalizeOutputText(title)!;
            Content = "";
        }

        /// <summary>
        /// The constructor used when we fail to find an actual article because of an exception
        /// </summary>
        internal Article(Uri uri, string title, Exception exception)
        {
            IsReadable = false;
            Uri = uri;
            Title = NormalizeOutputText(title)!;
            Content = "";
            Errors.Add(exception);
        }

        /// <summary>
        /// Finds images contained in the article.
        /// </summary>
        /// <remarks>
        /// Security note: this method performs network requests to URLs chosen by the author
        /// of the page, even when the article was parsed from text rather than fetched by the
        /// library itself. Do not call it on untrusted documents if requests to arbitrary
        /// (possibly internal) addresses are a concern, and consider setting
        /// <c>Reader.MaxImagesToProbe</c> to bound the number of requests.
        /// </remarks>
        /// <param name="minSize">The minium size in bytes to be considered a image.</param>
        /// <param name="cancellationToken">a token to govern the cancellation of the operation.</param>
        /// <returns>
        /// A Task object with the images found
        /// </returns>
        public async Task<IReadOnlyList<Image>> GetImagesAsync(long minSize = 75_000, CancellationToken cancellationToken = default)
        {
            var imgs = _element?.GetElementsByTagName("img");

            if (imgs is null)
            {
                return Array.Empty<Image>();
            }

            var images = new List<Image>();
            int probed = 0;

            foreach (var img in imgs)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (img.GetAttribute("src") is { Length: > 0 } src)
                {
                    // src may still be an invalid URI (e.g. a fragment "#id"
                    // that FixRelativeUris intentionally leaves untouched)
                    if (!Uri.TryCreate(Uri.ToAbsoluteURI(src), UriKind.Absolute, out var imageUri))
                        continue;

                    var maxToProbe = _reader?.MaxImagesToProbe ?? 0;
                    if (maxToProbe > 0 && probed >= maxToProbe)
                        break;

                    long size = 0;

                    try
                    {
                        probed++;
                        size = await _reader!.GetImageSizeAsync(imageUri, cancellationToken);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { }

                    string? description = img.GetAttribute("alt");
                    string? title = img.GetAttribute("title");

                    if (size > minSize)
                    {
                        images.Add(new Image()
                        {
                            Size = size,
                            Source = imageUri,
                            Description = description,
                            Title = title
                        });
                    }
                }
            }

            // if there is no featured image, let's set the first one we found
            if (string.IsNullOrEmpty(FeaturedImage) && images.Count > 0)
            {
                FeaturedImage = images[0].Source!.ToString();
            }

            return images;
        }

        /// <summary>
        /// Check whether the string representing the image data is already an encoded image
        /// </summary>
        /// <param name="value">The string containing the image data</param>
        /// <returns>
        /// The results of the analysis on the data
        /// </returns>
        private static bool IsBase64ImageDataUri(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return false;

            const string pattern = "data:image/";

            if (!value.StartsWith(pattern, StringComparison.OrdinalIgnoreCase))
                return false;

            int base64Index = value.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase);
            if (base64Index < 0)
                return false;

            // validate the payload without decoding it: decoding would allocate
            // a byte array almost as big as the whole image just for a check
            int dataChars = 0;
            int padding = 0;

            for (int i = base64Index + ";base64,".Length; i < value.Length; i++)
            {
                char c = value[i];

                if (c == '=')
                {
                    padding++;
                }
                else if (char.IsWhiteSpace(c))
                {
                    continue;
                }
                else if (padding > 0 || !(c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '+' or '/'))
                {
                    return false;
                }
                else
                {
                    dataChars++;
                }
            }

            return dataChars > 0 && padding <= 2 && (dataChars + padding) % 4 == 0;
        }

        private static readonly HashSet<string> AllowedImageMimeTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            "image/jpeg", "image/png", "image/gif", "image/webp", "image/avif", "image/bmp",
            "image/x-icon", "image/vnd.microsoft.icon", "image/svg+xml", "image/tiff"
        };

        /// <summary>
        /// Convert images contained in the article to their data URI scheme representation
        /// </summary>
        /// <remarks>
        /// Security note: this method performs network requests to URLs chosen by the author
        /// of the page, even when the article was parsed from text rather than fetched by the
        /// library itself. Do not call it on untrusted documents if requests to arbitrary
        /// (possibly internal) addresses are a concern.
        /// </remarks>
        /// <param name="minSize">The minium size in bytes to be considered a image. Smaller images are removed</param>
        /// <returns>
        /// An empty Task object
        /// </returns>
        public async Task ConvertImagesToDataUriAsync(long minSize = 75000)
        {
            await ConvertImagesToDataUriAsync(minSize, CancellationToken.None).ConfigureAwait(false);
        }

        /// <summary>
        /// Convert images contained in the article to their data URI scheme representation
        /// </summary>
        /// <param name="minSize">The minium size in bytes to be considered a image. Smaller images are removed</param>
        /// <param name="cancellationToken">a token to govern the cancellation of the operation.</param>
        /// <returns>
        /// An empty Task object
        /// </returns>
        public async Task ConvertImagesToDataUriAsync(long minSize, CancellationToken cancellationToken)
        {
            if (_element is null) return;

            foreach (var img in _element.GetElementsByTagName("img"))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (img.GetAttribute("src") is { Length: > 0 } src)
                {
                    // ignore base64 images as they are already .... base64 images
                    if (IsBase64ImageDataUri(src))
                    {
                        continue;
                    }

                    if (!Uri.TryCreate(Uri.ToAbsoluteURI(src), UriKind.Absolute, out var imageUri))
                        continue;

                    try
                    {
                        // download image
                        var (bytes, contentType) = await _reader!.GetImageBytesAsync(imageUri, cancellationToken).ConfigureAwait(false);

                        // only convert responses that are actually images, deriving the data URI
                        // mime type from the response instead of the URL extension
                        if (contentType is null || !AllowedImageMimeTypes.Contains(contentType))
                            continue;

                        if (bytes.LongLength > minSize)
                        {
                            // convert it to data uri scheme and replace the original source
                            img.SetAttribute("src", Image.ConvertImageToDataUri(contentType, bytes));
                        }
                        else
                        {
                            img.Remove();
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                }
            }

            // we update the affected properties
            Content = _element.InnerHtml;
        }

        /// <summary>
        /// Convert the article content from HTML to Text cleaning the results
        /// </summary>
        /// <returns>
        /// A string representing the text
        /// </returns>
        private static string ConvertToPlaintext(IElement doc)
        {
            var sb = new StringBuilder();

            ConvertToText(doc, sb);

            bool previousSpace = false;
            bool previousNewline = false;            

            string text = sb.ToString();
            // fix whitespace
            // replace tabs with one space
            text = RE_EliminateTabs.Replace(text, " ");

            var stringBuilder = new StringBuilder();
          
            for (int i = 0; i < text.Length; i++)
            {
                // carriage return and line feed are not separator characters
                bool isSpace = char.IsSeparator(text[i]);
                bool isNewline = text[i] is '\r' or '\n';
                bool isNextNewline = i < text.Length - 1 ? text[i + 1] is '\r' or '\n' : false;

                // we remove a space before a newline
                if ((isSpace && isNextNewline)                    
                    // we remove a space after a newline
                   || (previousNewline && isSpace)                    
                    // we remove series of spaces
                   || (previousSpace && isSpace))
                    { }
                else
                    stringBuilder.Append(text[i]);

                previousSpace = isSpace;
                previousNewline = isNewline;
            }           

            // we trim all whitespace
            text = stringBuilder.ToString().Trim();

            // replace multiple newlines with max two
            text = RE_NormalizeNewLines.Replace(text, $"{Environment.NewLine}{Environment.NewLine}");

            return text;
        }

        /// <summary>
        /// The function that converts HTML markup to text
        /// </summary>
        private static void ConvertToText(IElement doc, StringBuilder text)
        {
            if (doc.NodeType == NodeType.Element && doc.NodeName is "P" or "BR")
            {
                text.AppendLine();
            }

            if (doc.HasChildNodes)
            {
                foreach (INode el in doc.ChildNodes)
                {
                    // if the element has other elements we look inside of them
                    if (el.NodeType is NodeType.Element or NodeType.EntityReference)
                    {
                        ConvertToText((IElement)el, text);
                    }

                    // if the element has children text nodes we extract the text
                    else if (el.NodeType == NodeType.Text)
                    {
                        text.Append(el.TextContent);
                    }
                }
            }

            if (doc.NodeType is NodeType.Element && doc.NodeName is "P")
                text.AppendLine();
        }

        /// <summary>
        /// Identify the language of the article. The default implementation just returns the second
        /// argument (i.e., what is in the metadata).
        /// </summary>
        /// <returns>
        /// A string representing the language
        /// </returns>
        private static string? IdentifyLanguageUsingMetadata(string text, string? language)
        {
            return language;
        }

        /// <summary>
        /// Create a summary of the article. The default implementation just returns the second
        /// argument (i.e., what is in the metadata).
        /// </summary>
        /// <returns>
        /// A string representing the summary
        /// </returns>
        private static string? CreateSummaryUsingMetadata(string text, string? summary)
        {
            return summary;
        }
    }
}
