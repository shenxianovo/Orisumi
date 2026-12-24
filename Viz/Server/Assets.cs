using System.Text.RegularExpressions;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Microsoft.Net.Http.Headers;

namespace Orisumi.Viz;

internal static class Assets
{
    // Only Vite's content-addressed assets survive a deployment. HTML and API responses stay no-store.
    internal static bool HasHash(string? path) =>
        path is not null && Regex.IsMatch(path, @"^/assets/[\w.-]+-[\w-]{8}\.(js|css|glb|woff2|wav)\z");

    internal static bool AcceptsBrotli(HttpRequest request) =>
        request.GetTypedHeaders().AcceptEncoding?.Any(e => e.Value.Equals("br", StringComparison.OrdinalIgnoreCase)
            && (e.Quality ?? 1) > 0) == true;

    public static void UseVizFiles(this IApplicationBuilder app, IFileProvider files)
    {
        var types = new FileExtensionContentTypeProvider();
        types.Mappings[".glb"] = "model/gltf-binary";
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            var path = request.Path.Value;
            if ((HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) && HasHash(path)
                && AcceptsBrotli(request) && types.TryGetContentType(path!, out var type)
                && files.GetFileInfo(path + ".br") is { Exists: true, PhysicalPath: { } compressed } file)
            {
                Cache(context.Response);
                context.Response.Headers.ContentEncoding = "br";
                var tag = new EntityTagHeaderValue($"\"{file.LastModified.UtcTicks:x}-{file.Length:x}-br\"");
                await Results.File(compressed, type, lastModified: file.LastModified, entityTag: tag).ExecuteAsync(context);
                return;
            }
            await next(context);
        });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = files,
            ContentTypeProvider = types,
            OnPrepareResponse = ctx =>
            {
                if (HasHash(ctx.Context.Request.Path.Value)) Cache(ctx.Context.Response);
            },
        });
    }

    private static void Cache(HttpResponse response)
    {
        response.Headers.CacheControl = "private, max-age=31536000, immutable";
        response.Headers.Vary = "Accept-Encoding";
    }
}
