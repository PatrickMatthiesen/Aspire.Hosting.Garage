using System.Data.Common;
using System.Security.Cryptography;
using Amazon.S3;
using Amazon.S3.Model;

await CheckBucketAsync("photos");
await CheckBucketAsync("documents");

async Task CheckBucketAsync(string name)
{
    var connectionString = Environment.GetEnvironmentVariable($"ConnectionStrings__{name}")
        ?? throw new InvalidOperationException($"Missing Garage connection string for {name}.");
    var values = new DbConnectionStringBuilder { ConnectionString = connectionString };
    string Get(string key) => (string)values[key];

    using var client = new AmazonS3Client(Get("AccessKeyId"), Get("SecretAccessKey"), new AmazonS3Config
    {
        ServiceURL = Get("ServiceUrl"),
        AuthenticationRegion = Get("Region"),
        ForcePathStyle = bool.Parse(Get("ForcePathStyle"))
    });

    var bucket = Get("BucketName");
    if (!args.Contains("--round-trip"))
    {
        await client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = bucket, MaxKeys = 1 });
        Console.WriteLine($"GARAGE_PROBE_OK: authenticated S3 LIST succeeded in {bucket}");
        return;
    }

    var bytes = RandomNumberGenerator.GetBytes(1_217_141);
    var key = "integration-probe/" + Guid.NewGuid().ToString("N");
    using var input = new MemoryStream(bytes);
    await client.PutObjectAsync(new PutObjectRequest
    {
        BucketName = bucket,
        Key = key,
        InputStream = input,
        UseChunkEncoding = false,
        ChecksumAlgorithm = ChecksumAlgorithm.SHA256
    });

    try
    {
        using var result = await client.GetObjectAsync(bucket, key);
        using var output = new MemoryStream();
        await result.ResponseStream.CopyToAsync(output);
        if (!bytes.SequenceEqual(output.ToArray()))
        {
            throw new InvalidDataException($"S3 roundtrip mismatch for {bucket}.");
        }
    }
    finally
    {
        await client.DeleteObjectAsync(bucket, key);
    }

    Console.WriteLine($"GARAGE_PROBE_OK: authenticated S3 PUT/GET matched all {bytes.Length} bytes in {bucket}");
}
