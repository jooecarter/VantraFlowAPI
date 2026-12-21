namespace VantraFlow.Api.Shared;

/// <summary>
/// The browser origins the Flow app (SPA) runs on, which CORS lets call this API: <c>Cors:AllowedOrigins</c> plus
/// <c>App:BaseUrl</c>, the app's own address, so moving the app to a new domain only needs BaseUrl set (and
/// an App Service list that sets some indexes of AllowedOrigins doesn't drop the others' defaults). Only absolute
/// http(s) origins count, without a trailing slash; with none configured, the local dev app.
/// </summary>
public static class BrowserOrigins
{
    public static string[] From(IConfiguration config)
    {
        var listed = config.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
        var all = listed.Append(config["App:BaseUrl"] ?? "")
            .Select(Normalise)
            .Where(o => o is not null)
            .Select(o => o!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return all.Length > 0 ? all : ["http://localhost:5195"];
    }

    private static string? Normalise(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || !Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var u)) return null;
        if (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp) return null;
        return u.GetLeftPart(UriPartial.Authority);
    }
}
