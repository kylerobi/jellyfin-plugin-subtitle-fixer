using System.Text;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubtitleTimingFix.Services;

/// <summary>Puts <see cref="WebHook"/> in front of Jellyfin's own request pipeline.</summary>
public class WebHookStartupFilter(WebHook hook) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use((context, nextStep) => hook.InvokeAsync(context, nextStep));
        next(app);
    };
}

/// <summary>
/// Adds the plugin's script to the web client's page as Jellyfin serves it, so nothing in the web client's files is changed.
/// </summary>
public class WebHook(IServerConfigurationManager serverConfig, ILogger<WebHook> logger)
{
    private const string Marker = "data-subtitle-timing-fix";
    private static readonly string Version = typeof(WebHook).Assembly.GetName().Version?.ToString() ?? "1";

    private string BaseUrl
    {
        get
        {
            var b = (((NetworkConfiguration)serverConfig.GetConfiguration("network")).BaseUrl ?? string.Empty).Trim().TrimEnd('/');
            return b.Length == 0 || b.StartsWith('/') ? b : "/" + b;
        }
    }

    public async Task InvokeAsync(HttpContext context, Func<Task> next)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        if (!(HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
            || !(path.EndsWith("/web/", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase)))
        {
            await next().ConfigureAwait(false);
            return;
        }

        // Ask for the plain file so it can be edited: no compression, no 304, no ranges.
        var headers = context.Request.Headers;
        headers.Remove("Accept-Encoding");
        headers.Remove("If-None-Match");
        headers.Remove("If-Modified-Since");
        headers.Remove("Range");

        var original = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await next().ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = original;
        }

        var bytes = buffer.ToArray();
        if (context.Response.StatusCode == StatusCodes.Status200OK && context.Response.Headers.ContentEncoding.Count == 0)
        {
            try
            {
                if (AddScript(bytes) is { } edited)
                {
                    bytes = edited;
                    context.Response.Headers.ETag = default;
                    context.Response.Headers.LastModified = default;
                    context.Response.Headers.CacheControl = "no-cache";
                }
            }
            catch (Exception ex)
            {
                // Never break the web client because of this plugin.
                logger.LogError(ex, "Subtitle Timing Fix couldn't add its script to the web client");
            }
        }

        if (bytes.Length > 0)
        {
            context.Response.ContentLength = bytes.Length;
            if (!HttpMethods.IsHead(context.Request.Method))
            {
                await original.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
            }
        }
    }

    private byte[]? AddScript(byte[] bytes)
    {
        var html = Encoding.UTF8.GetString(bytes);
        var at = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        if (at < 0 || html.Contains(Marker, StringComparison.Ordinal))
        {
            return null;
        }

        return Encoding.UTF8.GetBytes(html.Insert(at, $"<script defer {Marker} src=\"{BaseUrl}/SubtitleTimingFix/client.js?v={Version}\"></script>"));
    }
}
