using System.Text.Json;
using System.Text.RegularExpressions;

namespace StrataRec.Core.Bindings;

/// <summary>
/// A binding's <c>headers</c> setting: request headers an HTTP client sends with every request, e.g.
/// <c>{ "authorization": "secret://es_key" }</c>. A value written <c>secret://name</c> is the secret's whole value
/// (for a bearer token, <c>Bearer …</c>); <c>authorization</c> and <c>proxy-authorization</c> take only such a
/// reference.
/// </summary>
public sealed partial class BindingHeaders
{
    private readonly (string Name, string? Value, SecretReference? Secret)[] _headers;

    private BindingHeaders((string, string?, SecretReference?)[] headers) => _headers = headers;

    /// <summary>
    /// Checks <paramref name="headers"/>, the binding's <c>headers</c>. A name is a lowercase request header: not one of
    /// a body (<c>content-…</c>) or of the connection (<c>connection</c>, <c>te</c>, …), which the HTTP client writes,
    /// and not one <paramref name="reserved"/> says the binding's protocol sets.
    /// </summary>
    /// <exception cref="BindingException">At the header's pointer under <c>/headers</c>; no message repeats a value.</exception>
    public static BindingHeaders Bind(IReadOnlyDictionary<string, string>? headers, BindingContext context, Func<string, bool>? reserved = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (headers is null || headers.Count == 0)
        {
            return new BindingHeaders([]);
        }

        var names = new List<string>(headers.Keys);
        names.Sort(StringComparer.Ordinal);
        var bound = new (string, string?, SecretReference?)[names.Count];
        for (var i = 0; i < bound.Length; i++)
        {
            var name = names[i];
            var pointer = Pointer(name);
            if (!Name().IsMatch(name))
            {
                throw new BindingException(pointer, $"'{name}' is not a header name.", "write it in lowercase letters, digits and '-'");
            }

            if (name is "connection" or "keep-alive" or "proxy-connection" or "transfer-encoding" or "upgrade" or "te" or "host" || reserved?.Invoke(name) == true)
            {
                throw new BindingException(pointer, $"'{name}' is a header the client sets itself.", "drop it");
            }

            using (var probe = new HttpRequestMessage())
            {
                if (!probe.Headers.TryAddWithoutValidation(name, string.Empty))
                {
                    throw new BindingException(pointer, $"'{name}' is not a request header: it describes a body, which the client writes.",
                        "set a request header (e.g. authorization, x-…), not a content-… header");
                }
            }

            var value = headers[name];
            if (value.StartsWith(SecretReference.Scheme, StringComparison.Ordinal) || name is "authorization" or "proxy-authorization")
            {
                using var document = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(value));
                bound[i] = (name, null, context.SecretReference(document.RootElement, pointer));
            }
            else
            {
                CheckValue(name, value);
                bound[i] = (name, value, null);
            }
        }

        return new BindingHeaders(bound);
    }

    /// <summary>The headers, each secret resolved; call it from <see cref="ILoadable.LoadAsync"/>.</summary>
    /// <exception cref="BindingException">The host's store has no such secret, or its value holds a line break or a NUL.</exception>
    public async ValueTask<(string Name, string Value)[]> ResolveAsync(CancellationToken cancellationToken)
    {
        var resolved = new (string, string)[_headers.Length];
        for (var i = 0; i < resolved.Length; i++)
        {
            var (name, value, secret) = _headers[i];
            if (secret is not null)
            {
                value = (await secret.ResolveAsync(cancellationToken).ConfigureAwait(false)).Reveal();
                CheckValue(name, value);
            }

            resolved[i] = (name, value!);
        }

        return resolved;
    }

    private static void CheckValue(string name, string value)
    {
        if (value.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)
        {
            throw new BindingException(Pointer(name), $"Header '{name}' holds a line break or a NUL.", "write the value on one line");
        }
    }

    private static string Pointer(string name) => "/headers/" + BindingContext.EscapePointerToken(name);

    [GeneratedRegex("^[a-z0-9][a-z0-9-]*$")]
    private static partial Regex Name();
}
