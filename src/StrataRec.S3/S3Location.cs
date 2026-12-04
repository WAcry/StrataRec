namespace StrataRec.S3;

/// <summary>An object or a prefix in a bucket, written <c>s3://bucket/key</c>.</summary>
internal readonly record struct S3Location(string Bucket, string Key)
{
    public const string Scheme = "s3://";

    /// <exception cref="ArgumentException"><paramref name="text"/> is not <c>s3://bucket[/key]</c>.</exception>
    public static S3Location Parse(string text, string parameter)
    {
        ArgumentNullException.ThrowIfNull(text, parameter);
        if (!text.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"'{text}' is not an S3 URI: write s3://<bucket>/<key>.", parameter);
        }

        var rest = text[Scheme.Length..];
        var slash = rest.IndexOf('/', StringComparison.Ordinal);
        var bucket = slash < 0 ? rest : rest[..slash];
        if (bucket.Length == 0)
        {
            throw new ArgumentException($"'{text}' names no bucket: write s3://<bucket>/<key>.", parameter);
        }

        return new S3Location(bucket, slash < 0 ? string.Empty : rest[(slash + 1)..]);
    }

    /// <summary>The key as a prefix of keys under it: empty, or ending with one '/'.</summary>
    public string Prefix => Key.TrimEnd('/') is { Length: > 0 } trimmed ? trimmed + "/" : string.Empty;

    public string Of(string key) => Scheme + Bucket + "/" + key;

    public override string ToString() => Of(Key);
}
