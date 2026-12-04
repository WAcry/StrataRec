using System.Net;
using System.Text;
using System.Text.Json;
using StrataRec.Core.Bindings;
using StrataRec.Core.Services;
using StrataRec.Elasticsearch;

namespace StrataRec.UnitTests.Elasticsearch;

public sealed class ElasticsearchSearchClientTests
{
    private const string Settings = """
        { "endpoint": "http://es.internal:9200/search", "index": "items-*",
          "template": { "size": "{{size}}", "query": { "match": { "title": "{{q}}" } } },
          "headers": { "authorization": "secret://es_key", "x-opaque-id": "feed", "accept-encoding": "identity" } }
        """;

    private readonly FakeCluster _cluster = new();

    [Fact]
    public async Task ACall_RendersTheTemplateWithItsQueryValuesAndQuota_AndAddsTheHitsInOrder()
    {
        var client = await LoadAsync(Settings, ("es_key", "ApiKey a2V5"));
        _cluster.Answer = """{"timed_out": false, "_shards": {"failed": 0}, "hits": {"hits": [{"_id": "b", "_score": 2.5}, {"_id": "a", "_score": null}]}}""";
        var call = Call(
            NamedInput.FromText("q", "red shoes"),
            NamedInput.FromInt64("brand", [], new long[] { 7 }),
            NamedInput.FromInt32("n", [], new[] { 3 }),
            NamedInput.FromFloat64("w", [], new[] { 0.25 }),
            NamedInput.FromFloat32("v", [2], new[] { 0.5f, -1f }),
            NamedInput.FromString("tags", [2, 1], new[] { "a", "b" }),
            NamedInput.FromBool("fresh", [], new[] { true }),
            NamedInput.FromMissing("region", TensorElementType.String, []));
        var items = new Items();

        var status = await client.CallAsync(call, items, Ct);

        Assert.True(status.Succeeded, status.Error);
        Assert.Equal([("b", 2.5), ("a", double.NaN)], items.Added);
        var request = Assert.Single(_cluster.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/search/items-%2A/_search/template", request.Uri.AbsolutePath);
        Assert.StartsWith("?filter_path=", request.Uri.Query, StringComparison.Ordinal);
        Assert.DoesNotContain("_source", request.Uri.Query, StringComparison.Ordinal);
        Assert.Equal(
            ("ApiKey a2V5", "feed", "identity", "application/json", "application/json"),
            (request.Headers["authorization"], request.Headers["x-opaque-id"], request.Headers["accept-encoding"], request.Headers["content-type"], request.Headers["accept"]));
        using var body = JsonDocument.Parse(request.Body);
        Assert.Equal("""{"size":"{{size}}","query":{"match":{"title":"{{q}}"}}}""", JsonSerializer.Serialize(body.RootElement.GetProperty("source")));
        Assert.Equal(
            """{"q":"red shoes","brand":7,"n":3,"w":0.25,"v":[0.5,-1],"tags":[["a"],["b"]],"fresh":true,"region":null,"size":50}""",
            JsonSerializer.Serialize(body.RootElement.GetProperty("params")));
    }

    [Theory]
    [InlineData("""{"timed_out": false, "hits": {"hits": [{"_id": "x", "_score": 1, "_source": {"item_id": 10042}}, {"_id": "y", "_score": 0.5, "_source": {"item_id": "s7"}}]}}""", null)]
    [InlineData("""{"timed_out": false, "hits": {"hits": [{"_id": "x", "_score": 1, "_source": {"item_id": 1.5}}]}}""", "Hit 'x' has a number that is not an int64 as 'item_id' in its _source")]
    [InlineData("""{"timed_out": false, "hits": {"hits": [{"_id": "x", "_score": 1, "_source": {"item_id": null}}]}}""", "Hit 'x' has a value that is no id as 'item_id'")]
    [InlineData("""{"timed_out": false, "hits": {"hits": [{"_id": "x", "_score": 1, "_source": {"item_id": {"id": 7}, "title": "t"}}]}}""", "Hit 'x' has a value that is no id as 'item_id'")]
    [InlineData("""{"timed_out": false, "hits": {"hits": [{"_id": "x", "_score": 1, "_source": 7}]}}""", "a hit's '_source' is not an object.")]
    [InlineData("""{"timed_out": false, "hits": {"hits": [{"_id": "x", "_score": 1}]}}""", "Hit 'x' has no 'item_id' in its _source")]
    [InlineData("""{"timed_out": false, "hits": {"hits": [{"_id": "x", "_score": 1}, {"_id": "y", "_score": 1, "_source": {"item_id": 7}}]}}""", "Hit 'x' has no 'item_id' in its _source")]
    public async Task AnIdField_IsReadFromEachHitsSource_AndAHitWithoutOneFailsTheCall(string answer, string? error)
    {
        var client = await LoadAsync(Settings.Replace("\"index\": \"items-*\",", "\"index\": \"items\", \"id_field\": \"item_id\",", StringComparison.Ordinal), ("es_key", "k"));
        _cluster.Answer = answer;
        var items = new Items();

        var status = await client.CallAsync(Call(NamedInput.FromText("q", "x")), items, Ct);

        if (error is null)
        {
            Assert.True(status.Succeeded, status.Error);
            Assert.Equal([("10042", 1.0), ("s7", 0.5)], items.Added);
            Assert.Equal([10042L], items.Int64Ids);
            Assert.EndsWith(",hits.hits._source.item_id", Uri.UnescapeDataString(Assert.Single(_cluster.Requests).Uri.Query), StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains(error, status.Error, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(400, """{"error": {"root_cause": [{"type": "query_shard_exception", "reason": "failed to create query"}, {"type": "x"}], "type": "search_phase_execution_exception", "reason": "all shards failed"}, "status": 400}""", "answered HTTP 400: search_phase_execution_exception: all shards failed (query_shard_exception: failed to create query)")]
    [InlineData(404, """{"error": {"root_cause": [{"type": "index_not_found_exception", "reason": "no such index [items-*]", "resource.type": "index_or_alias", "index": "items-*"}], "type": "index_not_found_exception", "reason": "no such index [items-*]", "resource.type": "index_or_alias", "resource.id": "items-*", "index_uuid": "_na_", "index": "items-*"}, "status": 404}""", "answered HTTP 404: index_not_found_exception: no such index [items-*]")]
    [InlineData(401, """{"error": "Unauthorized"}""", "answered HTTP 401: Unauthorized")]
    [InlineData(429, """{"error": {"type": "es_rejected_execution_exception"}}""", "answered HTTP 429: es_rejected_execution_exception")]
    [InlineData(429, """{"error": {"reason": "too many requests"}}""", "answered HTTP 429: too many requests")]
    [InlineData(403, """{"error": true, "message": "forbidden"}""", "answered HTTP 403: an error")]
    [InlineData(503, """{"timed_out": false, "hits": {"hits": [{"_id": "a", "_score": 1}]}}""", "answered HTTP 503.")]
    [InlineData(300, """{"timed_out": false, "hits": {"hits": [{"_id": "a", "_score": 1}]}}""", "answered HTTP 300.")]
    [InlineData(502, """<html>bad gateway</html>""", "answered HTTP 502 with an answer that is not a search's")]
    [InlineData(200, """{"error": {"type": "illegal_argument_exception", "reason": "bad size"}, "hits": {"hits": [{"_id": "a", "_score": 1}]}}""", "answered HTTP 200: illegal_argument_exception: bad size")]
    [InlineData(200, """{"timed_out": false, "_clusters": {"total": 3, "skipped": 1, "partial": 0, "failed": 0}, "hits": {"hits": [{"_id": "a", "_score": 1}]}}""", "1 of 3 clusters were skipped or answered in part")]
    [InlineData(200, """{"timed_out": false, "_clusters": {"total": 2, "skipped": 0, "partial": 1, "failed": 1}, "hits": {"hits": []}}""", "2 of 2 clusters")]
    [InlineData(200, """{"hits": {"hits": [{"_id": "a", "_score": 1}, null]}}""", "answered HTTP 200 with an answer that is not a search's: a hit is not an object.")]
    [InlineData(200, """{"hits": {"hits": {"_id": "a"}}}""", "answered HTTP 200 with an answer that is not a search's: 'hits.hits' is not an array.")]
    [InlineData(200, """{"hits": {"hits": [{"_id": 7, "_score": 1}]}}""", "answered HTTP 200 with an answer that is not a search's: a hit's '_id' is not a string.")]
    [InlineData(200, """{"hits": {"hits": [{"_id": "a", "_score": "1"}]}}""", "answered HTTP 200 with an answer that is not a search's: a hit's '_score' is not a finite number.")]
    [InlineData(200, """{"_shards": {"failed": "2"}, "hits": {"hits": []}}""", "answered HTTP 200 with an answer that is not a search's: '_shards.failed' is not a count.")]
    [InlineData(200, """{"timed_out": false, "_shards": 5, "hits": {"hits": []}}""", "answered HTTP 200 with an answer that is not a search's: '_shards' is not an object.")]
    [InlineData(200, """{"timed_out": false, "_shards": {"failed": 1, "failures": {"reason": "r"}}, "hits": {"hits": []}}""", "answered HTTP 200 with an answer that is not a search's: '_shards.failures' is not an array.")]
    [InlineData(200, """{"timed_out": false, "_clusters": [], "hits": {"hits": []}}""", "answered HTTP 200 with an answer that is not a search's: '_clusters' is not an object.")]
    [InlineData(200, """{"timed_out": false, "hits": []}""", "answered HTTP 200 with an answer that is not a search's: 'hits' is not an object.")]
    [InlineData(200, """{"timed_out": "true", "hits": {"hits": []}}""", "answered HTTP 200 with an answer that is not a search's: 'timed_out' is not true or false.")]
    [InlineData(200, """{"timed_out": false, "hits": {"hits": [{"_id": "a", "_score": 1}]}} {"hits": {"hits": []}}""", "answered HTTP 200 with an answer that is not a search's")]
    [InlineData(200, """[{"_id": "a"}]""", "answered HTTP 200 with an answer that is not a search's: it is not a JSON object.")]
    [InlineData(200, """{"timed_out": false, "_shards": {"failed": 2, "failures": [{"shard": 0, "reason": {"type": "query_shard_exception", "reason": "no field"}}, {"shard": 1}]}, "hits": {"hits": [{"_id": "a", "_score": 1}]}}""", "2 shard(s) failed, so the hits are some shards' only: query_shard_exception: no field")]
    [InlineData(200, """{"timed_out": false, "_shards": {"failed": 1}, "hits": {"hits": [{"_id": "a", "_score": 1}]}}""", "1 shard(s) failed, so the hits are some shards' only.")]
    [InlineData(200, """{"timed_out": true, "hits": {"hits": [{"_id": "a", "_score": 1}]}}""", "The search timed out")]
    [InlineData(200, """{"timed_out": false, "hits": {"hits": [{"_score": 1}]}}""", "A hit has no _id.")]
    [InlineData(200, """{"message": "down for maintenance"}""", "answered HTTP 200 with an answer that is not a search's: it has no 'timed_out', which every search answers.")]
    [InlineData(200, """{"timed_out": false, "hits": {"hits": [{"_id": "a", "_score": 1e400}]}}""", "answered HTTP 200 with an answer that is not a search's: a hit's '_score' is not a finite number.")]
    public async Task AnAnswerThatIsNotEveryShardsHits_FailsTheCall(int status, string answer, string error)
    {
        var client = await LoadAsync(Settings, ("es_key", "k"));
        _cluster.Status = (HttpStatusCode)status;
        _cluster.Answer = answer;

        var result = await client.CallAsync(Call(NamedInput.FromText("q", "x")), new Items(), Ct);

        Assert.False(result.Succeeded);
        Assert.StartsWith("Index 'items-*' at http://es.internal:9200/search: " + error, result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("_id", Whole, "b:2.5,a:1")]
    [InlineData("item_id", Whole, "7:2.5,8:1")]
    [InlineData("_id", """{"timed_out": false, "x": {"error": {"type": "x"}, "_shards": {"failed": 1}, "hits": {"hits": [{"_id": "z", "_score": 9}]}}, "hits": {"hits": [{"_id": "a", "_score": 1}]}}""", "a:1")]
    public async Task AnAnswerWithMoreThanTheFilterKeeps_IsReadForItsHitsAlone(string idField, string answer, string hits)
    {
        var client = await LoadAsync(Settings.Replace("\"index\": \"items-*\",", $"\"index\": \"items-*\", \"id_field\": \"{idField}\",", StringComparison.Ordinal), ("es_key", "k"));
        _cluster.Answer = answer;
        var items = new Items();

        var status = await client.CallAsync(Call(NamedInput.FromText("q", "x")), items, Ct);

        Assert.True(status.Succeeded, status.Error);
        Assert.Equal(hits, string.Join(",", items.Added.Select(i => FormattableString.Invariant($"{i.Id}:{i.Score}"))));
    }

    [Theory]
    [InlineData("""{"timed_out": false}""")]
    [InlineData("""{"timed_out": false, "_shards": {"failed": 0}, "_clusters": {"total": 2, "skipped": 0, "partial": 0, "failed": 0}}""")]
    [InlineData("""{"timed_out": false, "hits": {"hits": []}}""")]
    public async Task AnAnswerWithoutHits_IsASearchThatFoundNone(string answer)
    {
        var client = await LoadAsync(Settings, ("es_key", "k"));
        _cluster.Answer = answer;
        var items = new Items();

        var status = await client.CallAsync(Call(NamedInput.FromText("q", "x")), items, Ct);

        Assert.True(status.Succeeded, status.Error);
        Assert.Empty(items.Added);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 40000)]
    [InlineData(true, 40000)]
    public async Task AnAnswerIsReadWhole_UpToTheBoundOfTheCallsHits_WhetherItsLengthIsSaidOrNot(bool unsaid, int over)
    {
        const int Bound = (64 << 10) + (50 << 12);
        var client = await LoadAsync(Settings, ("es_key", "k"));
        _cluster.UnsaidLength = unsaid;
        var id = Guid.NewGuid().ToString("N");
        var head = "{\"timed_out\": false, \"hits\": {\"hits\": [{\"_id\": \"" + id + "\", \"_score\": 1}]}, \"pad\": \"";
        _cluster.Answer = head + new string('x', Bound + over - head.Length - 2) + "\"}";
        var items = new Items();

        var status = await client.CallAsync(Call(NamedInput.FromText("q", "x")), items, Ct);

        if (over == 0)
        {
            Assert.True(status.Succeeded, status.Error);
            Assert.Equal([(id, 1.0)], items.Added);
        }
        else
        {
            Assert.Equal(
                "Index 'items-*' at http://es.internal:9200/search: answered more than 270336 bytes, the most an answer of 50 hits is read to (4 KiB a hit): use ids shorter than that.",
                status.Error);
            Assert.Equal(unsaid ? Bound + 1 : 0, _cluster.Served);
        }
    }

    [Fact]
    public async Task AnEndpointsPath_StaysAPathOfItsHost()
    {
        var client = await LoadAsync("""{ "endpoint": "http://es.internal:9200//other.example/x", "index": "items", "template_id": "t" }""");

        await client.CallAsync(Call(), new Items(), Ct);

        var uri = Assert.Single(_cluster.Requests).Uri;
        Assert.Equal(("es.internal", 9200, "//other.example/x/items/_search/template"), (uri.Host, uri.Port, uri.AbsolutePath));
    }

    [Fact]
    public async Task ACallItCannotAnswer_FailsWithoutASearch()
    {
        var client = await LoadAsync(Settings, ("es_key", "k"));

        var noQuota = await client.CallAsync(new ServiceCall { Service = "es", Inputs = new[] { NamedInput.FromText("q", "x") } }, new Items(), Ct);
        var size = await client.CallAsync(Call(NamedInput.FromInt64("size", [], new long[] { 5 })), new Items(), Ct);
        var infinite = await client.CallAsync(Call(NamedInput.FromFloat64("v", [2], new[] { 1, double.PositiveInfinity })), new Items(), Ct);

        Assert.Contains("call it from a recall", noQuota.Error, StringComparison.Ordinal);
        Assert.Contains("named 'size'", size.Error, StringComparison.Ordinal);
        Assert.Equal("Query value 'v' holds Infinity, which JSON cannot write: a template parameter is a finite number.", infinite.Error);
        Assert.Empty(_cluster.Requests);
    }

    [Fact]
    public async Task AStoredTemplate_IsNamedByItsId()
    {
        var client = await LoadAsync("""{ "endpoint": "https://es:9200", "index": "items", "template_id": "feed_recall" }""");
        var status = await client.CallAsync(Call(), new Items(), Ct);

        Assert.True(status.Succeeded, status.Error);
        Assert.Equal("""{"id":"feed_recall","params":{"size":50}}""", Assert.Single(_cluster.Requests).Body);
    }

    [Theory]
    [InlineData("""{ "endpoint": "es:9200", "index": "i", "template_id": "t" }""", "/endpoint", "http://host:9200")]
    [InlineData("""{ "endpoint": "http://elastic:p4ss@es:9200", "index": "i", "template_id": "t" }""", "/endpoint", "secret://<name>")]
    [InlineData("""{ "endpoint": "http://es:9200/?api_key=p4ss", "index": "i", "template_id": "t" }""", "/endpoint", "query")]
    [InlineData("""{ "endpoint": "http://es:9200", "index": "items/_doc", "template_id": "t" }""", "/index", "items-*")]
    [InlineData("""{ "endpoint": "http://es:9200", "index": "", "template_id": "t" }""", "/index", "items-*")]
    [InlineData("""{ "endpoint": "http://es:9200", "index": "#items", "template_id": "t" }""", "/index", "items-*")]
    [InlineData("""{ "endpoint": "http://es:9200", "index": ".", "template_id": "t" }""", "/index", "items-*")]
    [InlineData("""{ "endpoint": "http://es:9200", "index": "..", "template_id": "t" }""", "/index", "items-*")]
    [InlineData("""{ "endpoint": "http://es:9200", "index": "i" }""", "", "'template_id'")]
    [InlineData("""{ "endpoint": "http://es:9200", "index": "i", "template": { "size": "{{size}}" }, "template_id": "t" }""", "/template_id", "one of them")]
    [InlineData("""{ "endpoint": "http://es:9200", "index": "i", "template_id": "" }""", "/template_id", "stored")]
    [InlineData("""{ "endpoint": "http://es:9200", "index": "i", "template": { "query": { "match_all": {} } } }""", "/template", "{{size}}")]
    [InlineData("""{ "endpoint": "http://es:9200", "index": "i", "template": { "size": 50, "query": { "match_all": {} } } }""", "/template", "{{size}}")]
    [InlineData("""{ "endpoint": "http://es:9200", "index": "i", "template": { "size": "{{size}} ", "query": { "match_all": {} } } }""", "/template", "{{size}}")]
    [InlineData("""{ "endpoint": "http://es:9200", "index": "i", "template": { "size": "{{sizes}}", "query": { "match_all": {} } } }""", "/template", "{{size}}")]
    [InlineData("""{ "endpoint": "http://es:9200", "index": "i", "template": { "query": { "match_all": {} }, "aggs": { "a": { "terms": { "field": "f", "size": "{{size}}" } } } } }""", "/template", "top level")]
    [InlineData("""{ "endpoint": "http://es:9200", "index": "i", "template": "{\"query\": {\"match\": {\"title\": \"{{size}}\"}}}" }""", "/template", "{{size}}")]
    [InlineData("""{ "endpoint": "http://es:9200", "index": "i", "template": "{\"size\": 1, \"aggs\": {\"a\": {\"terms\": {\"field\": \"f\", \"size\": {{size}}}}}}" }""", "/template", "{{size}}")]
    [InlineData("""{ "endpoint": "http://es:9200", "index": "i", "template": "{\"size\": \"{{size}}0\"}" }""", "/template", "{{size}}")]
    [InlineData("""{ "endpoint": "http://es:9200", "index": "i", "template": "{\"size\": {{size}}0}" }""", "/template", "{{size}}")]
    [InlineData("""{ "endpoint": "http://es:9200", "index": "i", "template": "{\"q\": \"{\\\"size\\\": {{size}}}\"}" }""", "/template", "{{size}}")]
    [InlineData("""{ "endpoint": "http://es:9200", "index": "i", "template": { "size": "{{#toJson}} size {{/toJson}}" } }""", "/template", "{{size}}")]
    [InlineData("""{ "endpoint": "http://es:9200", "index": "i", "template": "{\"q\": {{q}" }""", "/template", "{{size}}")]
    [InlineData("""{ "endpoint": "http://es:9200", "index": "i", "template": "{\"q\": \"abc" }""", "/template", "{{size}}")]
    [InlineData("""{ "endpoint": "http://es:9200", "index": "i", "template": 5 }""", "/template", "an object, or a string")]
    [InlineData("""{ "endpoint": "http://es:9200", "index": "i", "template_id": "t", "id_field": "meta.id" }""", "/id_field", "top-level")]
    [InlineData("""{ "endpoint": "http://es:9200", "index": "i", "template_id": "t", "id_field": ".id" }""", "/id_field", "top-level")]
    [InlineData("""{ "endpoint": "http://es:9200", "index": "i", "template_id": "t", "headers": { "authorization": "Basic p4ss" } }""", "/headers/authorization", "secret://<name>")]
    [InlineData("""{ "endpoint": "http://es:9200", "index": "i", "template_id": "t", "headers": { "accept": "text/plain" } }""", "/headers/accept", "sets itself")]
    [InlineData("""{ "endpoint": "http://es:9200", "index": "i", "template_id": "t", "headers": { "proxy-authorization": "secret://p" } }""", "/headers/proxy-authorization", "sets itself")]
    public void SettingErrors_NameTheSetting(string settings, string pointer, string hint)
    {
        var error = Assert.Throws<BindingException>(() => Create(settings));

        Assert.Equal(pointer, error.Pointer);
        Assert.Contains(hint, error.Reason + " " + error.Hint, StringComparison.Ordinal);
        Assert.Equal(pointer == "/endpoint" || pointer.StartsWith("/headers/", StringComparison.Ordinal), error.Confidential);
        Assert.DoesNotContain("p4ss", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "size": "{{size}}" }""", false)]
    [InlineData("""{ "size": "{{ size }}" }""", false)]
    [InlineData("""{ "size": "{{{size}}}" }""", false)]
    [InlineData("""{ "size": "{{& size}}" }""", false)]
    [InlineData("""{ "size": "{{#toJson}}size{{/toJson}}" }""", false)]
    [InlineData("""{"size": {{{ size }}}, "query": {"terms": {"id": {{#toJson}}ids{{/toJson}} }}}""", true)]
    [InlineData("""{"size": "{{size}}"}""", true)]
    [InlineData("""{"q": {{{q}}}, "size": {{size}}}""", true)]
    [InlineData("""{"query": {"ids": {"values": {{#toJson}}ids{{/toJson}}}}, "size": {{size}}}""", true)]
    [InlineData("""{ {{#size}}"size": {{size}}, {{/size}}"query": {"match_all": {}}}""", true)]
    [InlineData("""{"size":{{#toJson}}size{{/toJson}}}""", true)]
    [InlineData("""{"query": {"terms": {"tags": {{#toJson}}tags{{/toJson}}, "boost": "{x"}}, "size": {{size}}}""", true)]
    [InlineData("""{"query": {"match": {"title": "say \"}\" {{q}}"}}, "size": "{{size}}" }""", true)]
    public void ATemplate_MayWriteItsSizeInAnyMustacheForm(string template, bool asString)
    {
        var client = Create("""{ "endpoint": "http://es:9200", "index": "i", "template": """ + (asString ? JsonSerializer.Serialize(template) : template) + " }");

        Assert.Equal("i", Assert.IsType<ElasticsearchSearchClient>(client).Index);
    }

    /// <summary>A search's answer as a cluster writes it when no <c>filter_path</c> cuts it.</summary>
    private const string Whole = """
        {"took": 5, "timed_out": false,
         "_shards": {"total": 2, "successful": 2, "skipped": 0, "failed": 0},
         "_clusters": {"total": 1, "successful": 1, "skipped": 0, "running": 0, "partial": 0, "failed": 0, "details": {"(local)": {"status": "successful"}}},
         "hits": {"total": {"value": 2, "relation": "eq"}, "max_score": 2.5,
                  "hits": [{"_index": "items", "_id": "b", "_score": 2.5, "_source": {"title": "t", "item_id": 7, "tags": ["x"]}},
                           {"_index": "items", "_id": "a", "_score": 1, "_ignored": ["f"], "_source": {"item_id": 8}}]},
         "aggregations": {"top": {"hits": {"total": {"value": 1}, "hits": [{"_id": "z", "_score": 9}]}}}}
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ServiceCall Call(params NamedInput[] inputs) => new() { Service = "es", Limit = 50, Inputs = inputs };

    private IServiceClient Create(string settings, params (string Name, string Value)[] secrets)
    {
        using var document = JsonDocument.Parse(settings);
        var members = new Dictionary<string, JsonElement>();
        foreach (var property in document.RootElement.EnumerateObject())
        {
            members[property.Name] = property.Value.Clone();
        }

        return new ElasticsearchSearchClientFactory(_cluster).Create(new BindingContext("es", members, BindingContext.PinBaseDirectory(null), new Secrets(secrets)));
    }

    private async Task<IServiceClient> LoadAsync(string settings, params (string Name, string Value)[] secrets)
    {
        var client = Create(settings, secrets);
        await ((ILoadable)client).LoadAsync(Ct);
        return client;
    }

    private sealed class Items : IServiceResponse
    {
        public List<(string Id, double Score)> Added { get; } = new();

        public List<long> Int64Ids { get; } = new();

        public Memory<T> GetValues<T>(string name, int elementCount) => throw new InvalidOperationException("a recall writes no outputs");

        public void SetText(string name, string text) => throw new InvalidOperationException("a recall writes no outputs");

        public void AddItem(long entityId, double score)
        {
            Int64Ids.Add(entityId);
            Added.Add((entityId.ToString(System.Globalization.CultureInfo.InvariantCulture), score));
        }

        public void AddItem(string entityId, double score) => Added.Add((entityId, score));
    }

    private sealed class Secrets(params (string Name, string Value)[] secrets) : ISecretResolver
    {
        public ValueTask<string?> ResolveAsync(string name, CancellationToken cancellationToken)
        {
            foreach (var (n, v) in secrets)
            {
                if (n == name)
                {
                    return ValueTask.FromResult<string?>(v);
                }
            }

            return ValueTask.FromResult<string?>(null);
        }
    }

    /// <summary>An answer read as it arrives, a thousand bytes at a time, counting what is read.</summary>
    private sealed class CountingContent(byte[] bytes, bool sayLength) : HttpContent
    {
        private readonly Trickle _stream = new(bytes);

        public long Served => _stream.Position;

        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(_stream);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(bytes, 0, bytes.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = bytes.Length;
            return sayLength;
        }
    }

    private sealed class Trickle(byte[] bytes) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get; set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(Math.Min(count, 1000), bytes.Length - Position);
            bytes.AsSpan((int)Position, n).CopyTo(buffer.AsSpan(offset));
            Position += n;
            return n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>The cluster's side of the client's HTTP: it records each request and answers with <see cref="Answer"/>.</summary>
    private sealed class FakeCluster : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Uri, Dictionary<string, string> Headers, string Body)> Requests { get; } = new();

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        public string Answer { get; set; } = """{"timed_out": false, "hits": {"hits": []}}""";

        /// <summary>Answers without a <c>content-length</c>, as a chunked answer does.</summary>
        public bool UnsaidLength { get; set; }

        /// <summary>How many bytes of the last answer the client read.</summary>
        public long Served => _content?.Served ?? 0;

        private CountingContent? _content;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, values) in request.Headers)
            {
                headers[name] = string.Join(",", values);
            }

            foreach (var (name, values) in request.Content!.Headers)
            {
                headers[name] = string.Join(",", values);
            }

            Requests.Add((request.Method, request.RequestUri!, headers, await request.Content.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(Status)
            {
                Content = _content = new CountingContent(Encoding.UTF8.GetBytes(Answer), sayLength: !UnsaidLength),
            };
        }
    }
}
