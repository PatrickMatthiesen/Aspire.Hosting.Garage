using System.Data.Common;
using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Garage.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Garage.Hosting.Tests;

public sealed class GarageClientTests
{
    private const string AccessKey = "test-access-key";
    private const string SecretKey = "test;secret-key";
    private const string Endpoint = "http://127.0.0.1:1";
    private const string Region = "test-garage-region";

    [Fact]
    public async Task RegistersSeparateKeyedSingletonsAndDisposesTheirClients()
    {
        var builder = CreateBuilder();
        builder.Configuration["ConnectionStrings:photos"] = ConnectionString("trip-photos").ConnectionString;
        var documentsConnection = ConnectionString("private-documents");
        documentsConnection["ForcePathStyle"] = false;
        builder.Configuration["ConnectionStrings:documents"] = documentsConnection.ConnectionString;

        Assert.Same(builder, builder.AddGarageBucket("photos"));
        builder.AddGarageBucket("documents", addHealthCheck: false);

        GarageBucket photos;
        GarageBucket documents;
        using (var host = builder.Build())
        {
            photos = host.Services.GetRequiredKeyedService<GarageBucket>("photos");
            Assert.Same(photos, host.Services.GetRequiredKeyedService<GarageBucket>("photos"));
            Assert.Equal("trip-photos", photos.BucketName);
            Assert.Null(host.Services.GetService<GarageBucket>());
            Assert.Null(host.Services.GetService<HealthCheckService>());

            documents = host.Services.GetRequiredKeyedService<GarageBucket>("documents");
            Assert.Equal("private-documents", documents.BucketName);
            Assert.NotSame(photos.Client, documents.Client);

            var config = Assert.IsType<AmazonS3Config>(photos.Client.Config);
            Assert.Equal(new Uri(Endpoint), new Uri(config.ServiceURL));
            Assert.Equal(Region, config.AuthenticationRegion);
            Assert.True(config.ForcePathStyle);
            Assert.False(Assert.IsType<AmazonS3Config>(documents.Client.Config).ForcePathStyle);
        }

        await Assert.ThrowsAsync<ObjectDisposedException>(() => photos.Client.HeadBucketAsync(
            new HeadBucketRequest { BucketName = photos.BucketName }, CancellationToken.None));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => documents.Client.HeadBucketAsync(
            new HeadBucketRequest { BucketName = documents.BucketName }, CancellationToken.None));
    }

    [Theory]
    [InlineData("trip-photos", "trip_photos")]
    [InlineData("1Trip--Photos", "_1Trip_Photos")]
    [InlineData("trip__photos", "trip_photos")]
    public void ReadsThePortableConnectionNameWhenTheLogicalNameIsAbsent(string name, string portableName)
    {
        var builder = CreateBuilder();
        builder.Configuration[$"ConnectionStrings:{portableName}"] = ConnectionString("trip-photos").ConnectionString;
        builder.AddGarageBucket(name);

        using var host = builder.Build();
        Assert.Equal("trip-photos", host.Services.GetRequiredKeyedService<GarageBucket>(name).BucketName);
        Assert.Null(host.Services.GetKeyedService<GarageBucket>(portableName));
    }

    [Fact]
    public void GivesTheLogicalConnectionNamePrecedenceOverThePortableName()
    {
        var builder = CreateBuilder();
        builder.Configuration["ConnectionStrings:trip-photos"] = ConnectionString("original-bucket").ConnectionString;
        builder.Configuration["ConnectionStrings:trip_photos"] = ConnectionString("portable-bucket").ConnectionString;
        builder.AddGarageBucket("trip-photos");

        using var host = builder.Build();
        Assert.Equal("original-bucket", host.Services.GetRequiredKeyedService<GarageBucket>("trip-photos").BucketName);
    }

    [Fact]
    public void RejectsMissingConfigurationDuringRegistration()
    {
        var error = Assert.Throws<InvalidOperationException>(() => CreateBuilder().AddGarageBucket("photos"));
        Assert.Contains("photos", error.Message);
    }

    [Theory]
    [InlineData("ServiceUrl", "relative/path")]
    [InlineData("ServiceUrl", "ftp://127.0.0.1")]
    [InlineData("ServiceUrl", "https://test-access-key:test-secret-token@127.0.0.1")]
    [InlineData("AccessKeyId", " ")]
    [InlineData("SecretAccessKey", " ")]
    [InlineData("Region", null)]
    [InlineData("ForcePathStyle", "yes")]
    [InlineData("BucketName", "../photos")]
    public void RejectsInvalidFieldsDuringRegistrationWithoutExposingValues(string field, string? value)
    {
        var connection = ConnectionString("trip-photos");
        connection[field] = value;
        var builder = CreateBuilder();
        builder.Configuration["ConnectionStrings:photos"] = connection.ConnectionString;

        var error = Assert.Throws<InvalidOperationException>(() => builder.AddGarageBucket("photos"));
        Assert.Contains(field, error.Message);
        Assert.DoesNotContain("test-secret-token", error.ToString());
        AssertRedacted(error);
    }

    [Fact]
    public void RejectsMalformedConnectionStringsWithoutExposingValues()
    {
        var builder = CreateBuilder();
        builder.Configuration["ConnectionStrings:photos"] = $"AccessKeyId={AccessKey};SecretAccessKey=\"{SecretKey}";

        var error = Assert.Throws<InvalidOperationException>(() => builder.AddGarageBucket("photos"));
        AssertRedacted(error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OptionalHealthCheckMakesASignedHeadRequestAndRedactsFailures(bool succeeds)
    {
        var builder = CreateBuilder();
        builder.Configuration["ConnectionStrings:photos"] = ConnectionString("trip-photos").ConnectionString;
        builder.Configuration["ConnectionStrings:documents"] = ConnectionString("private-documents").ConnectionString;
        builder.AddGarageBucket("photos", addHealthCheck: true);
        builder.AddGarageBucket("documents");

        using var host = builder.Build();
        var requests = new List<(HttpMethod Method, string Url, string? Authorization)>();
        UseFakeS3(host, (request, _) =>
        {
            request.Headers.TryGetValues("Authorization", out var authorization);
            requests.Add((request.Method, request.RequestUri!.AbsoluteUri, authorization?.Single()));
            return succeeds
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))
                : Task.FromException<HttpResponseMessage>(new InvalidOperationException($"{AccessKey}:{SecretKey}"));
        });

        var report = await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync(CancellationToken.None);

        var entry = Assert.Single(report.Entries);
        Assert.Equal("garage-photos", entry.Key);
        Assert.Equal(succeeds ? HealthStatus.Healthy : HealthStatus.Unhealthy, entry.Value.Status);
        Assert.Null(entry.Value.Exception);
        Assert.Empty(entry.Value.Data);
        if (!succeeds)
        {
            Assert.Equal("Garage bucket check failed.", entry.Value.Description);
        }

        var request = Assert.Single(requests);
        Assert.Equal(HttpMethod.Head, request.Method);
        Assert.Equal($"{Endpoint}/trip-photos/", request.Url);
        Assert.Contains($"Credential={AccessKey}/", request.Authorization);
        Assert.Contains($"/{Region}/s3/aws4_request", request.Authorization);
    }

    [Fact]
    public async Task CancellationReachesTheInFlightHealthCheckRequest()
    {
        var builder = CreateBuilder();
        builder.Configuration["ConnectionStrings:photos"] = ConnectionString("trip-photos").ConnectionString;
        builder.AddGarageBucket("photos", addHealthCheck: true);

        using var host = builder.Build();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        UseFakeS3(host, async (_, token) =>
        {
            requestStarted.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var check = host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync(cancellation.Token);
        await requestStarted.Task.WaitAsync(cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check);
    }

    private static HostApplicationBuilder CreateBuilder() => new(new HostApplicationBuilderSettings { DisableDefaults = true });

    private static DbConnectionStringBuilder ConnectionString(string bucketName) => new()
    {
        ["ServiceUrl"] = Endpoint,
        ["AccessKeyId"] = AccessKey,
        ["SecretAccessKey"] = SecretKey,
        ["Region"] = Region,
        ["ForcePathStyle"] = true,
        ["BucketName"] = bucketName
    };

    private static void AssertRedacted(InvalidOperationException error)
    {
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(AccessKey, error.ToString());
        Assert.DoesNotContain(SecretKey, error.ToString());
    }

    private static void UseFakeS3(IHost host, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
    {
        var client = host.Services.GetRequiredKeyedService<GarageBucket>("photos").Client;
        var config = Assert.IsType<AmazonS3Config>(client.Config);
        config.HttpClientFactory = new FakeS3Factory(send);
        config.MaxErrorRetry = 0;
    }

    private sealed class FakeS3Factory(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : Amazon.Runtime.HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig clientConfig) => new(new FakeS3Handler(send));

        public override bool UseSDKHttpClientCaching(IClientConfig clientConfig) => false;

        public override bool DisposeHttpClientsAfterUse(IClientConfig clientConfig) => true;
    }

    private sealed class FakeS3Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }
}
