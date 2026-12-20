# Security Considerations

The library uses standard methods provided by the .NET platform to retrieve HTML content, if you ask the library to retrieve it directly. It uses AngleSharp, a well-tested library, to handle HTML. It does not execute any operation based on the content of the input (e.g. launching a script), it just reads it and performs analysis on the content.

This means that the added security risks of using SmartReader are fairly limited. However, as any software, there are things to keep in mind to use it safely. This is especially important if you display any content to the public or run the library inside a shared/server process.

## The three usage patterns

Most security decisions depend on *how* you use the library. There are three typical patterns, with different trust boundaries.

### 1. Fetching pages directly — `Reader(url)`

When you hand SmartReader a URL, **it fetches whatever that URL points to**. There is no built-in protection against server-side request forgery: a URL like `http://169.254.169.254/`, `http://localhost:8080/` or a `file:` URI will be requested like any other. SSRF prevention is the caller's responsibility — validate the scheme and resolved address before constructing the `Reader`, or install a guarding `HttpMessageHandler` with `Reader.SetBaseHttpClientHandler` that re-checks every request (including after redirects). The WebDemo project contains `SafeFetchHandler`, a canonical implementation of such a guard.

`MaxResponseBytes` and `RequestTimeout` bound the size and duration of each fetch (including a slow-drip response body) and are enabled by default.

### 2. Parsing HTML you supplied — `Reader(uri, text)` / `ParseArticle`

Even when you fetch the page yourself and only use SmartReader to extract the article, the **input is still attacker-controlled markup**. `MaxInputChars`, `MaxElemsToParse` and `MaxTreeDepth` bound the parse itself; all regular expressions run with a match timeout; failures surface as error articles in `Errors` rather than process crashes.

> **Important:** the image methods are a partial exception. `GetImagesAsync` and `ConvertImagesToDataUriAsync` fetch URLs *chosen by the page author inside the markup you supplied* — the parse path does not shield you from this. `ConvertImagesToDataUriAsync` additionally inlines each response body as base64 into `Content`. Install a guarded handler via `SetBaseHttpClientHandler` before calling these methods on untrusted documents, bound them with `MaxImagesToProbe`/`MaxImageBytes`/`RequestTimeout`, or avoid them entirely.

### 3. Feeding the output to an LLM or another text consumer

Everything in the `Article` — `Title`, `Byline`, `Excerpt`, `SiteName`, `FeaturedImage`, `Content`, `TextContent`, `AlternativeLanguageUris` — is **attacker-authored text**, and the attacker also influences which part of the page is selected as "the article". If you embed extracted text in LLM prompts or RAG pipelines:

- delimit it clearly and **never place it in the system role** — extracted text may contain prompt-injection payloads;
- `StripInvisibleCharacters` (on by default) removes bidi controls, Unicode tag characters and similar content-smuggling characters from the text outputs — keep it on unless you have a reason not to;
- `IsProbablyVisible` filters `display`/`visibility`/`hidden`/`aria-hidden` hiding, but it is a heuristic, not a guarantee: CSS-based hiding (`font-size:0`, `opacity:0`, off-screen positioning, `sr-only` classes) still passes through.

## Security of Untrusted Input

**SmartReader does not perform any security check on the input and does not sanitize its output.** `Article.Content` is a content-extraction result, not a sanitized result: attacker-controlled markup can survive in it, including inline event handlers (`onclick`, `onerror`, …), dangerous URI schemes (`data:`, `vbscript:`, `file:`) in media `src`/`poster`/`srcset` and in `AlternativeLanguageUris`, `iframe`/`object`/`embed` elements kept by the loose embedded-video check, `<form>` actions, SVG `xlink:href`, and `<meta http-equiv="refresh">`.

If you display content to the user or the public, it is your responsibility to make sure that nothing bad happens. The Readability team suggests using a sanitizer library; on .NET you could use the [HTML Sanitizer](https://github.com/mganss/HtmlSanitizer) library. They also recommend [CSP](https://developer.mozilla.org/en-US/docs/Web/HTTP/CSP) on your website to add further defense-in-depth restrictions to what the resulting content can do.

If your application legitimately needs offline/EPUB images, configure the sanitizer to keep `data:`/`blob:` on `img` `src`/`srcset` — but that is a per-application decision, not a default.

## Process-global configuration (multi-tenant warning)

`Article.Serializer`, `Article.Converter`, `Article.LanguageIdentification`, `Article.CreateSummary` and `Reader.SetBaseHttpClientHandler` are **process-global**: one component setting them affects every other component parsing other documents, including other tenants' content. In shared processes (CMS plugins, multi-tenant services):

- set them once at startup, or
- wrap temporary overrides in a `try`/`finally` that restores the previous value (this is the pattern the test suite uses).

The shared default HTTP handler disables cookies (`UseCookies = false`), so cookies set while fetching one document are not sent while fetching another. If you replace the handler globally, the replacement applies process-wide — prefer per-purpose handlers and restore the previous one promptly.

## Security of Embedding Images with Data URI Scheme

The library can optionally download and embed images into the HTML content, using the Data URI Scheme.

There are no [known risks](https://github.com/mganss/HtmlSanitizer/issues/187#issuecomment-536270416) in using the Data URI Scheme specifically in img tags, with modern browsers. There are risks in using Data URI in other contexts. Follow the link for a discussion on the issue.

Note that this feature performs network requests to attacker-chosen URLs — see pattern 2 above. `ConvertImagesToDataUriAsync` requires a Content-Type from a fixed image allowlist and aborts past `MaxImageBytes`, but SSRF protection remains the caller's responsibility.

## Reporting

If you believe you have found a security vulnerability in SmartReader, please report it privately — e.g. via GitHub's [private vulnerability reporting](https://github.com/Strumenta/SmartReader/security/advisories/new) — rather than opening a public issue.
