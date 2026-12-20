# Changelog
All notable changes to this project will be documented in this file.

## 0.13.0 - 2026/12/20

Security hardening and performance work for processing untrusted documents. See the updated [SECURITY.md](SECURITY.md) for the new guidance on the three usage patterns.

New `Reader` settings:

- `MaxTreeDepth` (default 512) — elements deeper than this are moved up as siblings, matching how browsers bound nesting; set to 0 to disable
- `MaxInputChars` (default 20,000,000) — inputs larger than this abort before parsing; set to 0 to disable
- `MaxResponseBytes` (default 20,000,000) — document downloads larger than this are aborted; set to 0 to disable
- `MaxImageBytes` (default 20,000,000) — caps a single image download in `ConvertImagesToDataUriAsync`; set to 0 to disable
- `MaxImagesToProbe` (default 0, i.e. no limit) — caps the number of image URLs `GetImagesAsync` will request
- `RequestTimeout` (default 100 s) — now also bounds reading the response body, so slow-drip responses fail instead of hanging forever
- `StripInvisibleCharacters` (default true) — strips bidi controls, Unicode tag characters and other invisible characters used for content smuggling from `TextContent` and the metadata properties; the HTML `Content` is never altered

Behavior changes:

- Deferred parsing: the `Reader(uri, text)` and `Reader(uri, stream)` constructors no longer parse immediately — parsing happens on the first `GetArticle`/`GetArticleAsync` call. Properties set on the `Reader` (e.g. `PreCleanPage`, the new limits) now apply on those paths too, and parser failures produce an error article (`Errors` populated, `Completed`/`IsReadable` false) instead of escaping the constructor
- `MaxElemsToParse` now defaults to 100,000 (was 0 = unlimited) and is enforced again after `<noscript>` images are unwrapped
- `ConvertImagesToDataUriAsync` streams downloads and requires an image Content-Type from a fixed allowlist (the MIME type is no longer guessed from the URL extension); non-image responses are no longer embedded
- Credentials embedded in the page URL (`user:password@host`) are no longer copied into absolutized links written to `Content`
- The shared default HTTP handler no longer accepts cookies (`UseCookies = false`): cookies set while fetching one document are no longer sent when fetching another — this prevents cross-tenant cookie leakage in shared processes
- `GetImagesAsync`/`ConvertImagesToDataUriAsync` accept a `CancellationToken`
- Cancellation is now checked throughout the parse pipeline, not only during the network fetch

Bug fixes:

- Attacker-supplied `readability-score`/`datatable` attributes can no longer crash the parse or steer article selection: readability state moved out of DOM attributes into a per-parse side table, as upstream readability.js does
- Deeply-nested documents (e.g. ~50k elements) no longer cause a stack overflow: depth beyond `MaxTreeDepth` is flattened and AngleSharp parsing itself is verified non-recursive
- Documents exceeding `MaxElemsToParse` after `<noscript>` unwrapping are now rejected (the limit was previously bypassed by that step)
- Malformed charset declarations in the HTTP header now fall back to UTF-8 on the forced-encoding path too, instead of aborting the parse
- Malformed `hreflang` attributes are skipped instead of aborting the parse
- JSON-LD: `@context` objects are now matched on the `@vocab` keyword (previously a wrong key meant object contexts never matched — affected pages may now gain metadata), and `@type` arrays no longer throw
- An invalid configured `UserAgent` no longer throws
- `readability-score` values are no longer written into the DOM during parsing (also removes per-node double/string round-trips)
- Fixed issue #78, title cleanup regexes never matched, so titles with separators were returned unchanged (thanks to [Mathew Newman](https://github.com/Thenewmanator15))
- Fixed issue #79, readability score was overwritten instead of accumulated when zero or negative, losing negative penalties (thanks to [Mathew Newman](https://github.com/Thenewmanator15))
- Fixed issue #80, invalid URL date segments (month 00 or 13, year 0000, day 00) threw ArgumentOutOfRangeException and the article was lost (thanks to [Mathew Newman](https://github.com/Thenewmanator15))
- Fixed issue #81, list ratio in conditional cleaning used integer division, so mostly-list blocks were incorrectly removed (thanks to [Mathew Newman](https://github.com/Thenewmanator15))
- List items left without any content by the cleaning passes no longer survive as empty bullets, and lists left without any item with content are removed entirely; content inside data tables is exempt, as for the other cleaning passes (inspired by mozilla/readability issue #995)

We also included fixes proposed from contributors upstream, but not yet merged in Readability. This is because upstream has become a bit slow in maintaining the project:

- Paragraphs are no longer split around the inline elements `<s>`, `<bdi>` and `<u>`, now recognized as phrasing content (ported from mozilla/readability PR #1011, thanks to [SAY-5](https://github.com/SAY-5))
- Paragraphs containing only a `<video>` are no longer removed as empty (ported from mozilla/readability PR #1041, thanks to [ahmednajaf](https://github.com/ahmednajaf))
- Tables are no longer removed as unlikely candidates because of their own class names, e.g. Wikipedia's `plainrowheaders` matching `header` (ported from mozilla/readability PR #1038, thanks to [axchadxs](https://github.com/axchadxs))
- Title prefix removal no longer corrupts prefixes containing a hyphen, e.g. `Wi-Fi Guide | Site Name` (ported from mozilla/readability PR #1033, thanks to [kwy404](https://github.com/kwy404))
- Tailwind-style `overflow-hidden` utility classes no longer attract the negative class weight on legitimately visible content (ported from mozilla/readability PR #1042, thanks to [ahmednajaf](https://github.com/ahmednajaf))
- Wikipedia section headings survive again: the `[edit]` links inside heading wrappers (`mw-editsection`) are stripped before cleaning, so headings are no longer misjudged as link-heavy blocks (ported from mozilla/readability PR #987, thanks to [rabumaabraham](https://github.com/rabumaabraham))
- Data tables are kept whole when one of their row containers is picked as the top candidate or appended as a sibling, and table rows/cells left outside any table are converted to valid `div`/`p` markup instead of invalid orphans browsers would silently drop (ported from mozilla/readability PR #1045, thanks to [mnaoumov](https://github.com/mnaoumov))

Performance:

- `TextSimilarity` is now O(a+b) instead of O(a·b)
- `TextContent`/inner-text values are computed once per node per cleaning pass instead of being re-materialized in loops
- Live `IHtmlCollection` snapshots are taken before DOM mutation in `ReplaceBrs`, `RemoveNodes`, `UnwrapNoscriptImages` and `FixRelativeUris`
- `MarkDataTables` uses one subtree walk per table instead of ~7
- `GrabArticle` no longer leaves an orphaned serialization task running after a cancelled wait
- Reduced allocations: unguarded `LoggerDelegate` string interpolations are guarded, the internal error list is only built when logging

Regex hardening:

- All regular expressions now run with a match timeout; a pattern that would have run quadratically on hostile input fails the affected parse and records a `RegexMatchTimeoutException` in `Errors`
- The patterns most exposed to quadratic backtracking were rewritten without regex: srcset splitting, whitespace-only-paragraph removal, meta name/property matching, and several small checks — verified equivalent to the previous regexes over ~950K harvested and generated inputs


## 0.12.0 - 2026/12/13
- Added an optional `cancellationToken` parameter to `GetImagesAsync`
- Fixed bug in recognition of hidden elements via `display`/`visibility` style declarations (comparison is now case-insensitive and values with `!important` are handled)
- Fixed bugs in parsing of JSON-LD metadata: `author` can now be a string or an array of strings/objects, `image` can be an object with a `url` property, fixed crash reading `datePublished`
- Fixed handling of invalid or malformed charset declared in the HTTP header (invalid charsets now fall back to UTF-8)
- Added support for legacy encodings (e.g., windows-1252) on .NET Core/.NET 5+
- Relative URIs in the article are now resolved using the final URI after redirects
- Fixed crash when handling images with invalid `src` URIs
- Improved check for base64 image data URIs
- `PublicationDate` is no longer set to `DateTime.MinValue` when no publication date is found
- Added reading speed data for Korean (issue #72)
- Changed `CharThreshold` and `ParagraphThreshold` to dictionaries with language-based values, like `MinContentLengthReadearable` (breaking change); added language-specific defaults for Chinese, Japanese and Korean to all three settings (issue #72)
- No updates of Readability since last time


## 0.11.1 - 2026/07/25
- Fixed bug in handling of base64 encoding of images (thanks to [Olivier Duhart](https://github.com/b3b00))
- Update AngleSharp and other dependencies because of vulnerabilities
- No updates of Readability since last time

## 0.11.0 - 2025/12/12
- Added fixes from latest updates of Readability up until November 2025
- Improve paragraph wrapping
- Update AngleSharp dependency and solve issues related to change dependency resolution from .NET 7.0 
- Fixed issue #70, crash when AngleSharp updated to 1.3.0 or later (thanks to [Michael Chudinow](https://github.com/mchudinov))
- Partial fix for issue #69, long time to parse some large pages (thanks to [Clay Lenhart](https://github.com/xclayl))
- Added support for CancellationToken (issue #71) (thanks to [Clay Lenhart](https://github.com/xclayl))

## 0.10.2 - 2025/09/13
- Fixed issue #68, crash when uri in link tag is relative (thanks to [yandrapragada](https://github.com/yandrapragada))

## 0.10.1 - 2025/08/24
- Fixed performance issue in `ConvertToPlaintext` when dealing with large inputs (thanks to [Clay Lenhart](https://github.com/xclayl))
- Added fixes from latest updates of Readability up until August 2025
- Parsing of JSON-LD element can now handle arrays
- Improve handling of titles with separators
- Keep Bilibili videos and mathjax

## 0.10.0 - 2025/02/02
- Added fixes from latest updates of Readability up until January 2025
- Improved checking and assignment of byline
- Improved parsing of JSON-LD element
- Keep OL and UL tags in lists
- Added support for automatic language identification

## 0.9.6 - 2024/10/09
- Added fixes from latest updates of Readability up until August 2024
- Allow option to modify link density value
- Small performance improvements
- Fix issue #64, by reducing value of comments containers in different languages (Dutch, Spanish, French)  (thanks to [PeterHagen](https://github.com/PeterHagen))
- Added support for finding articles in alternative languages (thanks to [Andrea Bondanini](https://github.com/AndreBonda))
- Fixed vulnerability by updating dependency System.Text.Json to 8.0.5
- Update dependency AngleSharp to 1.1.2

## 0.9.5 - 2024/06/02
- Added fixes from latest updates of Readability up until May 2024
- Fix parsing of JSON-LD element
- Add support for Parsely metadata
- Ensure short links of legitimate contents are preserved
- Make sure elements are not deleted if they contain a data table
- Fix issue #60, unexpected exception thrown for forbidden content (thanks to [doggy8088 ](https://github.com/doggy8088))
- Added performance improvements suggested to conversion to plain text (thanks to [malv007](https://github.com/malv007))

## 0.9.4 - 2023/08/27
- Fixed issue #58, data URIs in IMG SRC not preserved, treated as relative URL (thanks to [Acidus](https://github.com/acidus99))
- Added fixes from latest updates of Readability up until August 2023
- Expanded comma detection to non-Latin commas

## 0.9.3 - 2023/04/15
- Fix issue #55, error when parsing certain urls for date detection (thanks to [Ian Smirlis](https://github.com/iansmirlis))
- Fix issue #56, error Readability.CleanTitle() should properly escape string variable siteName with Regex.Escape() before it's applied  (thanks to [Ian Smirlis](https://github.com/iansmirlis))

## 0.9.2 - 2023/02/05
- Added fixes from latest updates of Readability up until January 2023
- Allow lists of images to remain
- Fix articles showing cookie information in reader mode
- Fix bug in TextSimilarity method
- Fix issue #53, error when parsing certain Style attributes (thanks to [Ian Smirlis](https://github.com/iansmirlis))
- Fix issue #54, error when cleaning certain invalid attributes name (thanks to [Ian Smirlis](https://github.com/iansmirlis))
- Add settings AncestorsDepth and ParagraphThreshold to customize algorithm

## 0.9.1 - 2022/10/23
- Fixed memory leaks (thanks to [Joshua Waring](https://github.com/Joshhua5))

## 0.9.0 - 2022/08/28
- Improved recognition of visibility in style attribute (thanks to [Sander Schutten](https://github.com/sschutten))
- Added use of suggested encoding/charset set in the response header. Added setting to force the encoding/charset, thus overcoming the AngleSharp heuristics, that could ignore the setting (thanks to [marhyno](https://github.com/marhyno))
- Changed setting MinContentLengthReaderable from simple integer field to Dictionary with language-based keys (thanks to [Ivan Icin](https://github.com/ivanicin))
- Fixes issue #45, error when parsing articles with noscript tag in head (thanks to [Ward Boumans](https://github.com/wardboumans))

## 0.8.1 - 2022/06/29
- Fixes issue #41, SmartReader.UriExtensions.ToAbsoluteURI throws exception when uriToCheck = "" (Thanks to [mininmaxim](https://github.com/mininmaxim))
- Parse other JSON-LD elements if the first one is not of a recognized type
- Updated IsProbablyReaderable to also check article tags
- Added fixes from latest updates of Readability up until June 2022
- Fixes issue #42, Angle Sharp parsing xml attributes (Thanks to [prestonkell](https://github.com/prestonkell))

## 0.8.0 - 2021/10/21
- Huge thanks to  [Jason Nelson](https://github.com/iamcarbon) for big improvements in optimizing and updating the quality of the code to the latest C# best practices
- Improved code quality (thanks to [Jason Nelson](https://github.com/iamcarbon))
- Updated to support .NET Standard 2.1 (thanks to [Jason Nelson](https://github.com/iamcarbon))
- Improved performance (thanks to [Jason Nelson](https://github.com/iamcarbon))
- Added settings for determining whether the document contains an article, before attempting to do so
- Improvements to header and title detection
- Improvements to handling of link density and added support for hash links
- Added improvements from latest updates of Readability up until April 2021 
- Updated Demo project to .NET 5
- Removed MimeMappings dependency

## 0.7.5 - 2020/10/31
- Fix bug Reader throws DivideByZeroException when articleTitle is empty (Thanks to [DanielEgbers](https://github.com/DanielEgbers))
- Added improvements from latest updates of Readability
- Added functionality to unwrap images that are meant to be lazy loaded
- Remove nodes with role complementary
- Fix lazy-loaded images not visibile in Kinja sites
- Added function to serialize HTML content in article
- Added support to look up metadata in JSON-LD object
- Improved byline parsing

## 0.7.4 - 2020/09/07
- Fixes [issue #22](https://github.com/Strumenta/SmartReader/issues/22), bug regarding disposal of HttpClient (Thanks to [MaratPavlov](https://github.com/MaratPavlov))

## 0.7.3 - 2020/09/05
- Fixes [issue #20](https://github.com/Strumenta/SmartReader/issues/20), bug regarding multi-thread use (Thanks to [theolivenbaum](https://github.com/theolivenbaum))
- Improved efficiency of Regex use (Thanks to [theolivenbaum](https://github.com/theolivenbaum))

## 0.7.2 - 2020/05/09
- Improved documentation 
- Now we pass to the LoggerDelegate also the original body of source during Debug
- Fixed visibility of internal methods
- Moved RegularExpressions enum outside of the Reader class for consistency
- Updated demo application
- Updated dependencies of console example application
- Updated AngleSharp dependency to 0.13. This should also fix [issue #18](https://github.com/Strumenta/SmartReader/issues/18)

## 0.7.1 - 2020/03/08
- Added Readability update to preserve children when removing javascript: links
- Added Readability update to add exception to probably readable for Wikimedia Math images
- Added function to download images using the data URI scheme
- Added function to use a custom HttpClient
- Improved extraction of text content

## 0.7.0 - 2019/10/29
- Added Readability update to fix missing Wikipedia content
- Added Readability update to remove aria-hidden nodes
- Added Readability update of adding 'content' as an indicator of readable content
- Applied remaining suggestion in [issue #6](https://github.com/Strumenta/SmartReader/issues/6)
- Improved organization of code
- Merged pull-request #12 for dealing with problems when retrieving content (Thanks to [LatisVlad](https://github.com/latisvlad))
- Improved testing

## 0.6.3 - 2019/08/18
- Fixed [issue #11](https://github.com/Strumenta/SmartReader/issues/11)

## 0.6.2 - 2019/05/25
- Fixed [issue #9](https://github.com/Strumenta/SmartReader/issues/9)
- Added Readability update to transform lazy images
- Added Readability update regarding share elements

## 0.6.1 - 2019/04/20
- Fixed bug in dependency listing for the nuget package

## 0.6.0 - 2019/04/20
- Updated AngleSharp dependency. Now the minimum version is .NETStandard 2.0 (this is because of AngleSharp.Css)
- Added improvements from latest updates of Readability
- Fixed bug for property recognition
- Changed minimum time to read from 0 to 1 minute
- Improved tests

## 0.5.2 - 2019/01/12
- Added metadata for site name
- Fixed bugs for recognition of title and author metadata
- Added improvements from latest updates of Readability
- Improved documentation

## 0.5.1 - 2018/08/27
- Added support for custom operations before processing
- Added fix to preserve CSS classes when removing a DIV with only one P
- Improved testing
- Added improvements from August updates of Readability

## 0.5.0 - 2018/08/13
- Added support for custom operations (Thanks to [Gábor Gergely](https://github.com/kodfodrasz)
- Added support to modify regular expressions used to determine what is part of the article and what is discarded (Thanks to [Gábor Gergely](https://github.com/kodfodrasz)
- Added improvements from latest updates of Readability

## 0.4.0 - 2018/04/01
- Fixed [issue #7](https://github.com/Strumenta/SmartReader/issues/7)
- Added support to attribute xml:lang for language detection (Thanks to [Gábor Gergely](https://github.com/kodfodrasz))
- Added new test pages for language detection
- Added improvements from March updates of Readability

## 0.3.1 - 2018/03/03
- Fixed [issue #5](https://github.com/Strumenta/SmartReader/issues/5)
- Added improvements from February updates of Readability
- Added new test page
- Fixed comparison bugs in readability scores

## 0.3.0 - 2018/02/17 
- Cleanup of the code and naming issues (Thanks to [jamie-lord](https://github.com/jamie-lord))
- Improved testing
- Added improvement from January update of Readability
- Fixed bug for the detection of the readability of article
- Fixed bug for the fixing of relative URIs
- Fixed bug in elimination of certain nodes
- Added detection of featured image and images found in the article

## 0.2.0 - 2018/01/15
- Added improvements from December updates of Readability
- Solved [issue #2](https://github.com/Strumenta/SmartReader/issues/2) (Thanks to [Yasindn](https://github.com/yasindn))
- Breaking Changes to the API method names to improve clarity and solve issue #2. The Parse() method is now private, so if you were using it, now instead you should use the GetArticle/GetArticleAsync method. If you were using the ParseArticle method you can keep using it or choose the async version: ParseArticleAsync.
- Merged pull-request #3 for the caching of HttpClient (Thanks to [DanRigby](https://github.com/DanRigby))

## 0.1.3 - 2017/11/27
- Added improvements from November updates of Readability
- Added reading of itemprop properties for metadata extraction
- Integrated tests from Readability

## 0.1.2 - 2017/10/17

- Improved the accuracy of the calculation for reading time

## 0.1.1 - 2017/09/26

- Release based on September updates of Readability.

## 0.1.0 - 2017/08/09

- Initial release, based on a February release of Readability.