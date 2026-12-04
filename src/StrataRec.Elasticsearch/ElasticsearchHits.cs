using System.Globalization;
using System.Text;
using System.Text.Json;
using StrataRec.Core.Services;

namespace StrataRec.Elasticsearch;

/// <summary>
/// Reads a search's answer, cut by its <c>filter_path</c> to the hits' ids and scores, the shards, the clusters and the
/// error. An answer that is not exactly that fails: nothing of it is taken as the hits.
/// </summary>
internal static class ElasticsearchHits
{
    /// <summary>Adds the hits to <paramref name="response"/> in their order; null when every shard and cluster answered, else why not.</summary>
    /// <param name="idField">The <c>_source</c> field that is a hit's id, in UTF-8; empty for <c>_id</c>.</param>
    public static string? Read(ReadOnlySpan<byte> body, int status, ReadOnlySpan<byte> idField, IServiceResponse response)
    {
        var reader = new Utf8JsonReader(body);
        string? error = null;
        string? hit = null;
        long failedShards = 0;
        string? shardFailure = null;
        long clusters = 0;
        long failedClusters = 0;
        bool? timedOut = null;
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                throw new JsonException("it is not a JSON object.");
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                if (reader.ValueTextEquals("error"u8))
                {
                    reader.Read();
                    error = Error(ref reader);
                }
                else if (reader.ValueTextEquals("timed_out"u8))
                {
                    reader.Read();
                    timedOut = reader.TokenType switch
                    {
                        JsonTokenType.True => true,
                        JsonTokenType.False => false,
                        _ => throw new JsonException("'timed_out' is not true or false."),
                    };
                }
                else if (reader.ValueTextEquals("_shards"u8))
                {
                    reader.Read();
                    (failedShards, shardFailure) = Shards(ref reader);
                }
                else if (reader.ValueTextEquals("_clusters"u8))
                {
                    reader.Read();
                    (clusters, failedClusters) = Clusters(ref reader);
                }
                else if (reader.ValueTextEquals("hits"u8) && status is >= 200 and < 300)
                {
                    reader.Read();
                    hit = Hits(ref reader, idField, response);
                }
                else
                {
                    reader.Read();
                    reader.Skip();
                }
            }

            if (reader.Read())
            {
                throw new JsonException("there is more after its JSON object.");
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return $"answered HTTP {status} with an answer that is not a search's: {ex.Message}";
        }

        if (error is not null || status is < 200 or >= 300)
        {
            return $"answered HTTP {status}" + (error is null ? "." : ": " + error);
        }

        if (timedOut is null)
        {
            return $"answered HTTP {status} with an answer that is not a search's: it has no 'timed_out', which every search answers.";
        }

        if (failedClusters > 0)
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"{failedClusters} of {clusters} clusters were skipped or answered in part, so the hits are some clusters' only.");
        }

        if (failedShards > 0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{failedShards} shard(s) failed, so the hits are some shards' only") + (shardFailure is null ? "." : ": " + shardFailure);
        }

        return timedOut.Value ? "The search timed out, so the hits are what it found by then: give it more time, or leave the template's timeout out." : hit;
    }

    /// <summary>
    /// An error's <c>type: reason</c>, and its first root cause's when that says more; the error is an object, or a
    /// string from a proxy.
    /// </summary>
    private static string Error(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            return reader.GetString()!;
        }

        string? type = null;
        string? reason = null;
        string? cause = null;
        if (reader.TokenType == JsonTokenType.StartObject)
        {
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var isType = reader.ValueTextEquals("type"u8);
                var isReason = reader.ValueTextEquals("reason"u8);
                var isCause = reader.ValueTextEquals("root_cause"u8);
                reader.Read();
                if (reader.TokenType == JsonTokenType.String && isType)
                {
                    type = reader.GetString();
                }
                else if (reader.TokenType == JsonTokenType.String && isReason)
                {
                    reason = reader.GetString();
                }
                else if (reader.TokenType == JsonTokenType.StartArray && isCause)
                {
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (cause is null && reader.TokenType == JsonTokenType.StartObject)
                        {
                            cause = Error(ref reader);
                        }
                        else
                        {
                            reader.Skip();
                        }
                    }
                }
                else
                {
                    reader.Skip();
                }
            }
        }
        else
        {
            reader.Skip();
        }

        var error = type is null ? reason ?? "an error" : type + (reason is null ? string.Empty : ": " + reason);
        return cause is null || cause == error ? error : error + " (" + cause + ")";
    }

    private static (long Failed, string? Failure) Shards(ref Utf8JsonReader reader)
    {
        Expect(ref reader, JsonTokenType.StartObject, "'_shards'");
        long failed = 0;
        string? failure = null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("failed"u8))
            {
                reader.Read();
                failed = Count(ref reader, "'_shards.failed'");
            }
            else if (reader.ValueTextEquals("failures"u8))
            {
                reader.Read();
                Expect(ref reader, JsonTokenType.StartArray, "'_shards.failures'");
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (failure is null)
                    {
                        failure = ShardFailure(ref reader);
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }

        return (failed, failure);
    }

    /// <summary>One shard failure's reason; the reader ends on the failure's end.</summary>
    private static string? ShardFailure(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            return null;
        }

        string? reason = null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var isReason = reader.ValueTextEquals("reason"u8);
            reader.Read();
            if (isReason)
            {
                reason = Error(ref reader);
            }
            else
            {
                reader.Skip();
            }
        }

        return reason;
    }

    /// <summary>How many clusters a search across clusters asked, and how many of them were skipped or answered in part.</summary>
    private static (long Total, long Failed) Clusters(ref Utf8JsonReader reader)
    {
        Expect(ref reader, JsonTokenType.StartObject, "'_clusters'");
        long total = 0;
        long failed = 0;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var isTotal = reader.ValueTextEquals("total"u8);
            var isFailed = reader.ValueTextEquals("skipped"u8) || reader.ValueTextEquals("partial"u8) || reader.ValueTextEquals("failed"u8);
            reader.Read();
            if (isTotal)
            {
                total = Count(ref reader, "'_clusters.total'");
            }
            else if (isFailed)
            {
                failed += Count(ref reader, "a count of '_clusters'");
            }
            else
            {
                reader.Skip();
            }
        }

        return (total, failed);
    }

    /// <summary>Adds <c>hits.hits</c>; null when every hit has an id, else the first that has none.</summary>
    private static string? Hits(ref Utf8JsonReader reader, ReadOnlySpan<byte> idField, IServiceResponse response)
    {
        Expect(ref reader, JsonTokenType.StartObject, "'hits'");
        string? error = null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (!reader.ValueTextEquals("hits"u8))
            {
                reader.Read();
                reader.Skip();
                continue;
            }

            reader.Read();
            Expect(ref reader, JsonTokenType.StartArray, "'hits.hits'");
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                Expect(ref reader, JsonTokenType.StartObject, "a hit");
                var problem = Hit(ref reader, idField, response); // read whole, though an earlier hit failed
                error ??= problem;
            }
        }

        return error;
    }

    private static string? Hit(ref Utf8JsonReader reader, ReadOnlySpan<byte> idField, IServiceResponse response)
    {
        string? id = null;
        ReadOnlySpan<byte> rawId = default;
        var score = double.NaN;
        (bool Found, long Number, string? Text, string? Bad) field = default;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("_id"u8))
            {
                reader.Read();
                Expect(ref reader, JsonTokenType.String, "a hit's '_id'");
                rawId = reader.ValueSpan;
                id = idField.IsEmpty ? reader.GetString() : null;
            }
            else if (reader.ValueTextEquals("_score"u8))
            {
                reader.Read();
                score = reader.TokenType switch
                {
                    JsonTokenType.Number when reader.TryGetDouble(out var number) && double.IsFinite(number) => number,
                    JsonTokenType.Null => double.NaN,
                    _ => throw new JsonException("a hit's '_score' is not a finite number."),
                };
            }
            else if (reader.ValueTextEquals("_source"u8) && !idField.IsEmpty)
            {
                reader.Read();
                field = Field(ref reader, idField);
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }

        if (idField.IsEmpty)
        {
            if (id is null)
            {
                return "A hit has no _id.";
            }

            response.AddItem(id, score);
            return null;
        }

        if (!field.Found || field.Bad is not null)
        {
            return $"Hit '{Encoding.UTF8.GetString(rawId)}' has {field.Bad ?? "no"} '{Encoding.UTF8.GetString(idField)}' in its _source, where id_field says its id is: "
                + "give every document one, an int64 or a string.";
        }

        if (field.Text is null)
        {
            response.AddItem(field.Number, score);
        }
        else
        {
            response.AddItem(field.Text, score);
        }

        return null;
    }

    private static (bool Found, long Number, string? Text, string? Bad) Field(ref Utf8JsonReader reader, ReadOnlySpan<byte> idField)
    {
        Expect(ref reader, JsonTokenType.StartObject, "a hit's '_source'");
        (bool, long, string?, string?) value = default;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var match = reader.ValueTextEquals(idField);
            reader.Read();
            if (!match)
            {
                reader.Skip();
            }
            else if (reader.TokenType == JsonTokenType.String)
            {
                value = (true, 0, reader.GetString(), null);
            }
            else if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var number))
            {
                value = (true, number, null, null);
            }
            else
            {
                value = (true, 0, null, reader.TokenType == JsonTokenType.Number ? "a number that is not an int64 as" : "a value that is no id as");
                reader.Skip();
            }
        }

        return value;
    }

    private static long Count(ref Utf8JsonReader reader, string what) =>
        reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var count) && count >= 0 ? count : throw new JsonException(what + " is not a count.");

    private static void Expect(ref Utf8JsonReader reader, JsonTokenType token, string what)
    {
        if (reader.TokenType != token)
        {
            throw new JsonException(what + token switch
            {
                JsonTokenType.StartObject => " is not an object.",
                JsonTokenType.StartArray => " is not an array.",
                _ => " is not a string.",
            });
        }
    }
}
