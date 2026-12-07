using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.JellyfinShare.Web;

/// <summary>
/// Installs <see cref="WebClientInjectionMiddleware"/> ahead of Jellyfin's own pipeline.
/// </summary>
public sealed class WebClientInjectionStartupFilter : IStartupFilter
{
    /// <inheritdoc />
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            app.UseMiddleware<WebClientInjectionMiddleware>();
            next(app);
        };
    }
}

/// <summary>
/// Adds the sharing client's script tag to Jellyfin Web's index.html as it is served, without changing files on disk.
/// </summary>
/// <remarks>
/// Runs before Jellyfin maps its base URL, so request paths still include it. Works alongside the File
/// Transformation plugin: neither middleware ever sees a compressed body, whichever runs first.
/// </remarks>
public sealed class WebClientInjectionMiddleware
{
    /// <summary>
    /// Where Jellyfin Web loads the client from: the plugin's /JellyfinShare/client.js, relative to
    /// {base URL}/web/ so that a Jellyfin base URL is kept. index.html has no &lt;base&gt; element.
    /// </summary>
    public const string ClientScriptPath = "../JellyfinShare/client.js";

    private const string ScriptTag = "<script defer src=\"" + ClientScriptPath + "\"></script>";

    private readonly RequestDelegate _next;

    /// <summary>
    /// Initializes a new instance of the <see cref="WebClientInjectionMiddleware"/> class.
    /// </summary>
    /// <param name="next">The next middleware.</param>
    public WebClientInjectionMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    /// <summary>
    /// Serves index.html with the script tag added, and passes every other request through.
    /// </summary>
    /// <param name="context">The request.</param>
    /// <param name="logger">Logger for injection failures.</param>
    /// <returns>A task that completes with the response.</returns>
    public async Task InvokeAsync(HttpContext context, ILogger<WebClientInjectionMiddleware> logger)
    {
        if (!IsIndexRequest(context.Request) || Plugin.Instance?.Configuration.InjectWebClient != true)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        // Ask for the full, uncompressed file. Conditional and range requests would return 304 or 206 for the
        // original file, whose validators do not describe the modified page.
        var headers = context.Request.Headers;
        headers.Remove(HeaderNames.AcceptEncoding);
        headers.Remove(HeaderNames.IfNoneMatch);
        headers.Remove(HeaderNames.IfModifiedSince);
        headers.Remove(HeaderNames.Range);
        headers.Remove(HeaderNames.IfRange);

        var originalBody = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await _next(context).ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = originalBody;
        }

        var content = buffer.ToArray();
        var response = context.Response;
        if (response.StatusCode == StatusCodes.Status200OK
            && response.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true
            && !response.Headers.ContainsKey(HeaderNames.ContentEncoding))
        {
            try
            {
                content = Inject(content);
                response.Headers.Remove(HeaderNames.ETag);
                response.Headers.Remove(HeaderNames.LastModified);
                response.Headers.Remove(HeaderNames.AcceptRanges);
                response.Headers.CacheControl = "no-cache";
            }
            catch (DecoderFallbackException ex)
            {
                logger.LogWarning(ex, "Jellyfin Share: index.html is not valid UTF-8; serving it without the sharing client");
            }
        }

        response.ContentLength = content.Length;
        await originalBody.WriteAsync(content, context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>
    /// Adds the script tag before the closing body tag, unless the page already has it. Other ways of loading
    /// the client (a loader script, a patched index.html) are harmless: the client ignores a second copy.
    /// </summary>
    /// <param name="html">The page as UTF-8 bytes.</param>
    /// <returns>The page with the tag, or unchanged.</returns>
    internal static byte[] Inject(byte[] html)
    {
        var text = new UTF8Encoding(false, true).GetString(html);
        if (text.Contains("src=\"" + ClientScriptPath + "\"", StringComparison.Ordinal))
        {
            return html;
        }

        var end = text.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        return end < 0 ? html : Encoding.UTF8.GetBytes(text.Insert(end, ScriptTag));
    }

    private static bool IsIndexRequest(HttpRequest request)
    {
        if (!HttpMethods.IsGet(request.Method))
        {
            return false;
        }

        // The path still carries Jellyfin's base URL, if one is set.
        var path = request.Path.Value;
        return path is not null
            && (path.EndsWith("/web/", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase));
    }
}
