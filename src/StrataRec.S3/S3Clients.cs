using System.Net;
using Amazon.Runtime;
using Amazon.S3;

namespace StrataRec.S3;

internal static class S3Clients
{
    private static readonly Lazy<IAmazonS3> Shared = new(Create, LazyThreadSafetyMode.PublicationOnly);

    /// <summary>
    /// One client per process, configured as the AWS SDK configures itself (credentials, region and endpoint from the
    /// environment and the profile). Checksums are computed only where S3 requires them, which S3-compatible stores
    /// accept; a custom endpoint (<c>AWS_ENDPOINT_URL_S3</c>, <c>AWS_ENDPOINT_URL</c>) is addressed by path, as MinIO and
    /// most other S3-compatible stores need.
    /// </summary>
    public static IAmazonS3 Default => Shared.Value;

    private static IAmazonS3 Create()
    {
        var config = new AmazonS3Config
        {
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        };
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AWS_ENDPOINT_URL_S3"))
            || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AWS_ENDPOINT_URL")))
        {
            config.ForcePathStyle = true;
        }

        try
        {
            return new AmazonS3Client(config);
        }
        catch (AmazonClientException ex)
        {
            throw new AmazonClientException(
                $"the AWS SDK cannot configure an S3 client ({ex.Message}); set AWS_REGION or a region in the AWS profile, " +
                "and AWS_ENDPOINT_URL_S3 for an S3-compatible store", ex);
        }
    }
}

internal static class S3Errors
{
    /// <summary>Whether <paramref name="ex"/> is a failure of the store, not a cancellation of the caller.</summary>
    public static bool Failed(Exception ex, CancellationToken cancellationToken) =>
        ex is AmazonServiceException or AmazonClientException or HttpRequestException or IOException
        || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    public static bool IsNotFound(AmazonS3Exception ex) => ex.StatusCode == HttpStatusCode.NotFound && ex.ErrorCode != "NoSuchBucket";

    /// <summary>A failure of <paramref name="doing"/> at <paramref name="location"/>, as the release store contract says.</summary>
    public static Exception Wrap(Exception ex, string doing, string location) => ex switch
    {
        AmazonS3Exception { StatusCode: HttpStatusCode.Forbidden } s3 =>
            new UnauthorizedAccessException($"S3 denied {doing} {location}: {s3.Message}", s3),
        AmazonS3Exception { ErrorCode: "NoSuchBucket" } s3 =>
            new DirectoryNotFoundException($"The bucket of {location} does not exist: {s3.Message}", s3),
        OperationCanceledException => new IOException($"S3 did not answer {doing} {location} in time.", ex),
        _ => new IOException($"S3 failed {doing} {location}: {ex.Message}", ex),
    };
}
