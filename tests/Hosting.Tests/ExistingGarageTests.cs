using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Garage.Hosting.Tests;

public sealed class ExistingGarageTests
{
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
        const string prefix = "ServiceUrl=https://s3.example.test:9443;AccessKeyId=test-id;SecretAccessKey=test-secret;Region=private-region;ForcePathStyle=true;BucketName=";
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
