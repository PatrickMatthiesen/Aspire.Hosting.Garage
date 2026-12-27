using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Garage.Hosting;
using Microsoft.Extensions.Configuration;

var builder = DistributedApplication.CreateBuilder(args);
builder.AddDockerComposeEnvironment("compose").WithDashboard(false).ExcludeFromManifest();
var useExisting = builder.Configuration.GetValue<bool>("UseExistingStorage");
IResourceBuilder<IResourceWithConnectionString> photos, documents;
if (useExisting)
{
    var storage = builder.AddExistingGarage("storage");
    photos = storage.AddBucket("photos", builder.Configuration["PhotosBucket"] ?? "sample-photos");
    documents = storage.AddBucket("documents", builder.Configuration["DocumentsBucket"] ?? "sample-documents");
}
else
{
    var storage = builder.AddGarage("storage", new GarageResourceOptions
    {
        UseLegacySharedKey = builder.Configuration.GetValue<bool>("UseLegacySharedKey"),
        AllowNewKeysOnExistingBuckets = builder.Configuration.GetValue<bool>("AllowNewKeysOnExistingBuckets")
    });
    if (!builder.Configuration.GetValue<bool>("UseEphemeralStorage"))
    {
        storage.WithDataVolume("garage-integration-sample-data");
    }

    // Exercise the provisioner in this checkout, including before its image is released.
    storage.Resource.Provisioner.WithDockerfile("../..");

    photos = storage.AddBucket("photos", "sample-photos");
    documents = storage.AddBucket("documents", "sample-documents");
    if (builder.Configuration.GetValue<bool>("TestReadOnlyBucket"))
        storage.AddBucket("archive", "sample-archive", GarageBucketAccess.ReadOnly);
}

var probe = builder.AddDotnetProject("probe", "../Probe/Probe.csproj")
    .WithReference(photos).WaitFor(photos)
    .WithReference(documents).WaitFor(documents);
if (!useExisting)
    probe.WithArgs("--round-trip");

builder.Build().Run();
