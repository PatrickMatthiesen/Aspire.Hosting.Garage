namespace Aspire.Hosting.ApplicationModel;

/// <summary>An independently managed Garage server. Only its S3 settings are needed.</summary>
public sealed class ExistingGarageResource : Resource, IResourceWithoutLifetime
{
    public ExistingGarageResource(string name, ParameterResource serviceUrl, ParameterResource region,
        ParameterResource accessKeyId, ParameterResource secretAccessKey) : base(name)
    {
        ArgumentNullException.ThrowIfNull(serviceUrl);
        ArgumentNullException.ThrowIfNull(region);
        ArgumentNullException.ThrowIfNull(accessKeyId);
        ArgumentNullException.ThrowIfNull(secretAccessKey);
        if (!secretAccessKey.Secret)
            throw new ArgumentException("The secret access key must be a secret parameter.", nameof(secretAccessKey));

        ServiceUrl = serviceUrl;
        Region = region;
        AccessKeyId = accessKeyId;
        SecretAccessKey = secretAccessKey;
    }

    public override string ResourceTypeDisplayName => "Existing Garage";
    public ParameterResource ServiceUrl { get; }
    public ParameterResource Region { get; }
    public ParameterResource AccessKeyId { get; }
    public ParameterResource SecretAccessKey { get; }
}
