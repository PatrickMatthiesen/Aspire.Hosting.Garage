using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Xunit;

namespace Garage.Hosting.Tests;

public sealed class GarageIntegrationTests
{
    [GarageIntegrationFact]
    public async Task SampleProbeCompletesAuthenticatedS3RoundTrip()
    {
        const string probeName = "probe";
        var testTimeout = TimeSpan.FromMinutes(5);
        using var timeout = new CancellationTokenSource(testTimeout);
        using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.AppHost>(
            ["--UseEphemeralStorage=true"], timeout.Token);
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
    }

    private static string DescribeSnapshot(CustomResourceSnapshot snapshot) =>
        $"state {snapshot.State?.Text ?? "unknown"}, exit code {snapshot.ExitCode?.ToString() ?? "unavailable"}";

    private sealed class GarageIntegrationFactAttribute : FactAttribute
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
