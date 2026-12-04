namespace StrataRec.Core.Bindings;

/// <summary>A binding's <c>endpoint</c> setting: the URL of an HTTP service.</summary>
public static class HttpEndpoint
{
    /// <summary>
    /// Checks <paramref name="endpoint"/>: an absolute <c>http://</c> or <c>https://</c> URL with no user name, query
    /// or fragment (a credential is a header from the host's secret store, never part of the endpoint), and with no path
    /// unless <paramref name="path"/>.
    /// </summary>
    /// <param name="example">How to write it, ending the hint of every error.</param>
    /// <exception cref="BindingException">At <c>/endpoint</c>; <see cref="BindingException.Confidential"/>, as the value may
    /// hold a credential, and no message repeats it.</exception>
    public static Uri Bind(string endpoint, string example, bool path)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(example);
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            throw new BindingException("/endpoint", "'endpoint' is not an http:// or https:// URI.", example) { Confidential = true };
        }

        if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            throw new BindingException("/endpoint", "'endpoint' has a user name, a query or a fragment: a credential is not written in the endpoint.",
                example + ", and send a credential as a header from the host's secret store: \"headers\": { \"authorization\": \"secret://<name>\" }")
            {
                Confidential = true,
            };
        }

        if (!path && uri.AbsolutePath != "/")
        {
            throw new BindingException("/endpoint", "'endpoint' has a path.", example) { Confidential = true };
        }

        return uri;
    }
}
