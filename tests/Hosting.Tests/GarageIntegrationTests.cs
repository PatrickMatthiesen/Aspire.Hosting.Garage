using System.Collections.Concurrent;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Garage.Hosting.Tests;

public sealed partial class GarageIntegrationTests
{
    [Fact]
    public async Task ExistingStorageSampleOnlyListsTheConfiguredBuckets()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var requests = new ConcurrentQueue<(string Method, string? Path, string ListType, string MaxKeys, bool Signed)>();
        await using var s3 = WebApplication.CreateSlimBuilder().Build();
        s3.Urls.Add("http://127.0.0.1:0");
        s3.Run(async context =>
        {
            var request = context.Request;
            var authorization = request.Headers.Authorization.ToString();
            var signed = authorization.StartsWith("AWS4-HMAC-SHA256 Credential=test-id/", StringComparison.Ordinal)
                && authorization.Contains("/garage/s3/aws4_request", StringComparison.Ordinal);
            requests.Enqueue((request.Method, request.Path.Value?.TrimEnd('/'), request.Query["list-type"].ToString(),
                request.Query["max-keys"].ToString(), signed));
            context.Response.ContentType = "application/xml";
            await context.Response.WriteAsync("""
                <ListBucketResult xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
                  <IsTruncated>false</IsTruncated><KeyCount>0</KeyCount>
                </ListBucketResult>
                """);
        });
        await s3.StartAsync(timeout.Token);

        using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.AppHost>(
            ["--UseExistingStorage=true", "--PhotosBucket=trip-photos", "--DocumentsBucket=private-documents",
             $"--Parameters:existing-storage-url={s3.Urls.Single()}", "--Parameters:existing-storage-region=garage",
             "--Parameters:existing-storage-access-key-id=test-id", "--Parameters:existing-storage-secret-access-key=test-secret"], timeout.Token);
        Assert.Empty(builder.Resources.OfType<ContainerResource>());
        Assert.All(builder.Resources.OfType<ParameterResource>(), parameter => Assert.StartsWith("existing-storage-", parameter.Name));
        await using var app = await builder.BuildAsync(timeout.Token);
        await app.StartAsync(timeout.Token);
        var probe = await app.ResourceNotifications.WaitForResourceAsync("probe",
            update => update.Snapshot.ExitCode is not null || update.Snapshot.State?.Text == KnownResourceStates.FailedToStart,
            timeout.Token);
        Assert.Equal(0, probe.Snapshot.ExitCode);
        Assert.Equal([("GET", "/trip-photos", "2", "1", true), ("GET", "/private-documents", "2", "1", true)],
            requests.ToArray());
    }

    [GarageIntegrationFact]
    public async Task SampleProbeCompletesAuthenticatedS3RoundTrip()
    {
        const string probeName = "probe";
        var testTimeout = TimeSpan.FromMinutes(5);
        using var timeout = new CancellationTokenSource(testTimeout);
        using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.AppHost>(
            ["--UseExistingStorage=false", "--UseEphemeralStorage=true", "--UseLegacySharedKey=false",
             "--TestReadOnlyBucket=false", "--AllowNewKeysOnExistingBuckets=false"], timeout.Token);
        await using var app = await builder.BuildAsync(timeout.Token);
        var notifications = app.ResourceNotifications;

        string DescribeResource(string resourceName) => notifications.TryGetCurrentState(resourceName, out var resource)
            ? $"{resourceName}: {DescribeSnapshot(resource.Snapshot)}"
            : $"{resourceName}: no state reported";

        static bool HasExited(string? state) => state == KnownResourceStates.Exited || state == KnownResourceStates.Finished;

        ResourceEvent probe;
        try
        {
            await app.StartAsync(timeout.Token);
            probe = await notifications.WaitForResourceAsync(probeName, static update =>
            {
                var state = update.Snapshot.State?.Text;
                return HasExited(state) || state == KnownResourceStates.FailedToStart || state == KnownResourceStates.RuntimeUnhealthy;
            }, timeout.Token);
        }
        catch (OperationCanceledException exception) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException($"The sample probe did not complete within {testTimeout}. " +
                $"{DescribeResource(probeName)}; {DescribeResource("storage")}; {DescribeResource("storage-provisioner")}.", exception);
        }

        Assert.True(HasExited(probe.Snapshot.State?.Text) && probe.Snapshot.ExitCode == 0,
            $"Expected the authenticated S3 probe to exit with code 0. {probeName}: {DescribeSnapshot(probe.Snapshot)}; " +
            $"{DescribeResource("storage")}; {DescribeResource("storage-provisioner")}.");

        var logs = app.Services.GetRequiredService<ResourceLoggerService>();
        var batches = await logs.GetAllAsync(probe.Resource).ToListAsync(timeout.Token);
        var lines = batches.SelectMany(batch => batch);
        foreach (var bucket in new[] { "sample-photos", "sample-documents" })
            Assert.Contains(lines, line => line.Content.Contains("GARAGE_PROBE_OK: authenticated S3 PUT/GET")
                && line.Content.Contains($" in {bucket}"));
    }

    private static string DescribeSnapshot(CustomResourceSnapshot snapshot) =>
        $"state {snapshot.State?.Text ?? "unknown"}, exit code {snapshot.ExitCode?.ToString() ?? "unavailable"}";

    internal sealed class GarageIntegrationFactAttribute : FactAttribute
    {
        public GarageIntegrationFactAttribute()
        {
            if (!string.Equals(Environment.GetEnvironmentVariable("GARAGE_INTEGRATION_TESTS"), "true", StringComparison.OrdinalIgnoreCase))
            {
                Skip = "Set GARAGE_INTEGRATION_TESTS=true to run the Docker integration test.";
            }
        }
    }
}
