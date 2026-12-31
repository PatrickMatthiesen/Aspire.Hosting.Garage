using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Garage.Client;
using GarageProvisioner;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Garage.Hosting.Tests;

public sealed partial class GarageIntegrationTests
{
    [GarageIntegrationFact]
    public async Task SampleBucketKeysEnforceIsolationAndReadOnlyPermissions()
    {
        const string photosBucket = "sample-photos";
        const string documentsBucket = "sample-documents";
        const string archiveBucket = "sample-archive";
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var cancellationToken = timeout.Token;
        using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.AppHost>(
            ["--UseExistingStorage=false", "--UseEphemeralStorage=true", "--TestReadOnlyBucket=true",
             "--UseLegacySharedKey=false", "--AllowNewKeysOnExistingBuckets=false"], cancellationToken);
        var storage = Assert.Single(builder.Resources.OfType<GarageResource>());
        await using var app = await builder.BuildAsync(cancellationToken);
        await app.StartAsync(cancellationToken);
        await app.ResourceNotifications.WaitForResourceHealthyAsync(storage.Name, cancellationToken);

        var s3Endpoint = app.GetEndpoint(storage.Name, GarageResource.S3EndpointName);
        var clientBuilder = Host.CreateApplicationBuilder();
        var photosConnection = await GetBucketConnectionAsync("photos", photosBucket);
        var documentsConnection = await GetBucketConnectionAsync("documents", documentsBucket);
        var archiveConnection = await GetBucketConnectionAsync("archive", archiveBucket);
        using var host = clientBuilder.Build();
        var photos = host.Services.GetRequiredKeyedService<GarageBucket>("photos").Client;
        Assert.Equal(RequestChecksumCalculation.WHEN_REQUIRED, photos.Config.RequestChecksumCalculation);
        var documents = host.Services.GetRequiredKeyedService<GarageBucket>("documents").Client;
        var archive = host.Services.GetRequiredKeyedService<GarageBucket>("archive").Client;
        var health = await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync(cancellationToken);
        Assert.Equal(3, health.Entries.Count);
        Assert.Equal(HealthStatus.Healthy, health.Status);

        var objectKey = $"permission-test/{Guid.NewGuid():N}";
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(photos, photosBucket)).HttpStatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ListAsync(photos, photosBucket)).HttpStatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ListAsync(documents, documentsBucket)).HttpStatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ListAsync(archive, archiveBucket)).HttpStatusCode);

        await AssertDeniedAsync(() => ListAsync(photos, documentsBucket));
        await AssertDeniedAsync(() => PutAsync(photos, documentsBucket));
        await AssertDeniedAsync(() => PutAsync(archive, archiveBucket));

        using var admin = new HttpClient { BaseAddress = app.GetEndpoint(storage.Name, GarageResource.AdminEndpointName) };
        var adminToken = await storage.AdminToken.GetValueAsync(cancellationToken)
            ?? throw new InvalidOperationException("The disposable Garage instance has no admin token.");
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        foreach (var (connection, bucketName, canWrite) in new[]
        {
            (photosConnection, photosBucket, true),
            (documentsConnection, documentsBucket, true),
            (archiveConnection, archiveBucket, false)
        })
        {
            var accessKeyId = Uri.EscapeDataString((string)connection["AccessKeyId"]);
            using var response = await admin.GetAsync($"v2/GetKeyInfo?id={accessKeyId}", cancellationToken);
            response.EnsureSuccessStatusCode();
            using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var key = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken);
            var permissions = Assert.Single(key.RootElement.GetProperty("buckets").EnumerateArray()).GetProperty("permissions");
            Assert.True(permissions.GetProperty("read").GetBoolean(), $"Expected read permission for {bucketName}.");
            Assert.Equal(canWrite, permissions.GetProperty("write").GetBoolean());
            Assert.False(permissions.GetProperty("owner").GetBoolean(), $"Unexpected owner permission for {bucketName}.");
        }

        async Task<DbConnectionStringBuilder> GetBucketConnectionAsync(string name, string bucketName)
        {
            var connectionString = await app.GetConnectionStringAsync(name, cancellationToken)
                ?? throw new InvalidOperationException($"Missing Garage connection string for {name}.");
            var connection = new DbConnectionStringBuilder { ConnectionString = connectionString };
            Assert.Equal(bucketName, (string)connection["BucketName"]);
            Assert.Equal(s3Endpoint, new Uri((string)connection["ServiceUrl"]));
            clientBuilder.Configuration[$"ConnectionStrings:{name}"] = connectionString;
            clientBuilder.AddGarageBucket(name, addHealthCheck: true, configureClient: config =>
                config.RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED);
            return connection;
        }

        Task<ListObjectsV2Response> ListAsync(IAmazonS3 client, string bucketName) =>
            client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = bucketName, MaxKeys = 1 }, cancellationToken);

        Task<PutObjectResponse> PutAsync(IAmazonS3 client, string bucketName) =>
            client.PutObjectAsync(new PutObjectRequest
            {
                BucketName = bucketName,
                Key = objectKey,
                ContentBody = "Garage permission test",
                UseChunkEncoding = false
            }, cancellationToken);

        static async Task AssertDeniedAsync(Func<Task> request)
        {
            var failure = await Assert.ThrowsAsync<AmazonS3Exception>(request);
            Assert.Equal(HttpStatusCode.Forbidden, failure.StatusCode);
            Assert.Equal("AccessDenied", failure.ErrorCode);
        }
    }

    [GarageIntegrationFact]
    public async Task LegacyMigrationRequiresOptInAndPreservesTheOriginalKey()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.AppHost>(
            ["--UseExistingStorage=false", "--UseEphemeralStorage=true", "--UseLegacySharedKey=true",
             "--TestReadOnlyBucket=false", "--AllowNewKeysOnExistingBuckets=false"], token);
        var storage = Assert.Single(builder.Resources.OfType<GarageResource>());
        await using var app = await builder.BuildAsync(token);
        await app.StartAsync(token);
        await app.ResourceNotifications.WaitForResourceHealthyAsync(storage.Name, token);

        var settings = new Dictionary<string, string>
        {
            ["GARAGE_ADMIN_URL"] = app.GetEndpoint(storage.Name, GarageResource.AdminEndpointName).AbsoluteUri,
            ["GARAGE_ADMIN_TOKEN"] = (await storage.AdminToken.GetValueAsync(token))!,
            ["GARAGE_CAPACITY_BYTES"] = "1000000000",
            ["GARAGE_PROVISION_LAYOUT"] = "false",
            ["GARAGE_BUCKET_GRANTS"] = """[{"bucketName":"sample-photos","access":"ReadOnly"}]""",
            ["GARAGE_BUCKET_0_ACCESS_KEY_ID"] = "GK" + Guid.NewGuid().ToString("N")[..24],
            ["GARAGE_BUCKET_0_SECRET_ACCESS_KEY"] = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
        };
        using var http = GarageAdminClient.CreateHttpClient(GarageProvisioningOptions.FromEnvironment(settings));
        var admin = new GarageAdminClient(http);
        Task Apply() => admin.EnsureBucketsAsync(GarageProvisioningOptions.FromEnvironment(settings), token);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(Apply);
        Assert.Contains("existing grants", error.Message);
        settings["GARAGE_ALLOW_NEW_KEYS_ON_EXISTING_BUCKETS"] = "true";
        await Apply();
        settings["GARAGE_ALLOW_NEW_KEYS_ON_EXISTING_BUCKETS"] = "false";
        await Apply();

        var original = new DbConnectionStringBuilder { ConnectionString = await app.GetConnectionStringAsync("photos", token) };
        using var client = new AmazonS3Client((string)original["AccessKeyId"], (string)original["SecretAccessKey"],
            new AmazonS3Config
            {
                ServiceURL = app.GetEndpoint(storage.Name, GarageResource.S3EndpointName).AbsoluteUri,
                AuthenticationRegion = (string)original["Region"],
                ForcePathStyle = true
            });
        foreach (var name in new[] { "sample-photos", "sample-documents" })
        {
            var response = await client.HeadBucketAsync(new HeadBucketRequest { BucketName = name }, token);
            Assert.Equal(HttpStatusCode.OK, response.HttpStatusCode);
        }
    }
}
