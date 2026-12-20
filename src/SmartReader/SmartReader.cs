using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using AngleSharp;
using AngleSharp.Common;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;

namespace SmartReader
{
    /// <summary>The main Reader class</summary>
    /// <remarks>
	/// <para>This code is based on a port of the readability library of Firefox Reader View
    /// available at: https://github.com/mozilla/readability. Which is heavily based on Arc90's readability.js (1.7f.1) script available at: http://code.google.com/p/arc90labs-readability </para>
    /// </remarks>
    public class Reader : IDisposable
    {
        // cookies are disabled in the default handler: the cookie container is process-global
        // state shared by every Reader instance, so cookies set by one page would otherwise be
        // sent to unrelated pages (and unrelated tenants) fetched later
        private static Lazy<HttpMessageHandler> _httpClientHandler = new Lazy<HttpMessageHandler>(() => new HttpClientHandler { UseCookies = false });
        private string? _userAgent = "SmartReader Library";

        static Reader()
        {
            // make encodings like windows-1252 available on .NET Core/.NET 5+,
            // where only Unicode encodings are registered by default
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }

        private enum InputSource
        {
            Uri,
            Text,
            Stream
        }

        private readonly Uri uri;
        // the uri actually returned by the server, which may differ from the
        // requested one after redirects; used to resolve relative links
        private Uri effectiveUri;
        private IHtmlDocument? doc;
        private readonly InputSource inputSource;
        private string? textInput;
        private MemoryStream? streamInput;
        private string articleTitle;
        private string? articleByline;
        private string? articleDir;
        private string? language;
        private string? author;
        private string? charset;

        private readonly struct Attempt
        {
            public Attempt(IElement content, long length)
            {
                Content = content;
                Length = length;
            }

            public IElement Content { get; }

            public long Length { get; }
        }

        private sealed class ElementReferenceComparer : IEqualityComparer<IElement>
        {
            internal static readonly ElementReferenceComparer Instance = new();

            public bool Equals(IElement? x, IElement? y)
            {
                return ReferenceEquals(x, y);
            }

            public int GetHashCode(IElement obj)
            {
                return RuntimeHelpers.GetHashCode(obj);
            }
        }

        private sealed class ReadabilityNodeStates
        {
            private sealed class NodeState
            {
                internal double Score { get; set; }

                internal bool ScoreInitialized { get; set; }

                internal bool IsDataTable { get; set; }

                internal bool? DataTableAncestor { get; set; }
            }

            private readonly Dictionary<IElement, NodeState> states = new(ElementReferenceComparer.Instance);

            internal double GetScore(IElement node)
            {
                return states.TryGetValue(node, out var state) ? state.Score : 0D;
            }

            internal bool HasInitializedScore(IElement node)
            {
                // a node whose accumulated score legitimately reaches zero is still
                // initialized, so zero cannot be used as a proxy for initialization
                return states.TryGetValue(node, out var state) && state.ScoreInitialized;
            }

            internal void SetScore(IElement node, double score)
            {
                var state = GetOrCreateState(node);
                state.Score = score;
                state.ScoreInitialized = true;
            }

            internal void AddToScore(IElement node, double score)
            {
                var state = GetOrCreateState(node);
                state.Score += score;
                state.ScoreInitialized = true;
            }

            internal bool IsDataTable(IElement node)
            {
                return states.TryGetValue(node, out var state) && state.IsDataTable;
            }

            internal void SetDataTable(IElement node, bool isDataTable)
            {
                GetOrCreateState(node).IsDataTable = isDataTable;
            }

            internal bool TryGetDataTableAncestor(IElement node, out bool hasDataTableAncestor)
            {
                if (states.TryGetValue(node, out var state) && state.DataTableAncestor is bool value)
                {
                    hasDataTableAncestor = value;
                    return true;
                }

                hasDataTableAncestor = false;
                return false;
            }

            internal void SetDataTableAncestor(IElement node, bool hasDataTableAncestor)
            {
                GetOrCreateState(node).DataTableAncestor = hasDataTableAncestor;
            }

            private NodeState GetOrCreateState(IElement node)
            {
                if (!states.TryGetValue(node, out var state))
                {
                    state = new NodeState();
                    states.Add(node, state);
                }

                return state;
            }
        }

        private List<Attempt> attempts = new();

        // Start with all flags set        
        private Flags flags = Flags.StripUnlikelys | Flags.WeightClasses | Flags.CleanConditionally;

        /// <summary>Max number of nodes supported by this parser. If the document exceeds this number, parsing aborts with an error article. The limit is enforced both before parsing work starts and again after noscript images are unwrapped, since that step can inject new elements. Set to 0 or a negative value to disable this protection.</summary>
        /// <value>Default: 100,000</value>
        public int MaxElemsToParse { get; set; } = 100_000;

        /// <summary>Maximum number of elements allowed on any root-to-leaf path. Deeper elements are iteratively moved up as siblings. Set to 0 or a negative value to disable this protection.</summary>
        /// <value>Default: 512</value>
        public int MaxTreeDepth { get; set; } = 512;

        /// <summary>Strip invisible characters used for content smuggling or text spoofing (bidi controls, Unicode tag characters, zero-width space, word joiner, U+FEFF) from the text outputs of the article, i.e. <c>TextContent</c> and the metadata properties. The HTML <c>Content</c> is never altered. ZWJ/ZWNJ and soft hyphens are always kept, because they are required by Persian/Indic scripts and emoji.</summary>
        /// <value>Default: true</value>
        public bool StripInvisibleCharacters { get; set; } = true;

        /// <summary>Maximum size of the input that will be parsed, measured in characters for text input and in bytes for stream or URI input. Inputs larger than this abort with an error article before any parsing work. Set to 0 or a negative value to disable this protection.</summary>
        /// <value>Default: 20,000,000</value>
        public long MaxInputChars { get; set; } = 20_000_000;

        /// <summary>Maximum number of images whose size is probed with a network request by <c>GetImagesAsync</c>. Since every probe is a request to a server chosen by the page author, a cap bounds the total network fan-out of processing one article. Set to 0 or a negative value for no limit.</summary>
        /// <value>Default: 0 (no limit)</value>
        public int MaxImagesToProbe { get; set; } = 0;

        /// <summary>Maximum number of bytes downloaded for a single image when converting images to data URIs. Images larger than this are not converted. Set to 0 or a negative value to disable this protection.</summary>
        /// <value>Default: 20,000,000</value>
        public long MaxImageBytes { get; set; } = 20_000_000;

        /// <summary>Maximum number of bytes downloaded for the document itself. Downloads larger than this are aborted and parsing fails with an error article. Bytes are counted after any decompression performed by the handler, since the Content-Length header cannot be trusted. Set to 0 or a negative value to disable this protection.</summary>
        /// <value>Default: 20,000,000</value>
        public long MaxResponseBytes { get; set; } = 20_000_000;

        /// <summary>Maximum time budget for a single network request, including reading the response body. A server that drips the body slowly will now fail with an error instead of hanging the fetch forever. Set to <c>TimeSpan.Zero</c> or a negative value for no timeout.</summary>
        /// <value>Default: 100 seconds, the same as the HttpClient default</value>
        public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(100);

        /// <summary>The number of top candidates to consider when analysing how tight the competition is among candidates</summary>
        /// <value>Default: 5</value>
        public int NTopCandidates { get; set; } = 5;

        /// <summary>
        /// The minimum number of characters an article must have in order to return a result.
        /// You can set language-based values.
        /// </summary>
        /// <value>Default: 500</value>
        public Dictionary<string, int> CharThreshold { get; set; } = new()
        {
            { "Default", 500 },
            { "Chinese", 125 },
            { "Japanese", 175 },
            { "Korean", 300 }
        };

        /// <summary>
        /// The default level of depth a node must have to be used for scoring
        /// Nodes without as many ancestors as this level are not counted
        /// </summary>
        /// <value>Default: 5</value>
        public int AncestorsDepth { get; set; } = 5;

        /// <summary>
        /// The minimum number of characters a paragraph must have in order to be used for scoring.
        /// You can set language-based values.
        /// </summary>
        /// <value>Default: 25</value>
        public Dictionary<string, int> ParagraphThreshold { get; set; } = new()
        {
            { "Default", 25 },
            { "Chinese", 6 },
            { "Japanese", 9 },
            { "Korean", 15 }
        };

        private static readonly IEnumerable<string> s_page = new string[] { "page" };

        private string[] classesToPreserve = { "page" };

        /// <summary>
        /// The classes that must be preserved
        /// </summary>
        /// <value>Default: "page"</value>
        public string[] ClassesToPreserve
        {
            get
            {
                return classesToPreserve;
            }
            set
            {
                classesToPreserve = value;

                classesToPreserve = classesToPreserve.Union(s_page).ToArray();
            }
        }

        /// <summary>
        /// Whether to preserve classes
        /// </summary>
        /// <value>Default: false</value>
        public bool KeepClasses { get; set; } = false;

        /// <summary>Set the Debug option and write the data with logger</summary>
        /// <value>Default: false</value>
        public bool Debug { get; set; } = false;

        /// <summary>Set the amount of information written to the logger</summary>
        /// <value>Default: ReportLevel.Issue</value>
        public ReportLevel Logging { get; set; } = ReportLevel.Issue;

        /// <summary>The action that will log any message</summary>
        /// <value>Default: empty action</value>       
        public Action<string> LoggerDelegate { get; set; } = new Action<string>((msg) => { });

        /// <summary>The library tries to determine if it will find an article before actually trying to do it. This option decides whether to continue if the library heuristics fails. This value is ignored if Debug is set to true</summary>
        /// <value>Default: true</value>
        public bool ContinueIfNotReadable { get; set; } = true;

        /// <summary>Element tags to score by default. These must be alphanumerically sorted.</summary>
        /// <value>Default: false</value>
        public readonly string[] TagsToScore = new[] { "H2", "H3", "H4", "H5", "H6", "P", "PRE", "SECTION", "TD" };

        /// <summary>The library look first at JSON-LD to determine metadata.
        /// This setting gives you the option of disabling it</summary>
        /// <value>Default: false</value>          
        public bool DisableJSONLD { get; set; } = false;

        /// <summary>The minimum node content length used to decide if the document is readerable.
        /// You can set language-based values.</summary>
        /// <value>Default: 140</value>        
        public Dictionary<string, int> MinContentLengthReadearable { get; set; } = new()
        {
            { "Default", 140 },
            { "English", 140 },
            { "Chinese", 35 },
            { "Japanese", 50 },
            { "Korean", 85 }
        };

        /// <summary>The minumum cumulated 'score' used to determine if the document is readerable.</summary>
        /// <value>Default: 20</value>        
        public int MinScoreReaderable { get; set; } = 20;

        /// <summary>The function used to determine if a node is visible. Used in the process of determinting if the document is readerable.</summary>
        /// <value>Default: NodeUtility.IsProbablyVisible</value>        
        public Func<IElement, bool> IsNodeVisible { get; set; } = NodeUtility.IsProbablyVisible;

        /// <summary>
        /// Whether to force the encoding provided in the response header
        /// </summary>
        /// <value>Default: false</value>
        public bool ForceHeaderEncoding { get; set; } = false;

        /// <summary>
        /// A number that is added to the base link density threshold during the shadiness checks. This can be used to penalize nodes with a high link density or vice versa
        /// </summary>
        /// <value>Default: false</value>
        public double LinkDensityModifier { get; set; } = 0.0;

        /// <summary>Some pages have structural issues that harms performance
        /// Such as hundred of thousands of empty paragraph nodes. This flag activates some
        /// heuristics to pre-clean the page before is analyzed by the library</summary>
        /// <value>Default: false</value>          
        public bool PreCleanPage { get; set; } = false;

        // All of the regular expressions in use within readability.
        // Defined up here so we don't instantiate them repeatedly in loops.

        private Regex RE_UnlikelyCandidates   = G_RE_UnlikelyCandidates;
        private Regex RE_OkMaybeItsACandidate = G_RE_OkMaybeItsACandidate;
        private Regex RE_Positive             = G_RE_Positive;
        private Regex RE_Negative             = G_RE_Negative;
        private Regex RE_Extraneous           = G_RE_Extraneous;
        private Regex RE_Byline               = G_RE_Byline;
        private Regex RE_Videos               = G_RE_Videos;
        private Regex RE_ShareElements        = G_RE_ShareElements;        

        // Use global Regex that are pre-compiled and shared across instances (that have not customized anything)
        private static readonly Regex G_RE_UnlikelyCandidates = new Regex(@"-ad-|ai2html|banner|breadcrumbs|combx|comment|community|cover-wrap|disqus|extra|footer|gdpr|header|legends|menu|related|remark|replies|rss|shoutbox|sidebar|skyscraper|social|sponsor|supplemental|ad-break|agegate|pagination|pager|popup|yom-remote|reacties|commentaires|Kommentare|comentarios", RegexOptions.IgnoreCase | RegexOptions.Compiled, NodeUtility.RegexMatchTimeout);
        private static readonly Regex G_RE_OkMaybeItsACandidate = new Regex(@"and|article|body|column|content|main|mathjax|shadow", RegexOptions.IgnoreCase | RegexOptions.Compiled, NodeUtility.RegexMatchTimeout);
        private static readonly Regex G_RE_Positive = new Regex(@"article|body|content|entry|hentry|h-entry|main|page|pagination|post|text|blog|story", RegexOptions.IgnoreCase | RegexOptions.Compiled, NodeUtility.RegexMatchTimeout);
        private static readonly Regex G_RE_Negative = new Regex(@"-ad-|hidden|^hid$| hid$| hid |^hid |banner|combx|comment|com-|contact|footer|gdpr|masthead|media|meta|outbrain|promo|related|scroll|share|shoutbox|sidebar|skyscraper|sponsor|shopping|tags|widget", RegexOptions.IgnoreCase | RegexOptions.Compiled, NodeUtility.RegexMatchTimeout);
        private static readonly Regex G_RE_Extraneous = new Regex(@"print|archive|comment|discuss|e[\-]?mail|share|reply|all|login|sign|single|utility", RegexOptions.IgnoreCase | RegexOptions.Compiled, NodeUtility.RegexMatchTimeout);
        private static readonly Regex G_RE_Byline = new Regex(@"byline|author|dateline|writtenby|p-author", RegexOptions.IgnoreCase | RegexOptions.Compiled, NodeUtility.RegexMatchTimeout);
        private static readonly Regex G_RE_Videos = new Regex(@"\/\/(www\.)?((dailymotion|youtube|youtube-nocookie|player\.vimeo|v\.qq|bilibili|live.bilibili)\.com|(archive|upload\.wikimedia)\.org|player\.twitch\.tv)", RegexOptions.IgnoreCase | RegexOptions.Compiled, NodeUtility.RegexMatchTimeout);
        private static readonly Regex G_RE_ShareElements = new Regex(@"(\b|_)(share|sharedaddy)(\b|_)", RegexOptions.IgnoreCase | RegexOptions.Compiled, NodeUtility.RegexMatchTimeout);
        private static readonly Regex G_RE_B64DataUrl = new Regex(@"^data:\s*([^\s;,]+)\s*;\s*base64\s*,", RegexOptions.IgnoreCase | RegexOptions.Compiled, NodeUtility.RegexMatchTimeout);
        // Commas as used in Latin, Sindhi, Chinese and various other scripts.
        // see: https://en.wikipedia.org/wiki/Comma#Comma_variants
        private static readonly Regex G_RE_Commas = new Regex(@"\u002C|\u060C|\uFE50|\uFE10|\uFE11|\u2E41|\u2E34|\u2E32|\uFF0C", RegexOptions.IgnoreCase | RegexOptions.Compiled, NodeUtility.RegexMatchTimeout);

        // used to see if a node's content matches words commonly used for ad blocks or loading indicators
        private static readonly Regex G_AdWords = new Regex(@"^(ad(vertising|vertisement)?|pub(licité)?|werb(ung)?|广告|Реклама|Anuncio|pubblicità)$", RegexOptions.IgnoreCase | RegexOptions.Compiled, NodeUtility.RegexMatchTimeout);
        private static readonly Regex G_LoadingWords = new Regex(@"^((loading|正在加载|Загрузка|chargement|cargando|caricamento)(…|\.\.\.)?)$", RegexOptions.IgnoreCase | RegexOptions.Compiled, NodeUtility.RegexMatchTimeout);

        private static readonly Regex RE_Whitespace = new Regex(@"^\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled, NodeUtility.RegexMatchTimeout);

        // used to check that a paragraph ends with a sentence (i.e. a dot)
        private static readonly Regex G_RE_EndsWithDot = new Regex(@"\.( |$)", RegexOptions.IgnoreCase | RegexOptions.Compiled, NodeUtility.RegexMatchTimeout);

        private static readonly Regex RE_Mustache = new Regex(@"{{.*?}}", RegexOptions.IgnoreCase | RegexOptions.Compiled, NodeUtility.RegexMatchTimeout);

        private readonly string[] alterToDivExceptions = { "ARTICLE", "DIV", "P", "SECTION", "OL", "UL" };

        private static readonly string[] unlikelyRoles = { "menu", "menubar", "complementary", "navigation", "alert", "alertdialog", "dialog" };

        private readonly List<Action<IElement>> CustomOperationsStart = new();

        private readonly List<Action<IElement>> CustomOperationsEnd = new();

        private static readonly string[] s_p_pre_article = { "p", "pre", "article" };
        private static readonly string[] s_img_picture_figure = { "img", "picture", "figure" };
        private static readonly string[] s_ul_ol = { "ul", "ol" };
        private static readonly string[] s_li_ul_ol = { "li", "ul", "ol" };
        private static readonly string[] s_listShellContentTags = { "img", "picture", "video", "audio", "svg", "table", "canvas", "math", "iframe", "object", "embed" };
        private static readonly string[] s_h1_h2 = { "h1", "h2" };
        private static readonly string[] s_h1_h2_h3_h4_h5_h6 = { "h1", "h2", "h3", "h4", "h5", "h6" };
        private static readonly string[] s_IMG_PICTURE = { "IMG", "PICTURE" };
        
        // internal flag for standard dispose implementation
        private bool disposedValue;

        /// <summary>
        /// Reads content from the given URI.
        /// </summary>
        /// <param name="uri">A string representing the URI from which to extract the content.</param>
        /// <returns>
        /// An initialized SmartReader object
        /// </returns>        
        public Reader(string uri)
        {
            this.uri = new Uri(uri);
            effectiveUri = this.uri;

            articleTitle = "";
        }

        private IBrowsingContext CreateBrowsingContext()
        {
            // when the encoding is forced, the stream was already transcoded to UTF-8
            // (see ApplyForcedEncoding), so no suggestion is needed
            if (string.IsNullOrEmpty(charset) || ForceHeaderEncoding)
                return BrowsingContext.New(Configuration.Default);

            return BrowsingContext.New(Configuration.Default.With(new HeaderEncodingProvider(charset!)));
        }

        private static string RemoveEmptyParagraphs(string html)
        {
            if (html is null)
                throw new ArgumentNullException(nameof(html));

            // Matches <p ...> with only spaces or &nbsp; inside
            StringBuilder? cleaned = null;
            var copyPosition = 0;
            var position = 0;

            while (position < html.Length)
            {
                var start = html.IndexOf("<p", position, StringComparison.OrdinalIgnoreCase);
                if (start < 0)
                    break;

                var cursor = start + 2;
                while (cursor < html.Length && html[cursor] != '>')
                    cursor++;

                if (cursor == html.Length)
                    break;

                cursor++;

                while (cursor < html.Length)
                {
                    if (char.IsWhiteSpace(html[cursor]))
                    {
                        cursor++;
                    }
                    else if (cursor + 6 <= html.Length
                        && string.Compare(html, cursor, "&nbsp;", 0, 6, StringComparison.OrdinalIgnoreCase) == 0)
                    {
                        cursor += 6;
                    }
                    else
                    {
                        break;
                    }
                }

                if (cursor + 4 <= html.Length
                    && string.Compare(html, cursor, "</p>", 0, 4, StringComparison.OrdinalIgnoreCase) == 0)
                {
                    cleaned ??= new StringBuilder(html.Length);
                    cleaned.Append(html, copyPosition, start - copyPosition);
                    copyPosition = cursor + 4;
                    position = copyPosition;
                }
                else
                {
                    position = Math.Max(cursor, start + 2);
                }
            }

            if (cleaned is null)
                return html;

            cleaned.Append(html, copyPosition, html.Length - copyPosition);
            return cleaned.ToString();
        }

        private IHtmlDocument ParseDocument(string text)
        {
            var context = CreateBrowsingContext();
            var parser = new HtmlParser(new HtmlParserOptions { IsScripting = true }, context);

            if (PreCleanPage)
            {
                return parser.ParseDocument(RemoveEmptyParagraphs(text));
            }
            else
            {
                return parser.ParseDocument(text);
            }
        }

        private IHtmlDocument ParseDocument(Stream source)
        {
            var context = CreateBrowsingContext();
            var parser = new HtmlParser(new HtmlParserOptions { IsScripting = true }, context);

            if (PreCleanPage)
            {
                using var reader = new StreamReader(source, context.GetDefaultEncoding());
                string htmlContent = reader.ReadToEnd();

                string cleanedHtml = RemoveEmptyParagraphs(htmlContent);

                using var cleanedStream = new MemoryStream(context.GetDefaultEncoding().GetBytes(cleanedHtml));

                return parser.ParseDocument(cleanedStream);
            }
            else
            {
                return parser.ParseDocument(source);
            }         
        }

        private Task<IHtmlDocument> ParseDocumentAsync(Stream source, CancellationToken token)
        {
            var context = CreateBrowsingContext();
            var parser = new HtmlParser(new HtmlParserOptions { IsScripting = true }, context);

            if (PreCleanPage)
            {
                using var reader = new StreamReader(source, context.GetDefaultEncoding());
                string htmlContent = reader.ReadToEnd();

                string cleanedHtml = RemoveEmptyParagraphs(htmlContent);

                using var cleanedStream = new MemoryStream(context.GetDefaultEncoding().GetBytes(cleanedHtml));

                return parser.ParseDocumentAsync(cleanedStream, token);
            }
            else
            {
                return parser.ParseDocumentAsync(source, token);
            }
        }

        /// <summary>
        /// Reads content from the given text. It needs the uri to make some checks.
        /// </summary>
        /// <param name="uri">A string representing the original URI of the article.</param>
        /// <param name="text">A string from which to extract the article.</param>
        /// <returns>
        /// An initialized SmartReader object
        /// </returns>        
        public Reader(string uri, string text)
        {
            this.uri = new Uri(uri);
            effectiveUri = this.uri;
            inputSource = InputSource.Text;
            textInput = text;

            articleTitle = "";
        }

        /// <summary>
        /// Reads content from the given stream. It needs the uri to make some checks.
        /// </summary>
        /// <param name="uri">A string representing the original URI of the article.</param>
        /// <param name="source">A stream from which to extract the article.</param>
        /// <returns>
        /// An initialized SmartReader object
        /// </returns>        
        public Reader(string uri, Stream source)
        {
            this.uri = new Uri(uri);
            effectiveUri = this.uri;
            inputSource = InputSource.Stream;

            streamInput = new MemoryStream();
            source.CopyTo(streamInput);
            streamInput.Position = 0;

            articleTitle = "";
        }

        /// <summary>
        /// Inizialize Reader with provided IHtmlDocument. It needs the uri to make some checks.
        /// </summary>
        /// <param name="uri">A string representing the original URI of the article.</param>
        /// <param name="html">An existing IHtmlDocument created with AngleSharp.</param>
        /// <returns>
        /// An initialized SmartReader object
        /// </returns>        
        public Reader(string uri, IHtmlDocument html)
        {
            this.uri = new Uri(uri);
            effectiveUri = this.uri;

            doc = html;

            articleTitle = "";
        }

        /// <summary>
        /// Add a custom operation to be performed before the article is parsed
        /// </summary>
        /// <param name="operation">The operation that will receive the HTML content before any operation</param>
        public Reader AddCustomOperationStart(Action<IElement> operation)
        {
            CustomOperationsStart.Add(operation);
            return this;
        }

        /// <summary>
        /// Remove a custom operation to be performed before the article is parsed
        /// </summary>
        /// <param name="operation">The operation to remove</param>
        public Reader RemoveCustomOperationStart(Action<IElement> operation)
        {
            CustomOperationsStart.Remove(operation);
            return this;
        }

        /// <summary>
        /// Remove all custom operation to be performed before the article is parsed
        /// </summary>
        public Reader RemoveAllCustomOperationsStart()
        {
            CustomOperationsStart.Clear();
            return this;
        }

        /// <summary>
        /// Add a custom operation to be performed after the article is parsed
        /// </summary>
        /// <param name="operation">The operation that will receive the final article</param>
        public Reader AddCustomOperationEnd(Action<IElement> operation)
        {
            CustomOperationsEnd.Add(operation);
            return this;
        }

        /// <summary>
        /// Remove a custom operation to be performed after the article is parsed
        /// </summary>    
        /// <param name="operation">The operation to remove</param>
        public Reader RemoveCustomOperationEnd(Action<IElement> operation)
        {
            CustomOperationsEnd.Remove(operation);
            return this;
        }

        /// <summary>
        /// Remove all custom operation to be performed after the article is parsed
        /// </summary>    
        public Reader RemoveAllCustomOperationsEnd()
        {
            CustomOperationsEnd.Clear();
            return this;
        }

        /// <summary>
        /// Remove all custom operations
        /// </summary>    
        public Reader RemoveAllCustomOperations()
        {
            CustomOperationsStart.Clear();
            CustomOperationsEnd.Clear();
            return this;
        }

        /// <summary>
        /// Read and parse the article asynchronously from the given URI.
        /// </summary>
        /// <returns>
        /// An async Task Article object with all the data extracted
        /// </returns>    
        public async Task<Article> GetArticleAsync()
        {
            return await GetArticleAsync(CancellationToken.None);
        }

        /// <summary>
        /// Read and parse the article asynchronously from the given URI.
        /// </summary>
        /// <returns>
        /// An async Task Article object with all the data extracted
        /// </returns>    
        public async Task<Article> GetArticleAsync(CancellationToken token)
        {
            try
            {
                await EnsureDocumentAsync(token).ConfigureAwait(false);

                return Parse(token);
            }
            catch(Exception ex)
            {
                return new Article(uri, articleTitle, ex);
            }

        }

        /// <summary>
        /// Read and parse the article from the given URI.
        /// </summary>
        /// <remarks>
        /// The synchronous version blocks on the asynchronous HTTP request; prefer
        /// <see cref="GetArticleAsync()"/> in contexts with a synchronization context
        /// (e.g. classic ASP.NET or UI applications) to avoid deadlocks.
        /// </remarks>
        /// <returns>
        /// An Article object with all the data extracted
        /// </returns>
        public Article GetArticle()
        {
            try
            {
                EnsureDocument();

                return Parse(CancellationToken.None);
            }
            catch(Exception ex)
            {
                return new Article(uri, articleTitle, ex);
            }
        }

        /// <summary>
        /// Transcodes the buffered page content to UTF-8 when the user asked to
        /// force the charset declared in the HTTP response header.
        /// This is necessary because AngleSharp considers the encoding set in the
        /// <see cref="IBrowsingContext"/> just as a suggestion and may ignore it.
        /// </summary>
        private Stream ApplyForcedEncoding(MemoryStream stream)
        {
            if (string.IsNullOrEmpty(charset) || !ForceHeaderEncoding)
                return stream;

            var sourceEncoding = HeaderEncodingProvider.GetEncodingOrUtf8(charset!);
            var utf8 = Encoding.Convert(sourceEncoding, Encoding.UTF8, stream.ToArray());
            stream.Dispose();
            return new MemoryStream(utf8);
        }

        private void EnforceMaxInputChars(long inputLength)
        {
            if (MaxInputChars > 0 && inputLength > MaxInputChars)
            {
                throw new Exception("Aborting parsing document; input length " + inputLength + " exceeds MaxInputChars " + MaxInputChars);
            }
        }

        private async Task EnsureDocumentAsync(CancellationToken token)
        {
            if (doc is not null)
                return;

            if (inputSource == InputSource.Text)
            {
                var input = textInput;
                if (input is not null)
                    EnforceMaxInputChars(input.Length);
                doc = ParseDocument(input!);
                textInput = null;
                return;
            }

            if (inputSource == InputSource.Stream)
            {
                var input = streamInput!;
                EnforceMaxInputChars(input.Length);
                input.Position = 0;
                doc = await ParseDocumentAsync(input, token);
                input.Dispose();
                streamInput = null;
                return;
            }

            var (stream, finalUri) = await GetStreamAsync(uri, token).ConfigureAwait(false);
            if (!uri.Equals(finalUri))
                effectiveUri = finalUri;

            EnforceMaxInputChars(stream.Length);
            doc = await ParseDocumentAsync(ApplyForcedEncoding(stream), token);
        }

        private void EnsureDocument()
        {
            if (doc is not null)
                return;

            if (inputSource == InputSource.Text)
            {
                var input = textInput;
                if (input is not null)
                    EnforceMaxInputChars(input.Length);
                doc = ParseDocument(input!);
                textInput = null;
                return;
            }

            if (inputSource == InputSource.Stream)
            {
                var input = streamInput!;
                EnforceMaxInputChars(input.Length);
                input.Position = 0;
                doc = ParseDocument(input);
                input.Dispose();
                streamInput = null;
                return;
            }

            var (stream, finalUri) = GetStreamAsync(uri, CancellationToken.None).GetAwaiter().GetResult();
            if (!uri.Equals(finalUri))
                effectiveUri = finalUri;

            EnforceMaxInputChars(stream.Length);
            doc = ParseDocument(ApplyForcedEncoding(stream));
        }

        /// <summary>
        /// Read and parse asynchronously the article from the given URI.
        /// </summary>
        /// <param name="uri">A string representing the original URI to extract the content from.</param>
        /// <param name="userAgent">A string representing a custom user agent.</param>
        /// <param name="token">a token to govern the cancellation of the request.</param>
        /// <returns>
        /// An async Task Article object with all the data extracted
        /// </returns>    
        public static async Task<Article> ParseArticleAsync(string uri, 
            string? userAgent, CancellationToken token)
        {
            return await new Reader(uri).SetCustomUserAgent(userAgent).GetArticleAsync(token);
        }

        /// <summary>
        /// Read and parse asynchronously the article from the given URI.
        /// </summary>
        /// <param name="uri">A string representing the original URI to extract the content from.</param>
        /// <param name="userAgent">A string representing a custom user agent.</param>
        /// <returns>
        /// An async Task Article object with all the data extracted
        /// </returns>    
        public static async Task<Article> ParseArticleAsync(string uri,
            string? userAgent = null)
        {
            return await ParseArticleAsync(uri, userAgent, CancellationToken.None);
        }

        /// <summary>
        /// Read and parse the article from the given URI.
        /// </summary>
        /// <param name="uri">A string representing the original URI to extract the content from.</param>
        /// <param name="userAgent">A string representing a custom user agent.</param>
        /// <returns>
        /// An Article object with all the data extracted
        /// </returns>    

        public static Article ParseArticle(string uri, string? userAgent = null)
        {
            try
            {
                var smartReader = new Reader(uri).SetCustomUserAgent(userAgent);

                smartReader.EnsureDocument();

                return smartReader.Parse(CancellationToken.None);
            }
            catch(Exception ex)
            {
                return new Article(new Uri(uri), "", ex);
            }
        }

        /// <summary>
        /// Read and parse the article from the given text. It needs the uri to make some checks.
        /// </summary>
        /// <param name="uri">A string representing the original URI of the article.</param>
        /// <param name="text">A string from which to extract the article.</param>
        /// <param name="userAgent">A string representing a custom user agent.</param>
        /// <returns>
        /// An article object with all the data extracted
        /// </returns>    
        public static Article ParseArticle(string uri, string text, string? userAgent = null)
        {
            try
            {
                var smartReader = new Reader(uri, text).SetCustomUserAgent(userAgent);

                smartReader.EnsureDocument();

                return smartReader.Parse(CancellationToken.None);
            }
            catch (Exception ex)
            {
                return new Article(new Uri(uri), "", ex);
            }
        }

        /// <summary>
        /// Read and parse the article from the given stream. It needs the uri to make some checks.
        /// </summary>
        /// <param name="uri">A string representing the original URI of the article.</param>
        /// <param name="source">A stream from which to extract the article.</param>
        /// <returns>
        /// An article object with all the data extracted
        /// </returns>    
        public static Article ParseArticle(string uri, Stream source)
        {
            try
            {
                var smartReader = new Reader(uri, source);

                smartReader.EnsureDocument();

                return smartReader.Parse(CancellationToken.None);
            }
            catch (Exception ex)
            {
                return new Article(new Uri(uri), "", ex);
            }
        }


        /// <summary>
        /// Run any post-process modifications to article content as necessary.
        /// </summary>
        /// <param name="articleContent">A string representing the original URI of the article.</param>
        /// <returns>
        /// void
        /// </returns>  
        private void PostProcessContent(IElement articleContent)
        {
            // Readability cannot open relative uris so we convert them to absolute uris.
            Readability.FixRelativeUris(articleContent, this.effectiveUri, this.doc!);

            Readability.SimplifyNestedElements(articleContent);

            // Remove classes
            if (!KeepClasses)
                Readability.CleanClasses(articleContent, this.ClassesToPreserve);

            // Remove the attribute names formerly used for internal state. Any instances
            // remaining at this point necessarily came from the input document.
            CleanReaderAttributes(articleContent, "datatable");
            CleanReaderAttributes(articleContent, "readability-score");
        }

        /// <summary>
        /// <para>Prepare the HTML document for readability to scrape it.</para>
        /// <para>This includes things like stripping javascript, CSS, and handling terrible markup.</para>
        /// </summary>     
        /// <returns>
        /// void
        /// </returns> 
        private void PrepDocument()
        {
            // Remove all style tags in head
            NodeUtility.RemoveNodes(doc!.GetElementsByTagName("style"), null);

            if (doc.Body != null)
            {
                ReplaceBrs(doc.Body);
            }

            NodeUtility.ReplaceNodeTags(doc.GetElementsByTagName("font"), "SPAN");

            RemoveMediaWikiEditLinks(doc);
        }

        private static readonly string[] headingTagNames = { "h1", "h2", "h3", "h4", "h5", "h6" };

        /// <summary>
        /// MediaWiki (e.g. Wikipedia) puts "[edit]" links next to section headings,
        /// either inside the heading (older markup) or as a sibling in the heading
        /// wrapper (current markup). The link makes the wrapper look link-heavy, so
        /// it can be removed together with the heading. Only headings are visited
        /// here, so pages without them pay almost nothing.
        /// </summary>
        private static void RemoveMediaWikiEditLinks(IHtmlDocument doc)
        {
            static bool IsEditSection(IElement node) =>
                (" " + node.ClassName + " ").Contains(" mw-editsection ");

            static void RemoveEditSections(IElement container)
            {
                foreach (var child in container.Children.ToArray())
                {
                    if (IsEditSection(child))
                        container.RemoveChild(child);
                }
            }

            var headings = NodeUtility.GetAllNodesWithTag(doc.DocumentElement, headingTagNames);
            foreach (var heading in headings)
            {
                RemoveEditSections(heading);
                if (heading.ParentElement is not null)
                    RemoveEditSections(heading.ParentElement);
            }
        }

        /// <summary>
        /// <para>Replaces 2 or more successive &lt;br&gt; elements with a single &lt;p&gt;.</para>                
        /// <para>Whitespace between &lt;br&gt; elements are ignored. For example:</para>
        /// <para>&lt;div&gt;foo&lt;br&gt;bar&lt;br&gt; &lt;br&gt;&lt;br&gt;abc&lt;/div></para>
        /// <para>will become:</para>
        /// <para>&lt;div&gt;foo&lt;br&gt;bar&lt;p&gt;abc&lt;/p&gt;&lt;/div&gt;</para>
        /// </summary>
        private void ReplaceBrs(IElement elem)
        {
            NodeUtility.ForEachElement(elem.GetElementsByTagName("br"), br =>
            {
                // the iteration snapshot may hold <br>s that a previous chain
                // replacement already detached; those need no processing
                if (br.Parent is null)
                    return;

                var next = br.NextSibling;

                // Whether 2 or more <br> elements have been found and replaced with a
                // <p> block.
                var replaced = false;

                // If we find a <br> chain, remove the <br>s until we hit another element
                // or non-whitespace. This leaves behind the first <br> in the chain
                // (which will be replaced with a <p> later).
                while ((next = NodeUtility.NextElement(next, RE_Whitespace)) is { NodeName: "BR" })
                {
                    replaced = true;
                    var brSibling = next.NextSibling;
                    next.Parent!.RemoveChild(next);
                    next = brSibling;
                }

                // If we removed a <br> chain, replace the remaining <br> with a <p>. Add
                // all sibling nodes as children of the <p> until we hit another <br>
                // chain.
                if (replaced)
                {
                    var p = doc!.CreateElement("p");
                    br.Parent!.ReplaceChild(p, br);

                    next = p.NextSibling;
                    while (next != null)
                    {
                        // If we've hit another <br><br>, we're done adding children to this <p>.
                        if ((next as IElement)?.TagName is "BR")
                        {
                            var nextElem = NodeUtility.NextElement(next.NextSibling, RE_Whitespace);
                            if (nextElem is { TagName: "BR" })
                                break;
                        }

                        if (!NodeUtility.IsPhrasingContent(next))
                            break;

                        // Otherwise, make this node a child of the new <p>.
                        var sibling = next.NextSibling;
                        p.AppendChild(next);
                        next = sibling;
                    }

                    while (p.LastChild != null && NodeUtility.IsWhitespace(p.LastChild))
                        p.RemoveChild(p.LastChild);

                    if (p.Parent!.NodeName is "P")
                        NodeUtility.SetNodeTag(p.ParentElement!, "DIV");

                }
            });
        }

        /// <summary>
        /// Remove attributes Reader added to store values.
        /// </summary>
        private void CleanReaderAttributes(IElement? node, string attribute)
        {
            if (!string.IsNullOrEmpty(node?.GetAttribute(attribute)))
            {
                node?.RemoveAttribute(attribute);
            }

            for (node = node?.FirstElementChild; node != null; node = node?.NextElementSibling)
            {
                CleanReaderAttributes(node, attribute);
            }
        }

        /// <summary>
        /// Prepare the article node for display. Clean out any inline styles,
        /// iframes, forms, strip extraneous &lt;p&gt; tags, etc.
        /// </summary>
        private void PrepArticle(IElement articleContent, CancellationToken token, ReadabilityNodeStates nodeStates)
        {
            NodeUtility.CleanStyles(articleContent, token);

            // Strip comment nodes from the output, as upstream does; among other
            // things this removes IE conditional comments inside picture elements
            NodeUtility.RemoveComments(articleContent);

            // Check for data tables before we continue, to avoid removing items in
            // those tables, which will often be isolated even though they're
            // visually linked to other content-ful elements (text, images, etc.).
            MarkDataTables(articleContent, token, nodeStates);

            FixLazyImages(articleContent, token);

            CleanConditionally(articleContent, "form", token, nodeStates);
            CleanConditionally(articleContent, "fieldset", token, nodeStates);
            Clean(articleContent, "object", token);
            Clean(articleContent, "embed", token);
            Clean(articleContent, "footer", token);
            Clean(articleContent, "link", token);
            Clean(articleContent, "aside", token);

            // Clean out elements with little content that have "share" in their id/class combinations from final top candidates,
            // which means we don't remove the top candidates even they have "share".

            var shareElementThreshold = GetCharThresholdBasedOnLanguage();

            NodeUtility.ForEachElement(articleContent.Children, (topCandidate) =>
            {
                NodeUtility.CleanMatchedNodes(topCandidate, (node, matchString) =>
                {
                    return RE_ShareElements.IsMatch(matchString) && node.TextContent.Length < shareElementThreshold;
                }, token);
            }, token);

            Clean(articleContent, "iframe", token);
            Clean(articleContent, "input", token);
            Clean(articleContent, "textarea", token);
            Clean(articleContent, "select", token);
            Clean(articleContent, "button", token);
            CleanHeaders(articleContent, token);

            // Do these last as the previous stuff may have removed junk
            // that will affect these
            CleanConditionally(articleContent, "table", token, nodeStates);
            CleanConditionally(articleContent, "ul", token, nodeStates);
            CleanConditionally(articleContent, "div", token, nodeStates);

            ReplaceOrphanedTableParts(articleContent);

            // replace H1 with H2 as H1 should be only title that is displayed separately
            NodeUtility.ReplaceNodeTags(articleContent.GetElementsByTagName("h1"), "h2", token);

            // Remove extra paragraphs
            NodeUtility.RemoveNodes(articleContent.GetElementsByTagName("p"), static paragraph =>
            {
                // At this point, nasty iframes have been removed, only remain embedded video ones.
                var contentElementCount = NodeUtility.GetAllNodesWithTag(paragraph, new string[] {
                        "img", "video", "embed", "object", "iframe"
                    }).Length;
                
                return contentElementCount == 0 && string.IsNullOrEmpty(NodeUtility.GetInnerText(paragraph, false));
            }, token);

            NodeUtility.ForEachElement(articleContent.GetElementsByTagName("br"), static br =>
            {
                var next = NodeUtility.NextElement(br.NextSibling, RE_Whitespace);
                if (next is { TagName: "P" })
                    br.Parent!.RemoveChild(br);
            }, token);

            // Remove single-cell tables
            NodeUtility.ForEachElement(articleContent.GetElementsByTagName("table"), static tableEl =>
            {
                var tbody = NodeUtility.HasSingleTagInsideElement(tableEl, "TBODY") ? tableEl.FirstElementChild! : tableEl;
                if (NodeUtility.HasSingleTagInsideElement(tbody, "TR"))
                {
                    var row = tbody.FirstElementChild!;
                    if (NodeUtility.HasSingleTagInsideElement(row, "TD"))
                    {
                        var cell = row.FirstElementChild!;
                        cell = NodeUtility.SetNodeTag(cell, cell.ChildNodes.All(NodeUtility.IsPhrasingContent) ? "P" : "DIV");
                        tableEl.Parent!.ReplaceChild(cell, tableEl);
                    }
                }
            }, token);

            // Remove list items left without any content by the cleaning passes:
            // the shell still renders as a meaningless bullet although nothing is
            // left in it. Lists left without any item with content go as well.
            // Items containing media or other content-bearing elements are kept
            // even when they have no text. Content inside data tables is exempt,
            // as for the other cleaning passes, so that tabular structure is
            // preserved as picked.
            NodeUtility.RemoveNodes(NodeUtility.GetAllNodesWithTag(articleContent, s_li_ul_ol), node =>
            {
                return node.TextContent.AsSpan().Trim().Length == 0
                    && NodeUtility.GetAllNodesWithTag(node, s_listShellContentTags).Length == 0
                    && !HasDataTableAncestor(node, nodeStates);
            }, token);
        }

        /// <summary>
        /// Initialize a node with the readability object. Also checks the
        /// className/id for special names to add to its score.
        /// </summary>
        private void InitializeNode(IElement node, ReadabilityNodeStates nodeStates)
        {
            nodeStates.SetScore(node, 0);

            switch (node.TagName)
            {
                case "DIV":
                    nodeStates.AddToScore(node, 5);
                    break;

                case "PRE":
                case "TD":
                case "BLOCKQUOTE":
                    nodeStates.AddToScore(node, 3);
                    break;

                case "ADDRESS":
                case "OL":
                case "UL":
                case "DL":
                case "DD":
                case "DT":
                case "LI":
                case "FORM":
                    nodeStates.AddToScore(node, -3);
                    break;

                case "H1":
                case "H2":
                case "H3":
                case "H4":
                case "H5":
                case "H6":
                case "TH":
                    nodeStates.AddToScore(node, -5);
                    break;
            }

            nodeStates.AddToScore(node, GetClassWeight(node));
        }

        /// <summary>
        /// <para>Check and assign whether an element node contains a valid byline.</para>
        /// </summary>
        /// <param name="node">the node to check</param>
        /// <param name="matchString">a string representing the node to match for a byline</param>
        /// <returns>Whether the input string is a byline</returns>  
        private bool CheckByline(IElement node, string matchString)
        {
            if (!string.IsNullOrEmpty(articleByline))
            {
                return false;
            }

            string? rel = null;
            string? itemprop = null;
            string nodeText = node.TextContent.Trim();
            int bylineLength = nodeText.Length;

            if (node is IElement && node.GetAttribute("rel") is { Length: > 0 } relValue)
            {
                rel = relValue;                
            }

            if (node is IElement && node.GetAttribute("itemprop") is { Length: > 0 } itemValue)
            {
                itemprop = itemValue;                
            }

            if ((rel is "author" || (itemprop is { Length: > 0 } && itemprop.Contains("author")) || RE_Byline.IsMatch(matchString)) && (bylineLength is > 0 and < 100))
            {
                if (rel is "author")
                {
                    author = nodeText;
                }
                else
                {
                    if (node.QuerySelector("[rel=\"author\"]") is IElement tempAuthor)
                    {
                        author = tempAuthor.TextContent.Trim();
                    }
                }                

                // Find child node matching [itemprop="name"] and use that if it exists for a more accurate author name byline
                var endOfSearchMarkerNode = NodeUtility.GetNextNode(node, true);
                var next = NodeUtility.GetNextNode(node);
                IElement? itemPropNameNode = null;
                while (next != null && next != endOfSearchMarkerNode)
                {
                    itemprop = next.GetAttribute("itemprop");
                    if (itemprop != null && itemprop.Contains("name"))
                    {
                        itemPropNameNode = next;
                        break;
                    }
                    else
                    {
                        next = NodeUtility.GetNextNode(next);
                    }
                }

                if (itemPropNameNode != null && itemPropNameNode.TextContent.Trim().Length > 0)
                    articleByline = itemPropNameNode.TextContent.Trim();
                else if (nodeText.Length > 0)
                    articleByline = nodeText;
                
                if (articleByline != null)
                {
                    // we remove residual mustache (or similar templating) references
                    articleByline = RE_Mustache.Replace(articleByline.StartsWith("by", StringComparison.Ordinal) ? articleByline.Substring(2) : articleByline, "").Trim();
                }

                return true;
            }

            return false;
        }


        /// <summary>
        /// grabArticle - Using a variety of metrics (content score, classname, element types), find the content that is
        /// most likely to be the stuff a user wants to read.Then return it wrapped up in a div.
        /// </summary>        
        /// <param name="token">a token to govern the cancellation of the request</param>
        /// <param name="page">a document to run upon. Needs to be a full document, complete with body.</param>
        private IElement? GrabArticle(CancellationToken token, IElement? page = null)
        {                        
            if (Debug || Logging == ReportLevel.Info)
                LoggerDelegate("**** grabArticle ****");

            var doc = this.doc;
            var isPaging = (page != null);
            page ??= this.doc!.Body;

            // We can't grab an article if we don't have a page!
            if (page is null)
            {
                if (Debug || Logging == ReportLevel.Info)
                    LoggerDelegate("No body found in document. Abort.");
                return null;
            }
            else
            {
                if (Debug || Logging == ReportLevel.Info)
                {
                    LoggerDelegate($"Original Body:");
                    LoggerDelegate(page.OuterHtml);
                }
            }

            // Cancel operation, if so requested
            token.ThrowIfCancellationRequested();

            // serialize the page so retry passes can restore it. This is done inline:
            // AngleSharp serialization is iterative and fast once the depth and element
            // limits are enforced (tens of milliseconds even for 50k nodes), and it
            // cannot be cancelled mid-flight anyway — running it on a background thread
            // only orphaned the same CPU work and read the DOM without synchronization
            // whenever the wait was cancelled
            var pageCacheHtml = page.InnerHtml;

            int paragraphThreshold = GetParagraphThresholdBasedOnLanguage();
            int charThreshold = GetCharThresholdBasedOnLanguage();

            while (true)
            {
                // Cancel operation, if so requested
                token.ThrowIfCancellationRequested();

                if (Debug || Logging == ReportLevel.Info)
                    LoggerDelegate("Starting grabArticle loop");

                var stripUnlikelyCandidates = FlagIsActive(Flags.StripUnlikelys);
                var nodeStates = new ReadabilityNodeStates();

                // First, node prepping. Trash nodes that look cruddy (like ones with the
                // class name "comment", etc), and turn divs into P tags where they have been
                // used inappropriately (as in, where they contain no other block level elements.)
                var elementsToScore = new List<IElement>();
                var node = this.doc!.DocumentElement;

                var shouldRemoveTitleHeader = true;

                while (node != null)
                {
                    token.ThrowIfCancellationRequested();

                    var matchString = node.ClassName + " " + node.Id;

                    if (!NodeUtility.IsProbablyVisible(node))
                    {
                        if (Debug || Logging == ReportLevel.Info)
                            LoggerDelegate("Removing hidden node - " + matchString);
                        node = NodeUtility.RemoveAndGetNext(node);
                        continue;
                    }

                    // User is not able to see elements applied with both "aria-modal = true" and "role = dialog"
                    if (node.GetAttribute("aria-modal") is "true" && node.GetAttribute("role") is "dialog")
                    {
                        node = NodeUtility.RemoveAndGetNext(node);
                        continue;
                    }

                    // Check to see if this node is a byline, and remove it if it is.
                    if (string.IsNullOrEmpty(articleByline) && CheckByline(node, matchString))
                    {                        
                        node = NodeUtility.RemoveAndGetNext(node);
                        continue;
                    }

                    if (shouldRemoveTitleHeader && HeaderDuplicatesTitle(node))
                    {
                        if (Debug || Logging == ReportLevel.Info)
                            LoggerDelegate($"Removing header: {node.TextContent.Trim()} {articleTitle.Trim()}");

                        shouldRemoveTitleHeader = false;
                        node = NodeUtility.RemoveAndGetNext(node);
                        continue;
                    }

                    // Remove unlikely candidates
                    if (stripUnlikelyCandidates)
                    {
                        if (RE_UnlikelyCandidates.IsMatch(matchString) &&
                            !RE_OkMaybeItsACandidate.IsMatch(matchString) &&
                            !HasAncestorTag(node, "table") &&
                            !HasAncestorTag(node, "code") &&
                            node.TagName is not "BODY" &&
                            node.TagName is not "A" &&
                            node.TagName is not "TABLE")
                        {
                            if (Debug || Logging == ReportLevel.Info)
                                LoggerDelegate("Removing unlikely candidate - " + matchString);
                            node = NodeUtility.RemoveAndGetNext(node);
                            continue;
                        }

                        // Remove nodes with unlikely roles; upstream nests this inside
                        // the strip flag, so that disabling StripUnlikelys on retry
                        // can restore role-bearing content
                        if (unlikelyRoles.Contains(node.GetAttribute("role")))
                        {
                            if (Debug || Logging == ReportLevel.Info)
                                LoggerDelegate($"Removing content with role {node.GetAttribute("role")} -  {matchString}");
                            node = NodeUtility.RemoveAndGetNext(node);
                            continue;
                        }
                    }

                    // Remove DIV, SECTION, and HEADER nodes without any content(e.g. text, image, video, or iframe).
                    if ((node.TagName is "DIV" or "SECTION" or "HEADER"
                        or "H1" or "H2" or "H3" or "H4" or "H5" or "H6") &&
                        NodeUtility.IsElementWithoutContent(node))
                    {
                        node = NodeUtility.RemoveAndGetNext(node);
                        continue;
                    }

                    if (TagsToScore.Contains(node.TagName))
                    {
                        elementsToScore.Add(node);
                    }
                    
                    // Remove empty P nodes            
                    if(node.TagName is "P")
                    {
                        if (node.ChildNodes.Length == 0)
                        {
                            node = NodeUtility.RemoveAndGetNext(node);
                            continue;
                        }

                        if (node.ChildNodes.Length == 1)
                        {
                            var child = node.ChildNodes.First();

                            if (child.NodeType == NodeType.Text)
                            {
                                string rawText = (child as IText)?.Text ?? "";

                                // Check if the trimmed text is empty or contains only whitespace;
                                // the parser decodes entities, so a non-breaking space reaches
                                // the DOM as U+00A0, never as the literal "&nbsp;" text
                                if (string.IsNullOrWhiteSpace(rawText))
                                {
                                    node = NodeUtility.RemoveAndGetNext(node);
                                    continue;                                                                
                                }
                            }
                        }
                    }                    

                    // Turn all divs that don't have children block level elements into p's
                    if (node.TagName is "DIV")
                    {
                        // Put phrasing content into paragraphs.                        
                        var childNode = node.FirstChild;
                        while (childNode != null)
                        {
                            var nextSibling = childNode.NextSibling;
                            if (NodeUtility.IsPhrasingContent(childNode))
                            {
                                var fragment = doc!.CreateDocumentFragment();
                                // Collect all consecutive phrasing content into a fragment.
                                do
                                {
                                    nextSibling = childNode.NextSibling;
                                    fragment.AppendChild(childNode);
                                    childNode = nextSibling;
                                } while (childNode != null && NodeUtility.IsPhrasingContent(childNode));

                                // Trim leading and trailing whitespace from the fragment.
                                while (
                                  fragment.FirstChild != null &&
                                  NodeUtility.IsWhitespace(fragment.FirstChild)
                                )
                                {
                                    fragment.RemoveChild(fragment.FirstChild);                                    
                                }
                                while (
                                  fragment.LastChild != null &&
                                    NodeUtility.IsWhitespace(fragment.LastChild)
                                )
                                {                                    
                                    fragment.RemoveChild(fragment.LastChild);
                                }

                                // If the fragment contains anything, wrap it in a paragraph and
                                // insert it before the next non-phrasing node.
                                if (fragment.FirstChild != null)
                                {
                                    var p = doc.CreateElement("p");
                                    p.AppendChild(fragment);
                                    node.InsertBefore(p, nextSibling);
                                }
                            }
                            childNode = nextSibling;
                        }

                        // Sites like http://mobile.slate.com encloses each paragraph with a DIV
                        // element. DIVs with only a P element inside and no text content can be
                        // safely converted into plain P elements to avoid confusing the scoring
                        // algorithm with DIVs with are, in practice, paragraphs.
                        if (NodeUtility.HasSingleTagInsideElement(node, "P") && NodeUtility.GetLinkDensity(node) < 0.25)
                        {
                            var newNode = node.Children.First();
                            // preserve the old DIV classes into the new P node
                            newNode.ClassName += " " + node.ClassName;
                            node.Parent!.ReplaceChild(newNode, node);
                            node = newNode;
                            elementsToScore.Add(node);
                        }
                        else if (!NodeUtility.HasChildBlockElement(node))
                        {
                            node = NodeUtility.SetNodeTag(node, "P");
                            elementsToScore.Add(node);
                        }
                    }
                    node = NodeUtility.GetNextNode(node);
                }

                /*
				 * Loop through all paragraphs, and assign a score to them based on how content-y they look.
				 * Then add their score to their parent node.
				 *
				 * A score is determined by things like number of commas, class names, etc. Maybe eventually link density.
				*/
                var candidates = new List<IElement>();

                foreach (var elementToScore in elementsToScore)
                {
                    token.ThrowIfCancellationRequested();

                    if (elementToScore.Parent is null)
                        continue;

                    // If this paragraph is less than 25 characters, don't even count it.
                    string innerText = NodeUtility.GetInnerText(elementToScore);
                    if (innerText.Length < paragraphThreshold)
                        continue;

                    // Exclude nodes with no ancestor.
                    var ancestors = NodeUtility.GetNodeAncestors(elementToScore, AncestorsDepth);
                    if (ancestors.Count is 0)
                        continue;

                    double contentScore = 0;

                    // Add a point for the paragraph itself as a base.
                    contentScore += 1;

                    // Add points for any commas within this paragraph.
                    contentScore += G_RE_Commas.Split(innerText).Length;

                    // For every 100 characters in this paragraph, add another point. Up to 3 points.
                    contentScore += Math.Min(Math.Floor(innerText.Length / 100.0), 3);

                    // Initialize and score ancestors.                    
                    NodeUtility.ForEachNode(ancestors, (ancestor, level) =>
                    {
                        var ancestorEl = ancestor as IElement;
                        if (ancestorEl is null || string.IsNullOrEmpty(ancestorEl.TagName) ||
                            ancestorEl.ParentElement is null ||
                            string.IsNullOrEmpty(ancestorEl.ParentElement?.TagName))
                            return;

                        if (!nodeStates.HasInitializedScore(ancestorEl))
                        {
                            InitializeNode(ancestorEl, nodeStates);
                            candidates.Add(ancestorEl);
                        }

                        // Node score divider:
                        // - parent:             1 (no division)
                        // - grandparent:        2
                        // - great grandparent+: ancestor level * 3
                        var scoreDivider = 0;
                        if (level == 0)
                            scoreDivider = 1;
                        else if (level == 1)
                            scoreDivider = 2;
                        else
                            scoreDivider = level * 3;

                        nodeStates.AddToScore(ancestorEl, contentScore / scoreDivider);
                    }, 0);
                }                

                // After we've calculated scores, loop through all of the possible
                // candidate nodes we found and find the one with the highest score.
                var topCandidates = new List<IElement>();
                for (int c = 0, cl = candidates?.Count ?? 0; c < cl; c += 1)
                {
                    token.ThrowIfCancellationRequested();

                    var candidate = candidates![c];

                    // Scale the final candidates score based on link density. Good content
                    // should have a relatively small link density (5% or less) and be mostly
                    // unaffected by this operation.
                    var candidateScore = nodeStates.GetScore(candidate) * (1 - NodeUtility.GetLinkDensity(candidate));
                    nodeStates.SetScore(candidate, candidateScore);

                    if (Debug || Logging == ReportLevel.Info)
                        LoggerDelegate($"Candidate {candidate.TagName} id='{candidate.Id}' class='{candidate.ClassName}' readability-score={candidateScore.ToString(CultureInfo.InvariantCulture)}");

                    for (var t = 0; t < NTopCandidates; t++)
                    {
                        IElement? aTopCandidate = null;
                        if (t < topCandidates.Count)
                            aTopCandidate = topCandidates[t];

                        if (aTopCandidate is null || candidateScore > nodeStates.GetScore(aTopCandidate))
                        {
                            topCandidates.Insert(t, candidate);
                            if (topCandidates.Count > NTopCandidates)
                                topCandidates.Remove(topCandidates.Last());
                            break;
                        }
                    }
                }

                var topCandidate = topCandidates.ElementAtOrDefault(0);
                var neededToCreateTopCandidate = false;
                IElement parentOfTopCandidate;

                // If we still have no top candidate, just use the body as a last resort.
                // We also have to copy the body node so it is something we can modify.
                if (topCandidate is null || topCandidate.TagName is "BODY")
                {
                    // Move all of the page's children into topCandidate
                    topCandidate = doc!.CreateElement("DIV");
                    neededToCreateTopCandidate = true;
                    // Move everything (not just elements, also text nodes etc.) into the container
                    // so we even include text directly in the body:
                    while (page.FirstChild != null)
                    {
                        token.ThrowIfCancellationRequested();

                        if (Debug || Logging == ReportLevel.Info)
                            LoggerDelegate($"Moving child out: {page.FirstChild}");
                        topCandidate.AppendChild(page.FirstChild);
                    }

                    page.AppendChild(topCandidate);

                    InitializeNode(topCandidate, nodeStates);
                }
                else if (topCandidate != null)
                {
                    // Find a better top candidate node if it contains (at least three) nodes which belong to `topCandidates` array
                    // and whose scores are quite closed with current `topCandidate` node.

                    var alternativeCandidateAncestors = new List<List<INode>>();
                    for (var i = 1; i < topCandidates.Count; i++)
                    {
                        if (nodeStates.GetScore(topCandidates[i]) / nodeStates.GetScore(topCandidate) >= 0.75)
                        {
                            alternativeCandidateAncestors.Add(NodeUtility.GetNodeAncestors(topCandidates[i]));
                        }
                    }
                    const int MINIMUM_TOPCANDIDATES = 3;
                    if (alternativeCandidateAncestors.Count >= MINIMUM_TOPCANDIDATES)
                    {
                        parentOfTopCandidate = topCandidate.ParentElement!;
                        while (parentOfTopCandidate.TagName is not "BODY")
                        {
                            var listsContainingThisAncestor = 0;
                            for (var ancestorIndex = 0; ancestorIndex < alternativeCandidateAncestors.Count && listsContainingThisAncestor < MINIMUM_TOPCANDIDATES; ancestorIndex++)
                            {
                                listsContainingThisAncestor += (alternativeCandidateAncestors[ancestorIndex].Contains(parentOfTopCandidate)) ? 1 : 0;
                            }
                            if (listsContainingThisAncestor >= MINIMUM_TOPCANDIDATES)
                            {
                                topCandidate = parentOfTopCandidate;
                                break;
                            }
                            parentOfTopCandidate = parentOfTopCandidate.ParentElement!;
                        }
                    }

                    if (!nodeStates.HasInitializedScore(topCandidate!))
                    {
                        InitializeNode(topCandidate, nodeStates);
                    }

                    // Because of our bonus system, parents of candidates might have scores
                    // themselves. They get half of the node. There won't be nodes with higher
                    // scores than our topCandidate, but if we see the score going *up* in the first
                    // few steps up the tree, that's a decent sign that there might be more content
                    // lurking in other places that we want to unify in. The sibling stuff
                    // below does some of that - but only if we've looked high enough up the DOM
                    // tree.
                    parentOfTopCandidate = topCandidate.ParentElement!;

                    var lastScore = nodeStates.GetScore(topCandidate);
                    // The scores shouldn't get too low.
                    var scoreThreshold = lastScore / 3;
                    while (parentOfTopCandidate.TagName is not "BODY")
                    {
                        if (!nodeStates.HasInitializedScore(parentOfTopCandidate))
                        {
                            parentOfTopCandidate = parentOfTopCandidate.ParentElement!;
                            continue;
                        }

                        var parentScore = nodeStates.GetScore(parentOfTopCandidate);
                        if (parentScore < scoreThreshold)
                            break;
                        if (parentScore > lastScore)
                        {
                            // Alright! We found a better parent to use.
                            topCandidate = parentOfTopCandidate;
                            break;
                        }

                        lastScore = nodeStates.GetScore(parentOfTopCandidate);
                        parentOfTopCandidate = parentOfTopCandidate.ParentElement!;
                    }

                    // Rows are meaningless without their table, so if the top candidate is
                    // a part of a data table, use the whole table instead. Nested tables hint
                    // at a layout table, even if they make it look like a data table.
                    MarkDataTables(page, token, nodeStates);
                    if (topCandidate.TagName is "THEAD" or "TBODY" or "TFOOT" or "TR")
                    {
                        var table = topCandidate;
                        while (table is not null && table.TagName is not "TABLE")
                            table = table.ParentElement;

                        if (table is not null
                            && nodeStates.IsDataTable(table)
                            && table.GetElementsByTagName("table").Length == 0)
                        {
                            if (!nodeStates.HasInitializedScore(table))
                                InitializeNode(table, nodeStates);

                            nodeStates.SetScore(table, Math.Max(nodeStates.GetScore(table), nodeStates.GetScore(topCandidate)));
                            topCandidate = table;
                        }
                    }

                    // If the top candidate is the only child, use parent instead. This will help sibling
                    // joining logic when adjacent content is actually located in parent's sibling node.
                    parentOfTopCandidate = topCandidate.ParentElement!;
                    while (parentOfTopCandidate.TagName is not "BODY" && parentOfTopCandidate.Children.Length == 1)
                    {
                        topCandidate = parentOfTopCandidate;
                        parentOfTopCandidate = topCandidate.ParentElement!;
                    }

                    if (!nodeStates.HasInitializedScore(topCandidate))
                    {
                        InitializeNode(topCandidate, nodeStates);
                    }
                }

                // Now that we have the top candidate, look through its siblings for content
                // that might also be related. Things like preambles, content split by ads
                // that we removed, etc.
                var articleContent = doc!.CreateElement("DIV");
                if (isPaging)
                    articleContent.Id = "readability-content";

                var siblingScoreThreshold = Math.Max(10, nodeStates.GetScore(topCandidate!) * 0.2);
                // Keep potential top candidate's parent node to try to get text direction of it later.
                parentOfTopCandidate = topCandidate!.ParentElement!;
                var siblings = parentOfTopCandidate.Children;

                for (int s = 0, sl = siblings.Length; s < sl; s++)
                {
                    token.ThrowIfCancellationRequested();

                    var sibling = siblings.GetItemByIndex(s);
                    var append = false;

                    if (sibling == topCandidate)
                    {
                        append = true;
                    }
                    else
                    {
                        double contentBonus = 0;

                        // Give a bonus if sibling nodes and top candidates have the example same classname
                        if (string.Equals(sibling.ClassName, topCandidate.ClassName, StringComparison.Ordinal) && topCandidate.ClassName is not "")
                            contentBonus += nodeStates.GetScore(topCandidate) * 0.2;

                        if (nodeStates.HasInitializedScore(sibling) &&
                        ((nodeStates.GetScore(sibling) + contentBonus) >= siblingScoreThreshold))
                        {
                            append = true;
                        }
                        else if (sibling.NodeName is "P")
                        {
                            var linkDensity = NodeUtility.GetLinkDensity(sibling);
                            var nodeContent = NodeUtility.GetInnerText(sibling);
                            var nodeLength = nodeContent.Length;

                            if (nodeLength > 80 && linkDensity < 0.25)
                            {
                                append = true;
                            }
                            else if (nodeLength < 80 && nodeLength > 0 && linkDensity.CompareTo(0) == 0 &&
                                 G_RE_EndsWithDot.IsMatch(nodeContent))
                            {
                                append = true;
                            }
                        }
                    }

                    if (append)
                    {
                        if (!alterToDivExceptions.Contains(sibling.NodeName)
                            && !nodeStates.IsDataTable(sibling))
                        {
                            // We have a node that isn't a common block level element, like a form or td tag.
                            // Turn it into a div so it doesn't get filtered out later by accident.
                            // Data tables keep their table element: renaming it to div would
                            // orphan the rows and cells inside it.

                            sibling = NodeUtility.SetNodeTag(sibling, "DIV");
                        }

                        articleContent.AppendChild(sibling);
                        // Fetch children again to make it compatible
                        // with DOM parsers without live collection support.
                        siblings = parentOfTopCandidate.Children;
                        // siblings is a reference to the children array, and
                        // sibling is removed from the array when we call appendChild().
                        // As a result, we must revisit this index since the nodes
                        // have been shifted.
                        s -= 1;
                        sl -= 1;
                    }
                }                

                if (Debug || Logging == ReportLevel.Info)
                    LoggerDelegate("<h2>Article content pre-prep:</h2>" + articleContent.InnerHtml);

                // So we have all of the content that we need. Now we clean it up for presentation.
                PrepArticle(articleContent, token, nodeStates);

                if (Debug || Logging == ReportLevel.Info)
                    LoggerDelegate("<h2>Article content post-prep:</h2>" + articleContent.InnerHtml);

                if (neededToCreateTopCandidate)
                {
                    // We already created a fake div thing, and there wouldn't have been any siblings left
                    // for the previous loop, so there's no point trying to create a new div, and then
                    // move all the children over. Just assign IDs and class names here. No need to append
                    // because that already happened anyway.
                    topCandidate.Id = "readability-page-1";
                    topCandidate.ClassName = "page";
                }
                else
                {
                    var div = doc.CreateElement("DIV");
                    div.Id = "readability-page-1";
                    div.ClassName = "page";
                    while (articleContent.FirstChild is not null)
                    {
                        token.ThrowIfCancellationRequested();

                        div.AppendChild(articleContent.FirstChild);
                    }
                    articleContent.AppendChild(div);
                }

                if (Debug || Logging == ReportLevel.Info)
                    LoggerDelegate("<h2>Article content after paging:</h2>" + articleContent.InnerHtml);

                var parseSuccessful = true;

                // Now that we've gone through the full algorithm, check to see if
                // we got any meaningful content. If we didn't, we may need to re-run
                // grabArticle with different flags set. This gives us a higher likelihood of
                // finding the content, and the sieve approach gives us a higher likelihood of
                // finding the -right- content.
                var textLength = NodeUtility.GetInnerText(articleContent, true).Length;
                if (textLength < charThreshold)
                {
                    parseSuccessful = false;
                    page.InnerHtml = pageCacheHtml;

                    if (FlagIsActive(Flags.StripUnlikelys))
                    {
                        RemoveFlag(Flags.StripUnlikelys);
                        attempts.Add(new Attempt(articleContent, textLength));
                    }
                    else if (FlagIsActive(Flags.WeightClasses))
                    {
                        RemoveFlag(Flags.WeightClasses);
                        attempts.Add(new Attempt(articleContent, textLength));
                    }
                    else if (FlagIsActive(Flags.CleanConditionally))
                    {
                        RemoveFlag(Flags.CleanConditionally);
                        attempts.Add(new Attempt(articleContent, textLength));
                    }
                    else
                    {
                        attempts.Add(new Attempt(articleContent, textLength));
                        // No luck after removing flags, just return the longest text we found during the different loops
                        attempts = attempts.OrderByDescending(x => x.Length).ToList();

                        // But first check if we actually have something: the best
                        // attempt holding no text means extraction failed, rather
                        // than succeeding with empty content
                        if (attempts[0].Length == 0)
                        {
                            return null;
                        }

                        articleContent = attempts[0].Content;
                        parseSuccessful = true;
                    }
                }

                if (parseSuccessful)
                {
                    // Find out text direction from ancestors of final top candidate.
                    IEnumerable<IElement> ancestors = new IElement[] { parentOfTopCandidate, topCandidate }.Concat(NodeUtility.GetElementAncestors(parentOfTopCandidate));
                    ancestors.Any(ancestor =>
                    {
                        if (string.IsNullOrEmpty(ancestor.TagName))
                            return false;

                        if (ancestor.GetAttribute("dir") is { Length: > 0 } dir)
                        {
                            this.articleDir = dir;
                            return true;
                        }
                        return false;
                    });

                    return articleContent;
                }
            }
        }

        /// <summary>
        /// Get an elements class/id weight. Uses regular expressions to tell if this
        /// element looks good or bad.
        /// </summary>
        private int GetClassWeight(IElement e)
        {
            if (!FlagIsActive(Flags.WeightClasses))
                return 0;

            var weight = 0;

            // Look for a special classname
            if (!string.IsNullOrEmpty(e.ClassName))
            {
                // Overflow clipping can be used on visible article content, so the
                // overflow-hidden utility classes must not trigger the negative weight
                var className = RemoveOverflowHiddenUtilityClasses(e.ClassName!);

                if (RE_Negative.IsMatch(className))
                    weight -= 25;

                if (RE_Positive.IsMatch(className))
                    weight += 25;
            }

            // Look for a special ID
            if (e.Id != null && e.Id is not "")
            {
                if (RE_Negative.IsMatch(e.Id))
                    weight -= 25;

                if (RE_Positive.IsMatch(e.Id))
                    weight += 25;
            }

            return weight;
        }

        /// <summary>
        /// Remove Tailwind-style overflow clipping utility tokens
        /// (<c>overflow-hidden</c>, <c>overflow-x-hidden</c>, <c>overflow-y-hidden</c>),
        /// including variant prefixes (<c>md:overflow-hidden</c>) and important
        /// modifiers (<c>!overflow-hidden</c>, <c>overflow-hidden!</c>), from a class
        /// attribute value. These classes clip overflowing content without hiding
        /// the element itself.
        /// </summary>
        private static string RemoveOverflowHiddenUtilityClasses(string className)
        {
            var tokens = className.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var kept = 0;
            for (var i = 0; i < tokens.Length; i++)
            {
                if (!IsOverflowHiddenUtilityToken(tokens[i]))
                {
                    tokens[kept++] = tokens[i];
                }
            }

            return kept == tokens.Length ? className : string.Join(" ", tokens, 0, kept);
        }

        private static bool IsOverflowHiddenUtilityToken(string token)
        {
            if (token.StartsWith("!", StringComparison.Ordinal))
                token = token.Substring(1);
            if (token.EndsWith("!", StringComparison.Ordinal))
                token = token.Substring(0, token.Length - 1);

            // a variant prefix (e.g. "md:" or chained "dark:md:") may precede the utility name
            var lastColon = token.LastIndexOf(':');
            if (lastColon >= 0)
                token = token.Substring(lastColon + 1);

            return token is "overflow-hidden" or "overflow-x-hidden" or "overflow-y-hidden";
        }

        /// <summary>
        /// Clean a node of all elements of type "tag".
		/// (Unless it's a youtube/vimeo video. People love movies.)
        /// </summary>
        /// <param name="e">Node to be cleaned</param>
        /// <param name="tag">Tag to remove</param>
        private void Clean(IElement e, string tag, CancellationToken token)
        {
            static bool IsEmbed(string tag)
            {
                return tag is "object" or "embed" or "iframe";
            }

            var isEmbed = IsEmbed(tag);

            NodeUtility.RemoveNodes(e.GetElementsByTagName(tag), (element) =>
            {
                // Allow youtube and vimeo videos through as people usually want to see those.
                if (isEmbed)
                {
                    // First, check the elements attributes to see if any of them contain youtube or vimeo
                    for (var i = 0; i < element.Attributes.Length; i++)
                    {
                        if (RE_Videos.IsMatch(element.Attributes.GetItemByIndex(i)!.Value))
                        {
                            return false;
                        }
                    }

                    // For embed with <object> tag, check inner HTML as well.
                    if (element.TagName is "OBJECT" && RE_Videos.IsMatch(element.InnerHtml))
                    {
                        return false;
                    }
                }

                return true;
            }, token);
        }

        /// <summary>
        /// Check if a given node has one of its ancestor tag name matching the
        /// provided one.
        /// </summary>
        /// <param name="node">Node to operate one</param>
        /// <param name="tagName">Tag to check</param>
        /// <param name="maxDepth">Maximum depth of parent to search</param>
        /// <param name="filterFn">Filter to ignore some matching tags</param>
        private static bool HasAncestorTag(IElement node, string tagName, int maxDepth = 3, Func<IElement, bool>? filterFn = null)
        {
            var depth = 0;

            while (node.ParentElement != null)
            {
                if (maxDepth > 0 && depth > maxDepth)
                    return false;
                if (string.Equals(node.ParentElement.TagName, tagName, StringComparison.OrdinalIgnoreCase)
                    && (filterFn is null || filterFn(node.ParentElement)))
                    return true;
                node = node.ParentElement;
                depth++;
            }
            return false;
        }

        /// <summary>
        /// Check whether a node is inside a data table, memoizing the result per
        /// node so that deep trees cost one walk to the root instead of one walk
        /// per node. Only safe because neither data-table classification nor the
        /// ancestor chain of surviving nodes changes during a parse pass.
        /// </summary>
        private static bool HasDataTableAncestor(IElement node, ReadabilityNodeStates nodeStates)
        {
            if (nodeStates.TryGetDataTableAncestor(node, out var cachedResult))
                return cachedResult;

            var result = false;
            var visited = new List<IElement>();
            var current = node;

            while (current.ParentElement is { } parent)
            {
                if (nodeStates.TryGetDataTableAncestor(parent, out var parentResult))
                {
                    result = parentResult;
                    break;
                }

                if (string.Equals(parent.TagName, "table", StringComparison.OrdinalIgnoreCase)
                    && nodeStates.IsDataTable(parent))
                {
                    result = true;
                    break;
                }

                visited.Add(parent);
                current = parent;
            }

            nodeStates.SetDataTableAncestor(node, result);
            foreach (var ancestor in visited)
                nodeStates.SetDataTableAncestor(ancestor, result);

            return result;
        }

        /// <summary>
        /// Return an object indicating how many rows and columns this table has.
        /// </summary>
        private (int Rows, int Columns) GetRowAndColumnCount(IElement table, CancellationToken token)
        {
            var rows = 0;
            var columns = 0;
            var trs = table.GetElementsByTagName("tr");
            for (var i = 0; i < trs.Length; i++)
            {
                token.ThrowIfCancellationRequested();

                string? rowspan = trs.GetItemByIndex(i).GetAttribute("rowspan");
                int rowSpanInt = 0;
                if (rowspan is { Length: > 0 })
                {
                    int.TryParse(rowspan, out rowSpanInt);
                }
                rows += rowSpanInt == 0 ? 1 : rowSpanInt;
                // Now look for column-related info
                var columnsInThisRow = 0;
                var cells = trs.GetItemByIndex(i).GetElementsByTagName("td");
                for (var j = 0; j < cells.Length; j++)
                {
                    token.ThrowIfCancellationRequested();

                    string? colspan = cells.GetItemByIndex(j).GetAttribute("colspan");
                    int colSpanInt = 0;
                    if (colspan is { Length: > 0 })
                    {
                        int.TryParse(colspan, out colSpanInt);
                    }
                    columnsInThisRow += colSpanInt == 0 ? 1 : colSpanInt;
                }
                columns = Math.Max(columns, columnsInThisRow);
            }
            return (rows, columns);
        }

        private static readonly string[] dataTableDescendantTagNames = { "col", "colgroup", "tfoot", "thead", "th" };

        /// <summary>
        /// Look for 'data' (as opposed to 'layout') tables, for which we use
        /// similar checks as
        /// https://searchfox.org/mozilla-central/rev/f82d5c549f046cb64ce5602bfd894b7ae807c8f8/accessible/generic/TableAccessible.cpp#19
        /// </summary>
        // Elements that are only valid inside a table.
        private static readonly string[] tableRowContainers = { "THEAD", "TBODY", "TFOOT", "TR" };
        private static readonly string[] tableCells = { "CAPTION", "TH", "TD" };

        /// <summary>
        /// Replace table rows and cells that are no longer inside a table, because
        /// only a part of their table was picked, or the table was turned into a div.
        /// Left alone, they would be invalid markup that browsers drop when the
        /// output is parsed again.
        /// </summary>
        private void ReplaceOrphanedTableParts(IElement articleContent)
        {
            foreach (var node in NodeUtility.GetAllNodesWithTag(articleContent, tableRowContainers).ToArray())
            {
                if (!HasAncestorTag(node, "table", -1))
                    NodeUtility.SetNodeTag(node, "DIV");
            }

            foreach (var node in NodeUtility.GetAllNodesWithTag(articleContent, tableCells).ToArray())
            {
                if (!HasAncestorTag(node, "table", -1))
                    NodeUtility.SetNodeTag(node, node.ChildNodes.All(NodeUtility.IsPhrasingContent) ? "P" : "DIV");
            }
        }

        private void MarkDataTables(IElement root, CancellationToken token, ReadabilityNodeStates nodeStates)
        {
            var tables = root.GetElementsByTagName("table");
            for (var i = 0; i < tables.Length; i++)
            {
                token.ThrowIfCancellationRequested();

                var table = tables.GetItemByIndex(i);

                if (table.GetAttribute("role") is "presentation")
                {
                    nodeStates.SetDataTable(table, false);
                    continue;
                }

                if (table.GetAttribute("summary") is { Length: > 0 })
                {
                    nodeStates.SetDataTable(table, true);
                    continue;
                }

                // collect every tag needed for classification in one subtree walk,
                // instead of scanning the subtree once per tag name
                var hasCaptionWithChildren = false;
                var hasDataTableDescendant = false;
                var hasNestedTable = false;

                var nodes = new Stack<INode>(table.ChildNodes);
                while (nodes.Count > 0)
                {
                    var node = nodes.Pop();
                    if (node is not IElement element)
                        continue;

                    if (!hasCaptionWithChildren
                        && string.Equals(element.TagName, "CAPTION", StringComparison.OrdinalIgnoreCase)
                        && element.ChildNodes.Length > 0)
                        hasCaptionWithChildren = true;
                    else if (!hasDataTableDescendant && dataTableDescendantTagNames.Contains(element.TagName, StringComparer.OrdinalIgnoreCase))
                        hasDataTableDescendant = true;
                    else if (!hasNestedTable && string.Equals(element.TagName, "TABLE", StringComparison.OrdinalIgnoreCase))
                        hasNestedTable = true;

                    foreach (var child in element.ChildNodes)
                        nodes.Push(child);
                }

                if (hasCaptionWithChildren)
                {
                    nodeStates.SetDataTable(table, true);
                    continue;
                }

                // If the table has a descendant with a COL, COLGROUP, TFOOT, THEAD, or TH tag, consider a data table:
                if (hasDataTableDescendant)
                {
                    if (Debug || Logging == ReportLevel.Info)
                        LoggerDelegate("Data table because found data-y descendant");
                    nodeStates.SetDataTable(table, true);
                    continue;
                }

                // Nested tables indicate a layout table:
                if (hasNestedTable)
                {
                    nodeStates.SetDataTable(table, false);
                    continue;
                }

                var sizeInfo = GetRowAndColumnCount(table, token);

                if (sizeInfo.Columns == 1 || sizeInfo.Rows == 1)
                {
                    // single colum/row tables are commonly used for page layout purposes.
                    nodeStates.SetDataTable(table, false);
                    continue;
                }

                if (sizeInfo.Rows >= 10 || sizeInfo.Columns > 4)
                {
                    nodeStates.SetDataTable(table, true);
                    continue;
                }
                // Now just go by size entirely:
                if (sizeInfo.Rows * sizeInfo.Columns > 10)
                    nodeStates.SetDataTable(table, true);
            }
        }

        /// <summary>
        /// convert images and figures that have properties like data-src into images that can be loaded without JS
        /// </summary>
        private void FixLazyImages(IElement root, CancellationToken token)
        {
            NodeUtility.ForEachElement(NodeUtility.GetAllNodesWithTag(root, s_img_picture_figure), (elem) =>
            {
                // In some sites (e.g. Kotaku), they put 1px square image as base64 data uri in the src attribute.
                // So, here we check if the data uri is too short, just might as well remove it.
                string? src = elem.GetAttribute("src");

                if (src != null && G_RE_B64DataUrl.IsMatch(src))
                {
                    // Make sure it's not SVG, because SVG can have a meaningful image in under 133 bytes.
                    var parts = G_RE_B64DataUrl.Match(src);
                    if (parts.Groups[1].Value is "image/svg+xml")
                    {
                        return;
                    }

                    // Make sure this element has other attributes which contains image.
                    // If it doesn't, then this src is important and shouldn't be removed.
                    var srcCouldBeRemoved = false;
                    for (var i = 0; i < elem.Attributes.Length; i++)
                    {
                        var attr = elem.Attributes.GetItemByIndex(i)!;
                        if (attr.Name is "src")
                        {
                            continue;
                        }

                        if (NodeUtility.ContainsImageExtension(attr.Value, ignoreCase: true))
                        {
                            srcCouldBeRemoved = true;
                            break;
                        }
                    }

                    // Here we assume if image is less than 100 bytes (or 133 after encoded to base64)
                    // it will be too small, therefore it might be placeholder image.
                    if (srcCouldBeRemoved)
                    {
                        var b64starts = parts.Groups[0].Length;
                        var b64length = src.Length - b64starts;
                        if (b64length < 133)
                        {
                            elem.RemoveAttribute("src");
                        }
                    }
                }

                // re-read src: the placeholder removal above may have deleted it
                src = elem.GetAttribute("src");
                string? srcset = elem.GetAttribute("srcset");

                // an element with a usable src/srcset whose class does not mention lazy
                // loading is left untouched; srcset="null" is a placeholder some sites
                // emit rather than a usable source, so it does not count as usable
                if ((!string.IsNullOrEmpty(src) || (!string.IsNullOrEmpty(srcset) && srcset != "null"))
                && (elem.ClassName ?? "").IndexOf("lazy", StringComparison.OrdinalIgnoreCase) == -1)
                {
                    return;
                }

                for (var i = 0; i < elem.Attributes.Length; i++)
                {
                    var attr = elem.Attributes.GetItemByIndex(i)!;

                    if (attr.Name is "src" or "srcset" or "alt")
                    {
                        continue;
                    }
                    string copyTo = "";
                    if (NodeUtility.LooksLikeLazyImageSrcset(attr.Value))
                    {
                        copyTo = "srcset";
                    }
                    else if (NodeUtility.LooksLikeLazyImageSrc(attr.Value))
                    {
                        copyTo = "src";
                    }

                    if (!string.IsNullOrEmpty(copyTo))
                    {
                        //if this is an img or picture, set the attribute directly
                        if (elem.TagName is "IMG" or "PICTURE")
                        {
                            elem.SetAttribute(copyTo, attr.Value);
                        }
                        else if (elem.TagName is "FIGURE"
                        && NodeUtility.GetAllNodesWithTag(elem, s_IMG_PICTURE).Length == 0)
                        {
                            //if the item is a <figure> that does not contain an image or picture, create one and place it inside the figure
                            //see the nytimes-3 testcase for an example
                            var img = doc!.CreateElement("img");
                            img.SetAttribute(copyTo, attr.Value);
                            elem.AppendChild(img);
                        }
                    }
                }
            }, token);
        }

        /// <summary>
        /// <para>Calculate text density.</para>
        /// </summary>
        private double GetTextDensity(IElement e, string[] tags, CancellationToken token, int? textLengthOverride = null)
        {
            var textLength = textLengthOverride ?? NodeUtility.GetInnerText(e, true).Length;
            if (textLength is 0)
            {
                return 0;
            }
            var childrenLength = 0;
            var children = NodeUtility.GetAllNodesWithTag(e, tags);

            foreach (var child in children)
            {
                token.ThrowIfCancellationRequested();
                childrenLength += NodeUtility.GetInnerText(child, true).Length;
            }

            return (double) childrenLength / textLength;
        }

        /// <summary>
        /// <para>Clean an element of all tags of type "tag" if they look fishy.</para>
        /// <para>Fishy" is an algorithm based on content length, classnames, link density, number of images and embeds, etc.</para>
        /// </summary>
        private void CleanConditionally(IElement e, string tag, CancellationToken token, ReadabilityNodeStates nodeStates)
        {
            if (!FlagIsActive(Flags.CleanConditionally))
                return;

            // Gather counts for other typical elements embedded within.
            // Traverse backwards so we can remove nodes at the same time
            // without effecting the traversal.
            //
            // TODO: Consider taking into account original contentScore here.
            NodeUtility.RemoveNodes(e.GetElementsByTagName(tag), node =>
            {
                var isList = tag is "ul" or "ol";

                // First check if this node IS data table, in which case don't remove it.
                if (tag is "table" && nodeStates.IsDataTable(node))
                {
                    return false;
                }

                // Next check if we're inside a data table, in which case don't remove it as well.
                if (HasDataTableAncestor(node, nodeStates))
                {
                    return false;
                }

                if (HasAncestorTag(node, "code"))
                {
                    return false;
                }

                // keep element if it has a data tables
                if (node.GetElementsByTagName("table").Any(tbl => nodeStates.IsDataTable(tbl)))
                {
                    return false;
                }

                // compute the node text once per pass: it feeds the list check, the
                // comma count, the ad/loading word regexes, the content length and
                // the link density, all of which used to recompute it
                var innerText = NodeUtility.GetInnerText(node);
                var contentLength = innerText.Length;

                if (!isList)
                {
                    var listLength = 0;
                    var listNodes = NodeUtility.GetAllNodesWithTag(node, s_ul_ol);

                    foreach (var list in listNodes)
                    {
                        token.ThrowIfCancellationRequested();
                        listLength += NodeUtility.GetInnerText(list).Length;
                    }

                    if (contentLength > 0)
                        isList = listLength / (double)contentLength > 0.9;
                }

                int weight = GetClassWeight(node);

                if (Debug || Logging == ReportLevel.Info)
                    LoggerDelegate($"Cleaning Conditionally {node}");

                var contentScore = 0;

                if (weight + contentScore < 0)
                {
                    return true;
                }

                if (NodeUtility.GetCharCount(node, ',', innerText) < 10)
                {
                    // Readability.js algorithm
                    var p = 0d;                         // var p = node.getElementsByTagName("p").length;
                    var img = 0d;                       // var img = node.getElementsByTagName("img").length;
                    var li = -100d;                     // var li = node.getElementsByTagName("li").length - 100;
                    var input = 0d;                     // var input = node.getElementsByTagName("input").length;
                    var embeds = new List<IElement>();  // this._getAllNodesWithTag(node, ["object", "embed", "iframe"]);

                    foreach (var descendentNode in node.Descendants())
                    {
                        token.ThrowIfCancellationRequested();

                        if (descendentNode is IElement el)
                        {
                            switch (el.TagName)
                            {
                                case "P":
                                    p++;
                                    break;
                                case "IMG":
                                    img++;
                                    break;
                                case "LI":
                                    li++;
                                    break;
                                case "INPUT":
                                    input++;
                                    break;
                                case "OBJECT" or "EMBED" or "IFRAME":
                                    embeds.Add(el);
                                    break;
                            }
                        }
                    }

                    // If there are not very many commas, and the number of
                    // non-paragraph elements is more than paragraphs or other
                    // ominous signs, remove the element.

                    double headingDensity = GetTextDensity(node, s_h1_h2_h3_h4_h5_h6, token, contentLength);

                    var embedCount = 0;

                    for (var i = 0; i < embeds.Count; i++)
                    {
                        token.ThrowIfCancellationRequested();

                        // If this embed has attribute that matches video regex, don't delete it.
                        for (var j = 0; j < embeds[i].Attributes.Length; j++)
                        {
                            if (RE_Videos.IsMatch(embeds[i].Attributes[j]!.Value))
                            {
                                return false;
                            }
                        }

                        // For embed with <object> tag, check inner HTML as well.
                        if (embeds[i].TagName is "OBJECT" && RE_Videos.IsMatch(embeds[i].InnerHtml))
                        {
                            return false;
                        }

                        embedCount++;
                    }

                    // toss any node whose inner text contains nothing but suspicious words
                    if (G_AdWords.IsMatch(innerText) || G_LoadingWords.IsMatch(innerText))
                    {
                        return true;
                    }

                    double linkDensity = NodeUtility.GetLinkDensity(node, innerText);
                    var textishTags = NodeUtility.TextishTags;
                    var textDensity = GetTextDensity(node, textishTags, token, contentLength);
                    var isFigureChild = HasAncestorTag(node, "figure");

                    Func<bool> shouldRemoveNode = () => {
                        // the reasons are only needed when logging: evaluate the
                        // conditions without allocating the interpolated strings
                        var failed = false;
                        List<string>? errs = (Debug || Logging == ReportLevel.Info) ? new List<string>() : null;

                        if (!isFigureChild && img > 1 && p / img < 0.5)
                        {
                            failed = true;
                            errs?.Add($"Bad p to img ratio (img={img}, p={p})");
                        }

                        if (!isList && li > p)
                        {
                            failed = true;
                            errs?.Add($"Too many li's outside of a list. (li={li} > p={p})");
                        }

                        if (input > Math.Floor(p / 3))
                        {
                            failed = true;
                            errs?.Add($"Too many inputs per p. (input={input}, p={p})");
                        }

                        if (!isList && !isFigureChild && headingDensity < 0.9f && contentLength < 25 && (img.CompareTo(0) == 0 || img > 2) && linkDensity > 0)
                        {
                            failed = true;
                            errs?.Add($"Suspiciously short. (headingDensity={headingDensity}, img={img}, linkDensity={linkDensity})");
                        }

                        if (!isList && weight < 25 && linkDensity > (0.2 + LinkDensityModifier))
                        {
                            failed = true;
                            errs?.Add($"Low weight and a little linky. (linkDensity={linkDensity})");
                        }

                        if (weight >= 25 && linkDensity > (0.5 + LinkDensityModifier))
                        {
                            failed = true;
                            errs?.Add($"High weight and mostly links. (linkDensity={linkDensity})");
                        }

                        if ((embedCount == 1 && contentLength < 75) || embedCount > 1)
                        {
                            failed = true;
                            errs?.Add($"Suspicious embed. (embedCount={embedCount}, contentLength={contentLength})");
                        }

                        if (img.CompareTo(0) == 0 && textDensity.CompareTo(0) == 0)
                        {
                            failed = true;
                            errs?.Add($"No useful content. (img={img}, textDensity={textDensity})");
                        }

                        if (failed)
                        {
                            if (errs is not null)
                                LoggerDelegate($"Checks failed: {string.Join(", ", errs)}");
                            return true;
                        }

                        return false;
                    };

                    bool haveToRemove = shouldRemoveNode();


                    // Allow simple lists of images to remain in pages
                    if (isList && haveToRemove)
                    {
                        for (var x = 0; x < node.Children.Length; x++)
                        {
                            token.ThrowIfCancellationRequested();

                            var child = node.Children.GetItemByIndex(x);
                            // Don't filter in lists with li's that contain more than one child
                            if (child.Children.Length > 1)
                            {
                                return haveToRemove;
                            }
                        }
                        var li_count = node.GetElementsByTagName("li").Length;
                        // Only allow the list to remain if every li contains an image
                        if (img == li_count)
                        {
                            return false;
                        }
                    }

                    return haveToRemove;
                }
                return false;
            }, token);
        }

        /// <summary>
        /// Clean out spurious headers from an Element.
        /// </summary>
        private void CleanHeaders(IElement e, CancellationToken token)
        {
            var headingNodes = NodeUtility.GetAllNodesWithTag(e, s_h1_h2);
            NodeUtility.RemoveNodes(headingNodes, (node) =>
            {
                var shouldRemove = GetClassWeight(node) < 0;
                if (shouldRemove)
                {
                    if (Debug || Logging == ReportLevel.Info)
                        LoggerDelegate($"Removing header with low class weight: {node}");
                }
                return shouldRemove;
            }, token);
        }

        /// <summary>
        /// Check if this node is an H1 or H2 element whose content is mostly
        /// the same as the article title.
        /// </summary>
        /// <param name="node">The node to check.</param>
        /// <returns>
        /// Boolean indicating whether this is a title-like header.
        /// </returns>    
        private bool HeaderDuplicatesTitle(IElement node)
        {
            if (node.TagName is not "H1" && node.TagName is not "H2")
            {
                return false;
            }
            var heading = NodeUtility.GetInnerText(node, false);
            if (Debug || Logging == ReportLevel.Info)
                LoggerDelegate($"Evaluating similarity of header> {heading} {articleTitle}");

            return Readability.TextSimilarity(articleTitle, heading) > 0.75;
        }

        private bool FlagIsActive(Flags flag)
        {
            return (flags & flag) > 0;
        }

        private void RemoveFlag(Flags flag)
        {
            flags &= ~flag;
        }

        /// <summary>
        /// Decides whether or not the document is reader-able without parsing the whole thing.
        /// </summary>
        /// <returns>Whether or not we suspect parse method will suceeed at returning an article object.</returns>
        private bool IsProbablyReaderable()
        {
            var nodes = NodeUtility.GetAllNodesWithTag(doc!.DocumentElement, s_p_pre_article);

            // Get <div> nodes which have <br> node(s) and append them into the `nodes` variable.
            // Some articles' DOM structures might look like
            // <div>
            //   Sentences<br>
            //   <br>
            //   Sentences<br>
            // </div>
            var brNodes = doc.DocumentElement.QuerySelectorAll("div > br");
            IEnumerable<IElement> totalNodes = nodes;
            if (brNodes.Length > 0)
            {
                var set = new HashSet<IElement>();

                foreach (var node in brNodes)
                {
                    set.Add(node.ParentElement!);
                }

                totalNodes = nodes.Concat(set.ToArray());
            }

            double score = 0;
            int minContentLength = GetMinContentLengthBasedOnLanguage();

            // This is a little cheeky, we use the accumulator 'score' to decide what to return from
            // this callback:			
            return totalNodes.Any(node =>
            {
                if (!IsNodeVisible(node))
                    return false;

                var matchString = node.ClassName + " " + node.Id;

                if (RE_UnlikelyCandidates.IsMatch(matchString) &&
                    !RE_OkMaybeItsACandidate.IsMatch(matchString))
                {
                    return false;
                }

                if (node.Matches("li p"))
                {
                    return false;
                }

                var textContentLength = node.TextContent.AsSpan().Trim().Length;
                if (textContentLength < minContentLength)
                {
                    return false;
                }

                score += Math.Sqrt(textContentLength - minContentLength);

                if (score > MinScoreReaderable)
                {
                    return true;
                }
                else
                    return false;
            });
        }

        /// <summary>
        /// Throw if the document element count exceeds the configured limit.
        /// Counting is cheap compared to parsing, so this is called both before
        /// any expensive work and after operations that can inject new elements.
        /// </summary>
        private void EnforceMaxElemsToParse()
        {
            if (MaxElemsToParse > 0)
            {
                var numTags = doc!.GetElementsByTagName("*").Length;
                if (numTags > MaxElemsToParse)
                {
                    throw new Exception("Aborting parsing document; " + numTags + " elements found");
                }
            }
        }

        /// <summary>
        /// Parse the article.
        /// </summary>        
        /// <returns>
        /// An article object with all the data extracted
        /// </returns> 
        private Article Parse(CancellationToken token)
        {
            if (doc == null)
                throw new Exception("No document found");

            NodeUtility.FlattenDeepTree(doc.DocumentElement, MaxTreeDepth, token);

            // Avoid parsing too large documents, as per configuration option
            EnforceMaxElemsToParse();

            // Cancel operation, if so requested
            token.ThrowIfCancellationRequested();

            // if the response headers did not provide a language, use the one declared by
            // the document, so language-based settings are effective during parsing
            if (string.IsNullOrEmpty(language))
                language = Readability.GetDocumentLanguage(doc);

            var isReadable = IsProbablyReaderable();

            // we stop only if it's not readable and we are not debugging
            if (isReadable == false)
            {
                if (Debug || Logging == ReportLevel.Info)
                    LoggerDelegate("<h2>Warning: article probably not readable</h2>");

                if (ContinueIfNotReadable == false)
                    return new Article(uri, articleTitle, false);
            }

            // Cancel operation, if so requested
            token.ThrowIfCancellationRequested();

            // perform custom operations at the start
            foreach (var operation in CustomOperationsStart)
                operation(doc.DocumentElement);

            // Unwrap image from noscript            
            NodeUtility.UnwrapNoscriptImages(doc);
            NodeUtility.FlattenDeepTree(doc.DocumentElement, MaxTreeDepth, token);

            // Re-check the element limit: unwrapping noscript content (and custom
            // operations) can inject large numbers of new elements after the first check
            EnforceMaxElemsToParse();

            // Extract JSON-LD metadata before removing scripts
            var jsonLd = DisableJSONLD ? new Dictionary<string, string>() : Readability.GetJSONLD(this.doc);

            // Remove script tags from the document.            
            NodeUtility.RemoveScripts(doc.DocumentElement);

            PrepDocument();

            if (Debug || Logging == ReportLevel.Info)
                LoggerDelegate("<h2>Pre-GrabArticle:</h2>" + doc.DocumentElement.InnerHtml);

            var metadata = Readability.GetArticleMetadata(this.doc, this.uri, this.language, jsonLd);
            articleTitle = metadata.Title ?? "";

            // Cancel operation, if so requested
            token.ThrowIfCancellationRequested();

            var articleContent = GrabArticle(token);
            if (articleContent is null)
                return new Article(uri, articleTitle, false);

            if (Debug || Logging == ReportLevel.Info)
                LoggerDelegate("<h2>Grabbed:</h2>" + articleContent.InnerHtml);

            PostProcessContent(articleContent);

            // Cancel operation, if so requested
            token.ThrowIfCancellationRequested();

            // perform custom operations at the end
            foreach (var operation in CustomOperationsEnd)
                operation(articleContent);

            // custom operations can re-deepen the tree beyond the depth that
            // recursive operations (e.g. text conversion) can safely walk,
            // so enforce the depth limit again afterwards
            NodeUtility.FlattenDeepTree(articleContent, MaxTreeDepth, token);

            if (Debug || Logging == ReportLevel.Info)
                LoggerDelegate("<h2>Post Process result:</h2>" + articleContent.InnerHtml);

            // If we haven't found an excerpt in the article's metadata, use the article's
            // first paragraph as the excerpt. This is used for displaying a preview of
            // the article's content.
            if (string.IsNullOrEmpty(metadata.Excerpt))
            {
                var paragraphs = articleContent.GetElementsByTagName("p");
                if (paragraphs.Length > 0)
                {
                    metadata.Excerpt = paragraphs.First().TextContent.Trim();
                }
            }

            return new Article(uri, articleTitle, articleByline, articleDir, language, author, articleContent, metadata, isReadable, this);
        }

        private void TrySetUserAgent(HttpClient httpClient)
        {
            if (!string.IsNullOrWhiteSpace(_userAgent))
                httpClient.DefaultRequestHeaders.UserAgent.TryParseAdd(_userAgent);
        }

        private HttpClient CreateHttpClient()
        {
            var httpClient = new HttpClient(_httpClientHandler.Value, false);

            TrySetUserAgent(httpClient);
            httpClient.Timeout = RequestTimeout > TimeSpan.Zero ? RequestTimeout : System.Threading.Timeout.InfiniteTimeSpan;

            return httpClient;
        }

        // HttpClient.Timeout stops applying once the response headers are in, so a
        // linked token source is needed to keep the body read bounded as well
        private CancellationTokenSource CreateRequestTimeoutTokenSource(CancellationToken token)
        {
            var tokenSource = CancellationTokenSource.CreateLinkedTokenSource(token);

            if (RequestTimeout > TimeSpan.Zero)
                tokenSource.CancelAfter(RequestTimeout);

            return tokenSource;
        }

        private async Task<(MemoryStream Stream, Uri FinalUri)> GetStreamAsync(Uri resource, CancellationToken token)
        {
            using var httpClient = CreateHttpClient();
            using var timeoutTokens = CreateRequestTimeoutTokenSource(token);
            var requestToken = timeoutTokens.Token;

            using var response = await httpClient.GetAsync(resource, HttpCompletionOption.ResponseHeadersRead, requestToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"Cannot GET resource {resource}. StatusCode: {response.StatusCode}");
            }

            if (response.Content.Headers.TryGetValues("Content-Language", out var contentLanguageHeader))
            {
                language = contentLanguageHeader.First();
            }

            if (response.Content.Headers.TryGetValues("Content-Type", out var contentTypeHeader))
            {
                string contentType = contentTypeHeader.First().ToLowerInvariant();

                int charSetIndex = contentType.IndexOf("charset=");

                if (charSetIndex != -1)
                {
                    charset = contentType.Substring(charSetIndex + 8).Trim('"', ' ', '\'');

                    int semicolonIndex = charset.IndexOf(';');
                    if (semicolonIndex != -1)
                        charset = charset.Substring(0, semicolonIndex).Trim();
                }
            }

            // buffer the content so the response (and the underlying connection)
            // can be disposed deterministically, aborting downloads that exceed
            // MaxResponseBytes; bytes are counted after any decompression performed
            // by the handler, since the Content-Length header cannot be trusted
            using var source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            var bytes = await ReadStreamWithLimitAsync(source, MaxResponseBytes, requestToken).ConfigureAwait(false);
            var stream = new MemoryStream(bytes);

            // the request uri reflects any redirect followed by the handler
            return (stream, response.RequestMessage?.RequestUri ?? resource);
        }

        internal async Task<long> GetImageSizeAsync(Uri imageSrc, CancellationToken cancellationToken = default)
        {
            using var httpClient = CreateHttpClient();
            using var timeoutTokens = CreateRequestTimeoutTokenSource(cancellationToken);

            var headRequest = new HttpRequestMessage(HttpMethod.Head, imageSrc);

            using var response = await httpClient.SendAsync(headRequest, HttpCompletionOption.ResponseHeadersRead, timeoutTokens.Token).ConfigureAwait(false);

            long size = 0;

            if (response.IsSuccessStatusCode)
            {
                if (response.Content.Headers.ContentLength is long contentLength)
                {
                    size = contentLength;
                }
            }

            return size;
        }

        internal async Task<(byte[] Bytes, string? ContentType)> GetImageBytesAsync(Uri resource, CancellationToken cancellationToken = default)
        {
            using var httpClient = CreateHttpClient();
            using var timeoutTokens = CreateRequestTimeoutTokenSource(cancellationToken);
            var requestToken = timeoutTokens.Token;

            using var response = await httpClient.GetAsync(resource, HttpCompletionOption.ResponseHeadersRead, requestToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"Cannot GET resource {resource}. StatusCode: {response.StatusCode}");
            }

            var contentType = response.Content.Headers.ContentType?.MediaType;

            // stream the body so that downloads larger than MaxImageBytes can be
            // aborted instead of being buffered whole in memory
            using var source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            var bytes = await ReadStreamWithLimitAsync(source, MaxImageBytes, requestToken).ConfigureAwait(false);

            return (bytes, contentType);
        }

        private static async Task<byte[]> ReadStreamWithLimitAsync(Stream source, long limit, CancellationToken token)
        {
            var memory = new MemoryStream();
            var buffer = new byte[81920];
            int read;

            while ((read = await source.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) > 0)
            {
                memory.Write(buffer, 0, read);

                if (limit > 0 && memory.Length > limit)
                    throw new Exception($"Downloaded content exceeds the limit of {limit} bytes");
            }

            return memory.ToArray();
        }

        private static Regex CreateRegexWithTimeout(string pattern)
        {
            return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled, NodeUtility.RegexMatchTimeout);
        }

        /// <summary>Allow to replace the default regular expressions</summary>
        /// <param name="expression">A RegularExpression indicating the expression to change</param>
        /// <param name="newExpression">A string representing the new option</param> 
        public void ReplaceRegularExpression(RegularExpressions expression, string newExpression)
        {
            switch (expression)
            {
                case RegularExpressions.UnlikelyCandidates:
                    RE_UnlikelyCandidates = CreateRegexWithTimeout(newExpression);
                    break;
                case RegularExpressions.PossibleCandidates:
                    RE_OkMaybeItsACandidate = CreateRegexWithTimeout(newExpression);
                    break;
                case RegularExpressions.Positive:
                    RE_Positive = CreateRegexWithTimeout(newExpression);
                    break;
                case RegularExpressions.Negative:
                    RE_Negative = CreateRegexWithTimeout(newExpression);
                    break;
                case RegularExpressions.Extraneous:
                    RE_Extraneous = CreateRegexWithTimeout(newExpression);
                    break;
                case RegularExpressions.Byline:
                    RE_Byline = CreateRegexWithTimeout(newExpression);
                    break;
                case RegularExpressions.Videos:
                    RE_Videos = CreateRegexWithTimeout(newExpression);
                    break;
                case RegularExpressions.ShareElements:
                    RE_ShareElements = CreateRegexWithTimeout(newExpression);
                    break;
                default:
                    break;
            }
        }

        /// <summary>Allow to add an option to the default regular expressions</summary>
        /// <param name="expression">A RegularExpression indicating the expression to change</param>
        /// <param name="option">A string representing the new option</param>  
        public void AddOptionToRegularExpression(RegularExpressions expression, string option)
        {
            switch (expression)
            {
                case RegularExpressions.UnlikelyCandidates:
                    RE_UnlikelyCandidates = CreateRegexWithTimeout($"{RE_UnlikelyCandidates}|{option}");
                    break;
                case RegularExpressions.PossibleCandidates:
                    RE_OkMaybeItsACandidate = CreateRegexWithTimeout($"{RE_OkMaybeItsACandidate}|{option}");
                    break;
                case RegularExpressions.Positive:
                    RE_Positive = CreateRegexWithTimeout($"{RE_Positive}|{option}");
                    break;
                case RegularExpressions.Negative:
                    RE_Negative = CreateRegexWithTimeout($"{RE_Negative}|{option}");
                    break;
                case RegularExpressions.Extraneous:
                    RE_Extraneous = CreateRegexWithTimeout($"{RE_Extraneous}|{option}");
                    break;
                case RegularExpressions.Byline:
                    RE_Byline = CreateRegexWithTimeout($"{RE_Byline}|{option}");
                    break;
                case RegularExpressions.Videos:
                    string original = RE_Videos.ToString().Substring(0, RE_Videos.ToString().Length - 1);
                    RE_Videos = CreateRegexWithTimeout($"{original}|{option})");
                    break;
                case RegularExpressions.ShareElements:
                    RE_ShareElements = CreateRegexWithTimeout($"(\b|_)(share|sharedaddy|{option})(\b|_)");
                    break;
                default:
                    break;
            }
        }
        /// <summary>Allow to set an user agent</summary>
        /// <param name="userAgent">A string indicating the User Agent used for web requests made by this library</param>
        public Reader SetCustomUserAgent(string? userAgent)
        {
            if (!string.IsNullOrWhiteSpace(userAgent))
            {
                _userAgent = userAgent;
            }
            return this;
        }

        /// <summary>Allow to set a custom HttpClient</summary>
        /// <param name="clientHandler">The new HttpClientHandler for all web requests made by this library</param>
        /// <remarks>
        /// This is process-global state shared by every <c>Reader</c> instance, present and future.
        /// In multi-tenant or long-running processes, prefer passing content directly instead of
        /// relying on per-instance isolation, and restore the previous handler when you are done
        /// (e.g. with try/finally). Note that there is no getter for the current handler, so code
        /// that needs restoration should set its own baseline first.
        /// </remarks>
        public static void SetBaseHttpClientHandler(HttpMessageHandler clientHandler)
        {
            _httpClientHandler = new Lazy<HttpMessageHandler>(() => clientHandler);
        }

        /// <summary>Simple method to safely get the culture of the article</summary>
        private CultureInfo GetArticleCulture()
        {
            if (!string.IsNullOrEmpty(this.language))
            {
                try
                {
                    return new CultureInfo(this.language);
                }
                catch (CultureNotFoundException)
                { }
            }

            return CultureInfo.InvariantCulture;
        }

        /// <summary>Simple method to safely get the value for the article language
        /// from a dictionary with language-based values</summary>
        private int GetValueBasedOnLanguage(Dictionary<string, int> values, int defaultValue)
        {
            var culture = GetArticleCulture();

            var value = values.FirstOrDefault(x => culture.EnglishName.StartsWith(x.Key, StringComparison.Ordinal));

            return value.Value > 0 ? value.Value : values.GetOrDefault("Default", defaultValue);
        }

        /// <summary>Simple method to safely get minimum content length based on language</summary>        
        private int GetMinContentLengthBasedOnLanguage() => GetValueBasedOnLanguage(MinContentLengthReadearable, 140);

        /// <summary>Simple method to safely get the character threshold based on language</summary>
        private int GetCharThresholdBasedOnLanguage() => GetValueBasedOnLanguage(CharThreshold, 500);

        /// <summary>Simple method to safely get the paragraph threshold based on language</summary>
        private int GetParagraphThresholdBasedOnLanguage() => GetValueBasedOnLanguage(ParagraphThreshold, 25);

        /// The following methods implement the standard dispose pattern
        ~Reader() => Dispose(false);

        /// <summary>Protected implementation of Dispose pattern.</summary>
        protected virtual void Dispose(bool disposing)
        {
            if (!disposedValue)
            {
                if (disposing)
                {
                    doc?.Dispose();
                    streamInput?.Dispose();
                }

                disposedValue = true;
            }
        }

        /// <summary>Public implementation of Dispose pattern callable by consumers.</summary> 
        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }
    }
}
