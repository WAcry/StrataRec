using System.Globalization;
using System.Text.Json;
using StrataRec.Core.Services;

namespace StrataRec.Elasticsearch;

/// <summary>Reads a search's answer, cut by its <c>filter_path</c> to the hits' ids and scores, the shards and the error.</summary>
internal static class ElasticsearchHits
{
    /// <summary>Adds the hits to <paramref name="response"/> in their order; null when the search succeeded on every shard, else why not.</summary>
    public static string? Read(ReadOnlySpan<byte> body, int status, string idField, IServiceResponse response)
    {
        var reader = new Utf8JsonReader(body);
        string? error = null;
        string? hit = null;
        long failed = 0;
        string? failure = null;
        var timedOut = false;
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return $"answered HTTP {status} without a JSON object.";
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
                    timedOut = reader.TokenType == JsonTokenType.True;
                }
                else if (reader.ValueTextEquals("_shards"u8))
                {
                    reader.Read();
                    (failed, failure) = Shards(ref reader);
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
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return $"answered HTTP {status} with a body that is not JSON: {ex.Message}";
        }

        if (status is < 200 or >= 300)
        {
            return $"answered HTTP {status}" + (error is null ? "." : ": " + error);
        }

        if (failed > 0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{failed} shard(s) failed, so the hits are some shards' only") + (failure is null ? "." : ": " + failure);
        }

        return timedOut ? "The search timed out, so the hits are what it found by then: give it more time, or leave the template's timeout out." : hit;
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
        long failed = 0;
        string? failure = null;
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            return (0, null);
        }

        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("failed"u8))
            {
                reader.Read();
                failed = reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var n) ? n : 0;
            }
            else if (reader.ValueTextEquals("failures"u8))
            {
                reader.Read();
                if (reader.TokenType == JsonTokenType.StartArray)
                {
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
                    reader.Skip();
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

    /// <summary>Adds <c>hits.hits</c>; null when every hit has an id, else the first that has none.</summary>
    private static string? Hits(ref Utf8JsonReader reader, string idField, IServiceResponse response)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            return null;
        }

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
            if (reader.TokenType != JsonTokenType.StartArray)
            {
                reader.Skip();
                continue;
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
            {
                var problem = Hit(ref reader, idField, response);
                error ??= problem;
            }
        }

        return error;
    }

    private static string? Hit(ref Utf8JsonReader reader, string idField, IServiceResponse response)
    {
        string? id = null;
        var score = double.NaN;
        long number = 0;
        string? text = null;
        var found = false;
        string? bad = null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("_id"u8))
            {
                reader.Read();
                id = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
            }
            else if (reader.ValueTextEquals("_score"u8))
            {
                reader.Read();
                score = reader.TokenType == JsonTokenType.Number ? reader.GetDouble() : double.NaN;
            }
            else if (reader.ValueTextEquals("_source"u8) && idField != "_id")
            {
                reader.Read();
                (found, number, text, bad) = Field(ref reader, idField);
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }

        if (idField == "_id")
        {
            if (id is null)
            {
                return "A hit has no _id.";
            }

            response.AddItem(id, score);
            return null;
        }

        if (!found || bad is not null)
        {
            return $"Hit '{id}' has {bad ?? "no"} '{idField}' in its _source, where id_field says its id is: give every document one, an int64 or a string.";
        }

        if (text is null)
        {
            response.AddItem(number, score);
        }
        else
        {
            response.AddItem(text, score);
        }

        return null;
    }

    private static (bool Found, long Number, string? Text, string? Bad) Field(ref Utf8JsonReader reader, string idField)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            return default;
        }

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
}
