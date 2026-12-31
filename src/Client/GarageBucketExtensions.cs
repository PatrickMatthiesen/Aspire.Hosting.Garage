using System.Data.Common;
using System.Text.RegularExpressions;
using Amazon.S3;
using Amazon.S3.Model;
using Garage;
using Garage.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Microsoft.Extensions.Hosting;

public static partial class GarageBucketExtensions
{
    /// <summary>Registers a keyed Garage bucket client from the named connection string.</summary>
    /// <param name="builder">The application builder.</param>
    /// <param name="name">The connection string name and service key.</param>
    /// <param name="addHealthCheck">Whether to register a read-only bucket check named <c>garage-{name}</c>.</param>
    /// <param name="configureClient">Optional SDK settings applied after the connection string defaults.</param>
    /// <returns>The application builder.</returns>
    public static IHostApplicationBuilder AddGarageBucket(this IHostApplicationBuilder builder, string name,
        bool addHealthCheck = false, Action<AmazonS3Config>? configureClient = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var connectionString = builder.Configuration.GetConnectionString(name)
            ?? builder.Configuration.GetConnectionString(GetPortableName(name));
        if (connectionString is null)
        {
            throw new InvalidOperationException($"Garage connection string '{name}' is missing.");
        }

        var values = new DbConnectionStringBuilder();
        try
        {
            values.ConnectionString = connectionString;
        }
        catch (ArgumentException)
        {
            throw new InvalidOperationException($"Garage connection string '{name}' has an invalid format.");
        }

        var serviceUrl = Required("ServiceUrl");
        var accessKeyId = Required("AccessKeyId");
        var secretAccessKey = Required("SecretAccessKey");
        var region = Required("Region");
        var forcePathStyleValue = Required("ForcePathStyle");
        var bucketName = Required("BucketName");
        if (values.Count != 6)
        {
            throw new InvalidOperationException($"Garage connection string '{name}' contains an unsupported field.");
        }

        if (!Uri.TryCreate(serviceUrl, UriKind.Absolute, out var endpoint)
            || (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps)
            || !endpoint.IsWellFormedOriginalString()
            || endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0)
        {
            throw new InvalidOperationException(
                $"Garage connection string '{name}' requires an absolute HTTP or HTTPS ServiceUrl without user info, a query, or a fragment.");
        }

        if (!bool.TryParse(forcePathStyleValue, out var forcePathStyle))
        {
            throw new InvalidOperationException($"Garage connection string '{name}' requires a boolean ForcePathStyle.");
        }

        if (!GarageBucketName.IsValid(bucketName))
        {
            throw new InvalidOperationException($"Garage connection string '{name}' requires a valid BucketName.");
        }

        builder.Services.AddKeyedSingleton<GarageBucket>(name, (_, _) =>
        {
            var config = new AmazonS3Config
            {
                ServiceURL = serviceUrl,
                AuthenticationRegion = region,
                ForcePathStyle = forcePathStyle
            };
            configureClient?.Invoke(config);
            return new GarageBucket(new AmazonS3Client(accessKeyId, secretAccessKey, config), bucketName);
        });

        if (addHealthCheck)
        {
            builder.Services.AddHealthChecks().Add(new HealthCheckRegistration(
                $"garage-{name}",
                services => new GarageBucketHealthCheck(services.GetRequiredKeyedService<GarageBucket>(name)),
                failureStatus: null, tags: null));
        }

        return builder;

        string Required(string field) =>
            values.TryGetValue(field, out var value) && value is string text && !string.IsNullOrWhiteSpace(text)
                ? text
                : throw new InvalidOperationException($"Garage connection string '{name}' requires {field}.");
    }

    // Match Aspire's portable connection-string suffix without taking an AppHost dependency.
    private static string GetPortableName(string name)
    {
        var portableName = NonAlphanumericRun().Replace(name, "_");
        return char.IsAsciiDigit(portableName[0]) ? "_" + portableName : portableName;
    }

    [GeneratedRegex("[^a-zA-Z0-9]+")]
    private static partial Regex NonAlphanumericRun();

    private sealed class GarageBucketHealthCheck(GarageBucket bucket) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await bucket.Client.HeadBucketAsync(new HeadBucketRequest { BucketName = bucket.BucketName },
                    cancellationToken).ConfigureAwait(false);
                return HealthCheckResult.Healthy();
            }
            catch (Exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return new HealthCheckResult(context.Registration.FailureStatus, "Garage bucket check failed.");
            }
        }
    }
}
