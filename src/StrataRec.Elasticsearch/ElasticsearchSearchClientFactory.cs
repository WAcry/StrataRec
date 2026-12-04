using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using StrataRec.Artifacts.Model;
using StrataRec.Core.Bindings;
using StrataRec.Core.Services;

namespace StrataRec.Elasticsearch;

/// <summary>Settings of <c>elasticsearch@1</c>.</summary>
public sealed class ElasticsearchSettings
{
    /// <summary>
    /// The cluster's URL: <c>http://host:9200</c> or <c>https://host:9200</c>, with a path when a proxy serves the
    /// cluster under one.
    /// </summary>
    public required string Endpoint { get; init; }

    /// <summary>The index searched, or an alias, a pattern (<c>items-*</c>) or a comma-separated list of them.</summary>
    public required string Index { get; init; }

    /// <summary>
    /// The search template (a Mustache template of a search request), an object or a string, e.g.
    /// <c>{ "size": "{{size}}", "query": { "match": { "title": "{{query}}" } } }</c>: <c>{{size}}</c> is the call's
    /// quota, and each query value of the call is the parameter of its name (a list as <c>{{#toJson}}ids{{/toJson}}</c>,
    /// in a template written as a string). Give it, or <c>template_id</c>.
    /// </summary>
    public JsonElement? Template { get; init; }

    /// <summary>The id of a search template stored in the cluster, instead of <c>template</c>; it uses <c>{{size}}</c> as <c>template</c> does.</summary>
    public string? TemplateId { get; init; }

    /// <summary>
    /// Where a hit's id is: <c>_id</c> (the default), a string; or a top-level field of the document's
    /// <c>_source</c>, an integer for a pipeline keyed by int64 or a string for one keyed by string.
    /// </summary>
    public string? IdField { get; init; }

    /// <summary>
    /// Headers of every request, e.g. <c>{ "authorization": "secret://es_api_key" }</c> with the secret
    /// <c>ApiKey …</c> (or <c>Basic …</c> for OpenSearch): a value written <c>secret://name</c> is the secret's whole
    /// value, resolved from the host's secret store at load; <c>authorization</c> takes only such a reference. Names are
    /// lowercase request headers.
    /// </summary>
    public Dictionary<string, string>? Headers { get; init; }
}

/// <summary>Factory for <c>elasticsearch@1</c>; register it with <see cref="ElasticsearchRegistration.AddElasticsearch"/>.</summary>
public sealed partial class ElasticsearchSearchClientFactory : BindingFactory<IServiceClient, ElasticsearchSettings>
{
    public const string TypeName = "elasticsearch@1";

    private readonly HttpMessageHandler? _transport;

    public ElasticsearchSearchClientFactory()
    {
    }

    internal ElasticsearchSearchClientFactory(HttpMessageHandler transport) => _transport = transport;

    public override string Type => TypeName;

    protected override IServiceClient Create(ElasticsearchSettings settings, BindingContext context)
    {
        var endpoint = HttpEndpoint.Bind(settings.Endpoint, "write it as http://host:9200 or https://host:9200", path: true);
        if (settings.Index is "" or "." or ".." || settings.Index.AsSpan().IndexOfAny(" \t\r\n\"\\/?#<>|") >= 0)
        {
            throw new BindingException("/index", $"'{settings.Index}' is not an index name.",
                "name an index, an alias, a pattern such as items-* or a comma-separated list, without spaces or \\ / ? # \" < > |");
        }

        var template = Template(settings);
        var idField = settings.IdField ?? "_id";
        if (idField.Length == 0 || idField.AsSpan().IndexOfAny(".*, ") >= 0)
        {
            throw new BindingException("/id_field", $"'{idField}' is not a top-level field.", "name _id, or a field of the documents' _source that holds their id");
        }

        var headers = BindingHeaders.Bind(settings.Headers, context, static name => name == "accept");
        return new ElasticsearchSearchClient(endpoint, settings.Index, template, idField, headers, _transport);
    }

    private static (string Member, byte[] Value) Template(ElasticsearchSettings settings)
    {
        if (settings.Template is { } template == settings.TemplateId is not null)
        {
            throw new BindingException(settings.TemplateId is null ? string.Empty : "/template_id", "Give 'template' or 'template_id', one of them.",
                "write the search template in 'template', e.g. { \"size\": \"{{size}}\", \"query\": … }, or name a stored one in 'template_id'");
        }

        if (settings.TemplateId is { } id)
        {
            return id.Length > 0
                ? ("id", JsonSerializer.SerializeToUtf8Bytes(id))
                : throw new BindingException("/template_id", "'template_id' must not be empty.", "name a search template stored in the cluster");
        }

        var source = settings.Template!.Value;
        var sized = source.ValueKind switch
        {
            JsonValueKind.Object => source.TryGetProperty("size", out var size) && size.ValueKind == JsonValueKind.String && SizeValue().IsMatch(size.GetString()!),
            JsonValueKind.String => Sized(source.GetString()!),
            _ => throw new BindingException("/template", "'template' is a search request: an object, or a string.", "write it as { \"size\": \"{{size}}\", \"query\": … }"),
        };

        if (!sized)
        {
            throw new BindingException("/template", "The template's 'size' is not {{size}}, the call's quota, so the search returns its own number of hits.",
                "write \"size\": \"{{size}}\" at its top level");
        }

        return ("source", Encoding.UTF8.GetBytes(source.GetRawText()));
    }

    /// <summary>Whether a template written as a string has a top-level member <c>size</c> whose value is the parameter <c>size</c>.</summary>
    private static bool Sized(string template)
    {
        var depth = 0;
        for (var i = 0; i < template.Length; i++)
        {
            if (template.AsSpan(i).StartsWith("{{", StringComparison.Ordinal))
            {
                var end = template.AsSpan(i).StartsWith("{{{", StringComparison.Ordinal) ? "}}}" : "}}";
                var close = template.IndexOf(end, i + 2, StringComparison.Ordinal);
                if (close < 0)
                {
                    return false;
                }

                i = close + end.Length - 1; // a tag's braces are not the JSON's
                continue;
            }

            switch (template[i])
            {
                case '{' or '[':
                    depth++;
                    break;
                case '}' or ']':
                    depth--;
                    break;
                case '"':
                    if (depth == 1 && SizeMember().IsMatch(template, i))
                    {
                        return true;
                    }

                    for (i++; i < template.Length && template[i] != '"'; i++)
                    {
                        i += template[i] == '\\' ? 1 : 0;
                    }

                    break;
            }
        }

        return false;
    }

    /// <summary>A whole string that is the parameter <c>size</c>, written any way Mustache writes it.</summary>
    [GeneratedRegex("^" + SizeReference + "$")]
    private static partial Regex SizeValue();

    /// <summary>At its start, the member <c>size</c> of a template written as a string, whose whole value is the parameter <c>size</c>.</summary>
    [GeneratedRegex(@"\G""size""\s*:\s*(""" + SizeReference + @"""|" + SizeReference + @")\s*[,}]")]
    private static partial Regex SizeMember();

    private const string SizeReference = @"(\{\{\s*size\s*\}\}|\{\{\{\s*size\s*\}\}\}|\{\{&\s*size\s*\}\}|\{\{#toJson\}\}size\{\{/toJson\}\})";
}

/// <summary>Registers <c>elasticsearch@1</c>.</summary>
public static class ElasticsearchRegistration
{
    /// <summary>Adds <c>elasticsearch@1</c> to the binding types a host's plans may use: recall from an Elasticsearch or OpenSearch index.</summary>
    public static BindingRegistry AddElasticsearch(this BindingRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return registry.Add(new ElasticsearchSearchClientFactory());
    }
}
