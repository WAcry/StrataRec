using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using StrataRec.Core.Bindings;
using StrataRec.Core.Services;
using StrataRec.Elasticsearch;

namespace StrataRec.IntegrationTests;

/// <summary><c>elasticsearch@1</c> against a real cluster: an index of <see cref="ElasticsearchCluster.Documents"/> items and a stored template.</summary>
public sealed class ElasticsearchLiveTests(ElasticsearchCluster es) : IClassFixture<ElasticsearchCluster>
{
    private const string Matched = """ "template": { "size": "{{size}}", "query": { "match": { "title": "{{q}}" } } } """;

    /// <summary>A match scored by its popularity alone, which few documents share: the order of the hits is one order.</summary>
    private const string ByPopularity = """
         "template": { "size": "{{size}}", "query": { "function_score": {
           "query": { "match": { "title": "{{q}}" } }, "field_value_factor": { "field": "popularity" }, "boost_mode": "replace" } } }
        """;
    private static readonly NamedInput RedShoes = NamedInput.FromText("q", "red shoes");

    [ElasticsearchFact]
    public async Task AHitsId_IsItsId_OrAFieldOfItsSource_InTheOrderOfItsScore()
    {
        var (byId, hits) = await SearchAsync(ByPopularity, 5, RedShoes);
        var (byField, items) = await SearchAsync(ByPopularity + """, "id_field": "item_id" """, 3, RedShoes);

        var expected = Enumerable.Range(1, ElasticsearchCluster.Documents)
            .Where(n => ElasticsearchCluster.Title(n).Split(' ') is var words && (words.Contains("red") || words.Contains("shoes")))
            .OrderByDescending(ElasticsearchCluster.Popularity)
            .Take(5)
            .ToArray();
        Assert.True(byId.Succeeded && byField.Succeeded, byId.Error + byField.Error);
        Assert.Equal(expected.Select(n => "doc-" + n), hits.Select(h => (string)h.Id));
        Assert.All(hits.Zip(expected), h => Assert.Equal(ElasticsearchCluster.Popularity(h.Second), h.First.Score, 1e-6));
        Assert.Equal(expected.Take(3).Select(n => ElasticsearchCluster.FirstItem + n), items.Select(h => (long)h.Id));
    }

    [ElasticsearchFact]
    public async Task AStoredTemplate_TakesTheCallsValues_AnIntegerFilterAmongThem()
    {
        var (status, hits) = await SearchAsync($$""" "template_id": {{JsonSerializer.Serialize(es.TemplateId)}}, "id_field": "item_id" """, 4,
            RedShoes, NamedInput.FromInt64("brand", [], new long[] { 4 }));

        Assert.True(status.Succeeded, status.Error);
        Assert.Equal(4, hits.Count);
        Assert.All(hits, h => Assert.Equal(4, ((long)h.Id - ElasticsearchCluster.FirstItem) % 20)); // brand 4: red, without shoes
    }

    [ElasticsearchFact]
    public async Task AStringTemplate_TakesAListAsJson_AndASortWithoutScores_ScoresNaN()
    {
        var ids = new long[] { 10_001, 10_005, 10_009, 10_013 }; // by popularity: 10013, 10001, 10005, 10009

        var (status, hits) = await SearchAsync(
            """ "id_field": "item_id", "template": "{\"size\": {{size}}, \"query\": {\"terms\": {\"item_id\": {{#toJson}}ids{{/toJson}} }}, \"sort\": [{\"popularity\": \"desc\"}]}" """,
            10, NamedInput.FromInt64("ids", [ids.Length], ids));

        Assert.True(status.Succeeded, status.Error);
        Assert.Equal(ids.OrderByDescending(id => ElasticsearchCluster.Popularity((int)(id - ElasticsearchCluster.FirstItem))), hits.Select(h => (long)h.Id));
        Assert.All(hits, h => Assert.True(double.IsNaN(h.Score)));
    }

    [ElasticsearchFact]
    public async Task TheSizeParameter_WrittenAnyWayMustacheWritesIt_IsTheCallsLimit()
    {
        string[] templates =
        [
            """ "template": { "size": "{{#toJson}}size{{/toJson}}", "query": { "match": { "title": "{{q}}" } } } """,
            """ "template": { "size": "{{& size}}", "query": { "match": { "title": "{{q}}" } } } """,
            """ "template": "{\"size\": {{{ size }}}, \"query\": {\"match\": {\"title\": \"{{q}}\"}}}" """,
        ];

        foreach (var template in templates)
        {
            var (status, hits) = await SearchAsync(template, 3, RedShoes);

            Assert.True(status.Succeeded, template + ": " + status.Error);
            Assert.Equal(3, hits.Count);
        }
    }

    [ElasticsearchFact]
    public async Task NoHit_IsAnAnswerWithoutItems_AndAThousandAreReadWhole()
    {
        var (none, nothing) = await SearchAsync(Matched, 5, NamedInput.FromText("q", "zzz"));
        var (all, hits) = await SearchAsync(""" "template": { "size": "{{size}}", "query": { "match_all": {} } } """, 1000);

        Assert.True(none.Succeeded && all.Succeeded, none.Error + all.Error);
        Assert.Empty(nothing);
        Assert.Equal(1000, hits.Select(h => (string)h.Id).Distinct().Count());
    }

    [ElasticsearchFact]
    public async Task AQueryTheIndexRefuses_AndAnIndexThatDoesNotExist_FailTheCall_WithTheClustersReason()
    {
        var (refused, _) = await SearchAsync(""" "template": { "size": "{{size}}", "query": { "term": { "brand": "{{q}}" } } } """, 5, RedShoes);
        var (missing, _) = await SearchAsync(Matched, 5, "stratarec-test-missing-" + Guid.NewGuid().ToString("N"), RedShoes);

        Assert.False(refused.Succeeded);
        Assert.StartsWith($"Index '{es.Index}' at {es.Endpoint}/: answered HTTP 400: ", refused.Error, StringComparison.Ordinal);
        Assert.Contains("For input string: \"red shoes\"", refused.Error, StringComparison.Ordinal); // the root cause's reason
        Assert.False(missing.Succeeded);
        Assert.Contains("answered HTTP 404: index_not_found_exception: no such index", missing.Error, StringComparison.Ordinal);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<(ServiceStatus Status, List<(object Id, double Score)> Hits)> SearchAsync(string settings, int limit, params NamedInput[] inputs) =>
        SearchAsync(settings, limit, es.Index, inputs);

    private async Task<(ServiceStatus Status, List<(object Id, double Score)> Hits)> SearchAsync(
        string settings, int limit, string index, params NamedInput[] inputs)
    {
        using var document = JsonDocument.Parse(
            $$"""{ "endpoint": {{JsonSerializer.Serialize(es.Endpoint)}}, "index": {{JsonSerializer.Serialize(index)}}, {{settings}} }""");
        var values = new Dictionary<string, JsonElement>();
        foreach (var property in document.RootElement.EnumerateObject())
        {
            values[property.Name] = property.Value.Clone();
        }

        using var client = (ElasticsearchSearchClient)new ElasticsearchSearchClientFactory().Create(
            new BindingContext("items", values, BindingContext.PinBaseDirectory(null), null));
        await client.LoadAsync(Ct);
        var hits = new Hits();
        var status = await client.CallAsync(new ServiceCall { Service = "items", Limit = limit, Inputs = inputs }, hits, Ct);
        return (status, hits.Added);
    }

    private sealed class Hits : IServiceResponse
    {
        public List<(object Id, double Score)> Added { get; } = new();

        public Memory<T> GetValues<T>(string name, int elementCount) => throw new InvalidOperationException("a search answers items");

        public void SetText(string name, string text) => throw new InvalidOperationException("a search answers items");

        public void AddItem(long entityId, double score) => Added.Add((entityId, score));

        public void AddItem(string entityId, double score) => Added.Add((entityId, score));
    }
}

/// <summary>A <see cref="FactAttribute"/> skipped, with the reason, when there is no Elasticsearch to test against (see <see cref="ElasticsearchCluster"/>).</summary>
public sealed class ElasticsearchFactAttribute : FactAttribute
{
    public ElasticsearchFactAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (ElasticsearchCluster.Unavailable is { } why)
        {
            Skip = why;
        }
    }
}

/// <summary>
/// The Elasticsearch of <see cref="ElasticsearchLiveTests"/>: <c>STRATAREC_ELASTICSEARCH</c> (the URL of a cluster
/// without security) when set, else a single-node <c>elasticsearch</c> container on a free loopback port, removed when
/// the tests end. It holds an index of its own, of <see cref="Documents"/> items, and a stored search template, deleted
/// at the end.
/// </summary>
public sealed class ElasticsearchCluster : IAsyncLifetime
{
    public const string Variable = "STRATAREC_ELASTICSEARCH";
    public const int Documents = 1200;
    public const long FirstItem = 10_000;
    private const string Image = "docker.elastic.co/elasticsearch/elasticsearch:8.17.0";
    private static readonly string[] Colors = ["red", "blue", "green", "black"];
    private static readonly string[] Kinds = ["shoes", "hat", "bag", "coat", "scarf"];
    private static readonly string[] Styles = ["classic", "summer", "sport"];

    private readonly Containers _containers = new();
    private readonly HttpClient _http = new();

    public static string? Unavailable => Containers.Unavailable(Variable, "Elasticsearch", "http://host:port of a cluster without security", Image);

    public string Endpoint { get; private set; } = string.Empty;

    public string Index { get; } = "stratarec-test-" + Guid.NewGuid().ToString("N");

    public string TemplateId { get; } = "feed_recall-" + Guid.NewGuid().ToString("N");

    /// <summary>Document <c>doc-n</c>, item <c>10000 + n</c>, is titled color, kind and style by n mod 4, 5 and 3; its brand is n mod 20.</summary>
    public static string Title(int n) => $"{Colors[n % 4]} {Kinds[n % 5]} {Styles[n % 3]}";

    public static double Popularity(int n) => (n * 7919 % 1000) / 1000.0;

    public static int Number(string id) => int.Parse(id.AsSpan("doc-".Length), CultureInfo.InvariantCulture);

    public async ValueTask InitializeAsync()
    {
        if (Unavailable is not null)
        {
            return;
        }

        Endpoint = Containers.Named(Variable)?.TrimEnd('/') ?? "http://" + _containers.Start(Image, 9200, environment:
        [
            "discovery.type=single-node", "xpack.security.enabled=false", "ES_JAVA_OPTS=-Xms512m -Xmx512m",
            "cluster.routing.allocation.disk.threshold_enabled=false",
        ]);
        await Containers.ReadyAsync(async () => (await _http.GetAsync(Endpoint + "/_cluster/health?wait_for_status=yellow&timeout=5s")).EnsureSuccessStatusCode(),
            TimeSpan.FromMinutes(3));

        await SendAsync(HttpMethod.Put, "/" + Index, "application/json", """
            {
              "settings": { "number_of_shards": 1, "number_of_replicas": 0 },
              "mappings": { "properties": {
                "item_id": { "type": "long" }, "title": { "type": "text" }, "brand": { "type": "integer" }, "popularity": { "type": "double" } } }
            }
            """);
        var bulk = new StringBuilder();
        for (var n = 1; n <= Documents; n++)
        {
            bulk.Append(CultureInfo.InvariantCulture, $$"""{ "index": { "_id": "doc-{{n}}" } }""").Append('\n');
            bulk.Append(JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["item_id"] = FirstItem + n, ["title"] = Title(n), ["brand"] = n % 20, ["popularity"] = Popularity(n),
            })).Append('\n');
        }

        using var indexed = JsonDocument.Parse(await SendAsync(HttpMethod.Post, $"/{Index}/_bulk?refresh=true", "application/x-ndjson", bulk.ToString()));
        Assert.False(indexed.RootElement.GetProperty("errors").GetBoolean(), "the bulk request failed in part");
        await SendAsync(HttpMethod.Put, "/_scripts/" + TemplateId, "application/json", """
            { "script": { "lang": "mustache", "source": {
              "size": "{{size}}",
              "query": { "bool": { "must": { "match": { "title": "{{q}}" } }, "filter": { "term": { "brand": "{{brand}}" } } } } } } }
            """);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (Endpoint.Length > 0 && Containers.Named(Variable) is not null)
            {
                (await _http.DeleteAsync(Endpoint + "/" + Index)).EnsureSuccessStatusCode();
                (await _http.DeleteAsync(Endpoint + "/_scripts/" + TemplateId)).EnsureSuccessStatusCode();
            }
        }
        finally
        {
            _http.Dispose();
            _containers.Dispose();
        }
    }

    private async Task<string> SendAsync(HttpMethod method, string path, string mediaType, string body)
    {
        using var request = new HttpRequestMessage(method, Endpoint + path) { Content = new StringContent(body, Encoding.UTF8, mediaType) };
        using var response = await _http.SendAsync(request);
        var answer = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{method} {path}: HTTP {(int)response.StatusCode} {answer}");
        return answer;
    }
}
