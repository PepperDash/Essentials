namespace PepperDash.Essentials.Touchpanel;

/// <summary>
/// Adds an app route to a Mobile Control app URL.
/// </summary>
public static class AppUrlPath
{
    /// <summary>
    /// Inserts <paramref name="path"/> after the URL's path and before its query string, so
    /// <c>http://host:port/mc/app?token=abc</c> with <c>/techPin</c> gives
    /// <c>http://host:port/mc/app/techPin?token=abc</c>. Leading and trailing slashes on the path are ignored.
    /// </summary>
    /// <param name="url">The app URL, with or without a query string.</param>
    /// <param name="path">The app route. Null, empty or "/" leaves the URL unchanged.</param>
    /// <returns>The URL with the path inserted.</returns>
    public static string Insert(string url, string path)
    {
        if (string.IsNullOrEmpty(url) || string.IsNullOrWhiteSpace(path))
        {
            return url;
        }

        var trimmedPath = path.Trim().Trim('/');

        if (trimmedPath.Length == 0)
        {
            return url;
        }

        var queryIndex = url.IndexOf('?');
        var basePart = queryIndex < 0 ? url : url.Substring(0, queryIndex);
        var query = queryIndex < 0 ? string.Empty : url.Substring(queryIndex);

        return $"{basePart.TrimEnd('/')}/{trimmedPath}{query}";
    }
}
