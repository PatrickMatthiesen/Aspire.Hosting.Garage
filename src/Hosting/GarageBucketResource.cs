using Garage;
using Garage.Hosting;

namespace Aspire.Hosting.ApplicationModel;

public sealed class GarageBucketResource : Resource, IResourceWithParent<GarageResource>, IResourceWithConnectionString
{
    internal GarageBucketResource(string name, string bucketName, GarageResource parent,
        ParameterResource accessKeyId, ParameterResource secretAccessKey, GarageBucketAccess? access) : base(name)
    {
        BucketName = bucketName;
        Parent = parent;
        AccessKeyId = accessKeyId;
        SecretAccessKey = secretAccessKey;
        Access = access;
    }

    public override string ResourceTypeDisplayName => "Garage Bucket";

    public string BucketName { get; }
    public GarageResource Parent { get; }
    public ParameterResource AccessKeyId { get; }
    public ParameterResource SecretAccessKey { get; }
    /// <summary>Null only for a legacy shared owner key.</summary>
    public GarageBucketAccess? Access { get; }

    public ReferenceExpression ConnectionStringExpression => CreateConnectionString(
        ReferenceExpression.Create($"{Parent.S3Endpoint}"), AccessKeyId, SecretAccessKey,
        ReferenceExpression.Create($"{Parent.Region}"), BucketName);

    internal static ReferenceExpression CreateConnectionString(ReferenceExpression serviceUrl,
        ParameterResource accessKeyId, ParameterResource secretAccessKey, ReferenceExpression region, string bucketName)
        => ReferenceExpression.Create(
            $"ServiceUrl={serviceUrl};AccessKeyId={Quoted(accessKeyId)};SecretAccessKey={Quoted(secretAccessKey)};Region={region};ForcePathStyle=true;BucketName={bucketName}");

    internal static ReferenceExpression Quoted(ParameterResource parameter)
        => ReferenceExpression.Create($"\"{new QuotedParameter(parameter)}\"");

    // Keep the original placeholder and secret classification for Aspire publishers.
    // During a run, escape embedded quotes only after Aspire has resolved the parameter.
    private sealed class QuotedParameter(ParameterResource source)
        : ParameterResource(source.Name, _ => throw new InvalidOperationException(), source.Secret), IValueProvider
    {
        async ValueTask<string?> IValueProvider.GetValueAsync(CancellationToken cancellationToken)
            => (await source.GetValueAsync(cancellationToken))?.Replace("\"", "\"\"");

        ValueTask<string?> IValueProvider.GetValueAsync(ValueProviderContext context, CancellationToken cancellationToken)
            => ((IValueProvider)this).GetValueAsync(cancellationToken);
    }

    internal static void ValidateBucketName(string bucketName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bucketName);
        if (!GarageBucketName.IsValid(bucketName))
        {
            throw new ArgumentException(
                "Use 3-63 lowercase letters, digits, dots or hyphens, starting and ending with a letter or digit. Avoid IP addresses, consecutive dots and the -s3alias suffix.",
                nameof(bucketName));
        }
    }
}
