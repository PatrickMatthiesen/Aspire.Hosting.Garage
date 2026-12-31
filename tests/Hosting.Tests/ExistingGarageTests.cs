using System.Data.Common;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Garage.Hosting.Tests;

public sealed class ExistingGarageTests
{
    [Fact]
    public async Task ExistingParametersRoundTripThroughTheClient()
    {
        var builder = DistributedApplication.CreateBuilder();
        const string secret = "test;secret-key'\" ";
        builder.Configuration["Parameters:existing-storage-url"] = "https://s3.example.test/path;part";
        builder.Configuration["Parameters:existing-storage-region"] = "garage";
        builder.Configuration["Parameters:existing-storage-access-key-id"] = "id;with=delimiter";
        builder.Configuration["Parameters:existing-storage-secret-access-key"] = secret;
        var photos = builder.AddExistingGarage("storage").AddBucket("photos", "trip-photos");
        var consumer = builder.AddExecutable("consumer", "dotnet", ".").WithReference(photos);
        using var app = builder.Build();
        var execution = await ExecutionConfigurationBuilder.Create(consumer.Resource)
            .WithEnvironmentVariablesConfig()
            .BuildAsync(new(DistributedApplicationOperation.Run), NullLogger.Instance, CancellationToken.None);
        var connection = execution.EnvironmentVariables.ToDictionary()["ConnectionStrings__photos"];
        var client = Host.CreateApplicationBuilder();
        client.Configuration["ConnectionStrings:photos"] = connection;
        client.AddGarageBucket("photos");
        var values = new DbConnectionStringBuilder { ConnectionString = connection };
        Assert.Equal(secret, values["SecretAccessKey"]);
        Assert.Equal("id;with=delimiter", values["AccessKeyId"]);
        Assert.Equal("https://s3.example.test/path;part", values["ServiceUrl"]);
    }

    [Fact]
    public async Task ManifestPublishesBucketAndParametersWithoutAServer()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.json");
        try
        {
            var builder = DistributedApplication.CreateBuilder(
                ["--operation", "publish", "--publisher", "manifest", "--output-path", path]);
            var storage = builder.AddExistingGarage("storage");
            var photos = storage.AddBucket("photos", "trip-photos");
            builder.AddExecutable("consumer", "dotnet", ".").WithReference(photos);

            using var app = builder.Build();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await app.RunAsync(timeout.Token);

            using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            var resources = manifest.RootElement.GetProperty("resources");
            Assert.False(resources.TryGetProperty("storage", out _));
            Assert.DoesNotContain(resources.EnumerateObject(), entry => entry.Value.TryGetProperty("error", out _));
            Assert.Equal(photos.Resource.ConnectionStringExpression.ValueExpression,
                resources.GetProperty("photos").GetProperty("connectionString").GetString());
            foreach (var name in new[] { "existing-storage-access-key-id", "existing-storage-secret-access-key" })
            {
                var input = resources.GetProperty(name).GetProperty("inputs").GetProperty("value");
                Assert.True(input.GetProperty("secret").GetBoolean());
            }
            Assert.Equal("{photos.connectionString}",
                resources.GetProperty("consumer").GetProperty("env").GetProperty("ConnectionStrings__photos").GetString());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ExistingResourcesDoNotBlockConsumerStartup()
    {
        var builder = DistributedApplication.CreateBuilder();
        var storage = builder.AddExistingGarage("storage", builder.AddParameter("url"), builder.AddParameter("region"),
            builder.AddParameter("key", secret: true), builder.AddParameter("secret", secret: true));
        var photos = storage.AddBucket("photos", "trip-photos");
        var connection = builder.AddConnectionString("alias", ReferenceExpression.Create($"{photos}"));
        var consumer = builder.AddExecutable("consumer", "dotnet", ".").WaitFor(storage).WaitFor(photos);

        using var app = builder.Build();
        Assert.Empty(connection.Resource.Annotations.OfType<WaitAnnotation>());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await app.ResourceNotifications.WaitForDependenciesAsync(consumer.Resource, timeout.Token);
    }

    [Fact]
    public async Task WithReferenceSuppliesOnlyBucketSettingsWithoutProvisioning()
    {
        var builder = DistributedApplication.CreateBuilder(["--operation", "publish"]);
        builder.Configuration["Parameters:url"] = "https://s3.example.test:9443";
        builder.Configuration["Parameters:region"] = "private-region";
        builder.Configuration["Parameters:key"] = "test-id";
        builder.Configuration["Parameters:secret"] = "test-secret";
        var storage = builder.AddExistingGarage("storage", builder.AddParameter("url"), builder.AddParameter("region"),
            builder.AddParameter("key", secret: true), builder.AddParameter("secret", secret: true));
        var photos = storage.AddBucket("photos", "trip-photos");
        var documents = storage.AddBucket("documents", "private-documents");
        var consumer = builder.AddExecutable("consumer", "dotnet", ".")
            .WithReference(photos).WithReference(documents);

        using var app = builder.Build();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        await builder.Eventing.PublishAsync(new BeforeStartEvent(app.Services, model));
        Assert.Empty(model.Resources.OfType<ContainerResource>());
        Assert.Equal(["key", "region", "secret", "url"], model.Resources.OfType<ParameterResource>().Select(p => p.Name).Order());
        Assert.Empty(consumer.Resource.Annotations.OfType<WaitAnnotation>());
        Assert.Same(storage.Resource, photos.Resource.Parent);
        Assert.False(photos.Resource.TryGetAnnotationsIncludingAncestorsOfType<HealthCheckAnnotation>(out _));

        var expression = photos.Resource.ConnectionStringExpression.ValueExpression;
        Assert.Contains("{key.value}", expression);
        Assert.Contains("{secret.value}", expression);
        Assert.DoesNotContain("test-secret", expression);
        var execution = await ExecutionConfigurationBuilder.Create(consumer.Resource)
            .WithEnvironmentVariablesConfig()
            .BuildAsync(new(DistributedApplicationOperation.Run), NullLogger.Instance, CancellationToken.None);
        var environment = execution.EnvironmentVariables.ToDictionary();
        const string prefix = "ServiceUrl=\"https://s3.example.test:9443\";AccessKeyId=\"test-id\";SecretAccessKey=\"test-secret\";Region=\"private-region\";ForcePathStyle=true;BucketName=";
        Assert.Equal(prefix + "trip-photos", environment["ConnectionStrings__photos"]);
        Assert.Equal(prefix + "private-documents", environment["ConnectionStrings__documents"]);
    }

    [Fact]
    public void ExistingStorageRequiresASecretKeyAndValidBucketNames()
    {
        var builder = DistributedApplication.CreateBuilder();
        var url = builder.AddParameter("url");
        var region = builder.AddParameter("region");
        var key = builder.AddParameter("key");
        var plain = builder.AddParameter("plain");
        Assert.Throws<ArgumentException>(() => builder.AddExistingGarage("storage", url, region, key, plain));

        var storage = builder.AddExistingGarage("storage", url, region, key, builder.AddParameter("secret", secret: true));
        Assert.Throws<ArgumentException>(() => storage.AddBucket("photos", "invalid..name"));
    }
}
