using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Garage.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Garage.Hosting.Tests;

public sealed class GarageBuilderExtensionsTests
{
    [Fact]
    public void AddGarageRejectsMutuallyExclusiveConfiguration()
    {
        var builder = DistributedApplication.CreateBuilder();

        var exception = Assert.Throws<ArgumentException>(() => builder.AddGarage("storage", new GarageResourceOptions
        {
            ConfigPath = "garage.toml",
            ConfigContents = "[admin]\napi_bind_addr = \"0.0.0.0:3903\""
        }));

        Assert.Contains("ConfigPath", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ConfigContents", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AddGarageRejectsInvalidCapacity()
    {
        var builder = DistributedApplication.CreateBuilder();

        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddGarage("storage", new GarageResourceOptions
        {
            CapacityBytes = 0,
            ConfigContents = MinimalConfiguration
        }));
    }

    [Theory]
    [InlineData("ab")]
    [InlineData("-invalid")]
    [InlineData("invalid-")]
    [InlineData("two..dots")]
    [InlineData("invalid-s3alias")]
    [InlineData("192.168.1.1")]
    public void AddBucketRejectsInvalidGarageBucketNames(string bucketName)
    {
        var builder = DistributedApplication.CreateBuilder();
        var garage = builder.AddGarage("storage", new GarageResourceOptions { ConfigContents = MinimalConfiguration });

        Assert.Throws<ArgumentException>(() => garage.AddBucket("bucket", bucketName));
    }

    [Fact]
    public async Task AddGarageSupportsMultipleArbitraryBucketsAndProvisionerEnvironment()
    {
        var builder = DistributedApplication.CreateBuilder();
        var garage = builder.AddGarage("object-store", new GarageResourceOptions
        {
            Region = "private-region",
            CapacityBytes = 42_000_000,
            ConfigContents = MinimalConfiguration,
            ProvisionerImage = "local/garage-provisioner",
            ProvisionerTag = "test"
        });
        var photos = garage.AddBucket("photos", "trip-photos");
        var thumbnails = garage.AddBucket("thumbs", "trip-thumbnails");

        using var app = builder.Build();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        var storage = Assert.Single(model.Resources.OfType<GarageResource>());
        Assert.NotNull(storage.Provisioner);
        var provisioner = storage.Provisioner!.Resource;

        Assert.Equal("private-region", storage.Region);
        Assert.Equal(42_000_000, provisioner.CapacityBytes);
        Assert.Equal("object-store-provisioner", provisioner.Name);
        Assert.Equal(2, storage.Buckets.Count);
        Assert.Equal(["trip-photos", "trip-thumbnails"], storage.Buckets.Select(b => b.BucketName));

        var executionConfiguration = await ExecutionConfigurationBuilder.Create(provisioner)
            .WithEnvironmentVariablesConfig()
            .BuildAsync(new(DistributedApplicationOperation.Publish), NullLogger.Instance, CancellationToken.None);
        var env = executionConfiguration.EnvironmentVariables.ToDictionary();
        Assert.Equal("true", env["GARAGE_CREDENTIALS_ESCAPED"]);
        Assert.Equal("""[{"bucketName":"trip-photos","access":"ReadWrite"},{"bucketName":"trip-thumbnails","access":"ReadWrite"}]""",
            env["GARAGE_BUCKET_GRANTS"]);
        Assert.DoesNotContain("GARAGE_ACCESS_KEY_ID", env.Keys);
        Assert.DoesNotContain("GARAGE_SECRET_ACCESS_KEY", env.Keys);
        Assert.Equal("{object-store-photos-access-key-id.value}", env["GARAGE_BUCKET_0_ACCESS_KEY_ID"]);
        Assert.Equal("{object-store-thumbs-secret-access-key.value}", env["GARAGE_BUCKET_1_SECRET_ACCESS_KEY"]);

        Assert.Equal("Garage Bucket", photos.Resource.ResourceTypeDisplayName);
        Assert.Equal("private-region", photos.Resource.Parent.Region);
        Assert.Contains("BucketName=trip-thumbnails", thumbnails.Resource.ConnectionStringExpression.ValueExpression);
    }

    [Fact]
    public async Task BucketReferencesExposeOnlyTheirOwnCredentialsAndAdminRequiresExplicitOptIn()
    {
        var builder = DistributedApplication.CreateBuilder(["--operation", "publish"]);
        var storage = builder.AddGarage("storage");
        var photos = storage.AddBucket("photos", "sample-photos");
        var archive = storage.AddBucket("archive", "sample-archive", GarageBucketAccess.ReadOnly);
        var admin = storage.AddAdmin("storage-admin");
        var reader = builder.AddExecutable("reader", "dotnet", ".").WithReference(archive);
        var tools = builder.AddExecutable("tools", "dotnet", ".").WithReference(admin);
        using var app = builder.Build();

        Assert.IsNotAssignableFrom<IResourceWithConnectionString>(storage.Resource);
        Assert.Null(storage.Resource.AccessKeyId);
        Assert.Equal(GarageBucketAccess.ReadWrite, photos.Resource.Access);
        Assert.Equal(GarageBucketAccess.ReadOnly, archive.Resource.Access);
        Assert.NotSame(photos.Resource.AccessKeyId, archive.Resource.AccessKeyId);
        Assert.NotSame(photos.Resource.SecretAccessKey, archive.Resource.SecretAccessKey);
        Assert.True(photos.Resource.AccessKeyId.Secret);
        Assert.True(photos.Resource.SecretAccessKey.Secret);
        var expression = photos.Resource.ConnectionStringExpression.ValueExpression;
        Assert.Contains("{storage-photos-access-key-id.value}", expression);
        Assert.Contains("{storage-photos-secret-access-key.value}", expression);
        Assert.DoesNotContain("archive", expression);
        Assert.DoesNotContain("admin", expression, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("AdminToken={storage-admin-token.value}", admin.Resource.ConnectionStringExpression.ValueExpression);
        var readerEnv = await PublishedEnvironment(reader.Resource);
        var adminEnv = await PublishedEnvironment(tools.Resource);
        Assert.Equal("{archive.connectionString}", readerEnv["ConnectionStrings__archive"]);
        Assert.DoesNotContain(readerEnv, entry => entry.Value.Contains("admin", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("{storage-admin.connectionString}", adminEnv["ConnectionStrings__storage-admin"]);

        static async Task<Dictionary<string, string>> PublishedEnvironment(ExecutableResource resource)
        {
            var execution = await ExecutionConfigurationBuilder.Create(resource)
                .WithEnvironmentVariablesConfig()
                .BuildAsync(new(DistributedApplicationOperation.Publish), NullLogger.Instance, CancellationToken.None);
            return execution.EnvironmentVariables.ToDictionary();
        }
    }

    [Fact]
    public async Task LegacyModeRetainsSharedNamesAndRejectsScopedGrants()
    {
        var builder = DistributedApplication.CreateBuilder();
        var storage = builder.AddGarage("storage", new GarageResourceOptions { UseLegacySharedKey = true });
        var photos = storage.AddBucket("photos", "sample-photos");
        var docs = storage.AddBucket("docs", "sample-docs");
        Assert.Same(photos.Resource.AccessKeyId, docs.Resource.AccessKeyId);
        Assert.Same(photos.Resource.SecretAccessKey, docs.Resource.SecretAccessKey);
        Assert.Throws<ArgumentException>(() => storage.AddBucket("archive", "sample-archive", GarageBucketAccess.ReadOnly));

        using var app = builder.Build();
        var execution = await ExecutionConfigurationBuilder.Create(storage.Resource.Provisioner.Resource)
            .WithEnvironmentVariablesConfig()
            .BuildAsync(new(DistributedApplicationOperation.Publish), NullLogger.Instance, CancellationToken.None);
        var env = execution.EnvironmentVariables.ToDictionary();
        Assert.Equal("{storage-access-key-id.value}", env["GARAGE_ACCESS_KEY_ID"]);
        Assert.Equal("{storage-secret-access-key.value}", env["GARAGE_SECRET_ACCESS_KEY"]);
        Assert.Equal("""["sample-photos","sample-docs"]""", env["GARAGE_BUCKETS"]);
        Assert.DoesNotContain("GARAGE_BUCKET_GRANTS", env.Keys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitingForGarageOrBucketAlsoWaitsForSuccessfulProvisioning(bool waitForBucket)
    {
        var builder = DistributedApplication.CreateBuilder(["--operation", "publish"]);
        var garage = builder.AddGarage("storage", new GarageResourceOptions { ConfigContents = MinimalConfiguration });
        var bucket = garage.AddBucket("photos", "trip-photos");
        var consumer = builder.AddContainer("consumer", "busybox:1.36")
            .WithReference(bucket);
        if (waitForBucket) consumer.WaitFor(bucket);
        else consumer.WaitFor(garage);
        var startupOnly = builder.AddContainer("startup-only", "busybox:1.36").WaitForStart(garage);

        using var app = builder.Build();
        var model = app.Services.GetRequiredService<DistributedApplicationModel>();
        await builder.Eventing.PublishAsync(new BeforeStartEvent(app.Services, model));
        // Repeated model preparation must not accumulate duplicate dependencies.
        await builder.Eventing.PublishAsync(new BeforeStartEvent(app.Services, model));
        var provisioner = model.Resources.OfType<GarageProvisionerResource>().SingleOrDefault();
        Assert.NotNull(provisioner);

        var provisionerWait = Assert.Single(provisioner.Annotations.OfType<WaitAnnotation>());
        Assert.Same(model.Resources.OfType<GarageResource>().Single(), provisionerWait.Resource);
        Assert.Equal(WaitType.WaitUntilStarted, provisionerWait.WaitType);

        var consumerWait = Assert.Single(consumer.Resource.Annotations.OfType<WaitAnnotation>(), a => a.WaitType == WaitType.WaitForCompletion);
        Assert.Same(provisioner, consumerWait.Resource);
        Assert.Empty(garage.Resource.Annotations.OfType<WaitAnnotation>());
        Assert.DoesNotContain(startupOnly.Resource.Annotations.OfType<WaitAnnotation>(), a => a.WaitType == WaitType.WaitForCompletion);
    }

    [Fact]
    public async Task ProvisioningHealthRequiresSuccessfulCompletionAndResetsOnRestart()
    {
        var builder = DistributedApplication.CreateBuilder();
        var garage = builder.AddGarage("storage");
        using var app = builder.Build();
        var notifications = app.Services.GetRequiredService<ResourceNotificationService>();
        var healthChecks = app.Services.GetRequiredService<HealthCheckService>();

        async Task AssertHealth(HealthStatus expected)
        {
            var report = await healthChecks.CheckHealthAsync(registration => registration.Name == "storage_provisioning");
            Assert.Single(report.Entries);
            Assert.Equal(expected, report.Status);
        }

        Task SetState(string state, int? exitCode) => notifications.PublishUpdateAsync(
            garage.Resource.Provisioner.Resource,
            snapshot => snapshot with { State = new ResourceStateSnapshot(state, null), ExitCode = exitCode });

        await AssertHealth(HealthStatus.Unhealthy);
        await SetState(KnownResourceStates.Running, null);
        await AssertHealth(HealthStatus.Unhealthy);
        await SetState(KnownResourceStates.Exited, 1);
        await AssertHealth(HealthStatus.Unhealthy);
        await SetState(KnownResourceStates.Exited, null);
        await AssertHealth(HealthStatus.Unhealthy);
        await SetState(KnownResourceStates.Exited, 0);
        await AssertHealth(HealthStatus.Healthy);
        await SetState(KnownResourceStates.Running, null);
        await AssertHealth(HealthStatus.Unhealthy);
        await SetState(KnownResourceStates.Finished, 0);
        await AssertHealth(HealthStatus.Healthy);
    }

    [Fact]
    public void BucketCollectionCannotBypassRegistrationAndValidation()
    {
        var builder = DistributedApplication.CreateBuilder();
        var garage = builder.AddGarage("storage");
        var buckets = garage.Resource.Buckets;
        var bucket = garage.AddBucket("photos", "trip-photos");

        Assert.Same(bucket.Resource, Assert.Single(buckets));
        Assert.True(bucket.Resource.TryGetAnnotationsIncludingAncestorsOfType<HealthCheckAnnotation>(out var checks));
        Assert.Equal(checks.Count(), checks.Select(check => check.Key).Distinct().Count());
        Assert.Throws<NotSupportedException>(() => ((ICollection<GarageBucketResource>)buckets).Clear());
        Assert.Throws<ArgumentException>(() => garage.AddBucket("other", "trip-photos"));
        Assert.Single(buckets);
    }

    [Fact]
    public void WithDataVolumeUsesTheResourceDataPath()
    {
        var builder = DistributedApplication.CreateBuilder();
        var garage = builder.AddGarage("storage", new GarageResourceOptions { ConfigContents = MinimalConfiguration })
            .WithDataVolume("persistent-garage");

        var volume = Assert.Single(garage.Resource.Annotations.OfType<ContainerMountAnnotation>());
        Assert.Equal("persistent-garage", volume.Source);
        Assert.Equal(GarageResource.DefaultDataPath, volume.Target);
    }

    private const string MinimalConfiguration = "metadata_dir = \"/var/lib/garage/meta\"\ndata_dir = \"/var/lib/garage/data\"\n[s3_api]\ns3_region = \"garage\"\n[admin]\napi_bind_addr = \"0.0.0.0:3903\"";
}
