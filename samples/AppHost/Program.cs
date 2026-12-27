using Aspire.Hosting;
using Microsoft.Extensions.Configuration;

var builder = DistributedApplication.CreateBuilder(args);
builder.AddDockerComposeEnvironment("compose").WithDashboard(false).ExcludeFromManifest();
var probe = builder.AddDotnetProject("probe", "../Probe/Probe.csproj");
if (builder.Configuration.GetValue<bool>("UseExistingStorage"))
{
    var storage = builder.AddExistingGarage("storage",
        builder.AddParameter("existing-storage-url"),
        builder.AddParameter("existing-storage-region"),
        builder.AddParameter("existing-storage-access-key-id", secret: true),
        builder.AddParameter("existing-storage-secret-access-key", secret: true));

    probe.WithReference(storage.AddBucket("photos", builder.Configuration["PhotosBucket"] ?? "sample-photos"))
        .WithReference(storage.AddBucket("documents", builder.Configuration["DocumentsBucket"] ?? "sample-documents"));
}
else
{
    var storage = builder.AddGarage("storage");
    if (!builder.Configuration.GetValue<bool>("UseEphemeralStorage"))
    {
        storage.WithDataVolume("garage-integration-sample-data");
    }

    // Exercise the provisioner in this checkout, including before its image is released.
    storage.Resource.Provisioner.WithDockerfile("../..");

    probe.WithReference(storage.AddBucket("photos", "sample-photos"))
        .WithReference(storage.AddBucket("documents", "sample-documents"))
        .WithArgs("--round-trip")
        .WaitFor(storage);
}

builder.Build().Run();
