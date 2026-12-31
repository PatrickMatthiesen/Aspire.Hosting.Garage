using Amazon.S3;

namespace Garage.Client;

/// <summary>Provides the S3 client and bucket name for a configured Garage bucket.</summary>
public sealed class GarageBucket : IDisposable
{
    internal GarageBucket(IAmazonS3 client, string bucketName)
    {
        Client = client;
        BucketName = bucketName;
    }

    /// <summary>The S3 client owned by this service and disposed with the service provider.</summary>
    public IAmazonS3 Client { get; }

    /// <summary>The bucket name to use in S3 requests.</summary>
    public string BucketName { get; }

    public void Dispose() => Client.Dispose();
}
