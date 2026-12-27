using System.Net;
using System.Text.RegularExpressions;

namespace Aspire.Hosting.ApplicationModel;

public sealed partial class GarageBucketResource : Resource, IResourceWithParent<GarageResource>, IResourceWithConnectionString
{
    public GarageBucketResource(string name, string bucketName, GarageResource parent) : base(name)
    {
        ValidateBucketName(bucketName);
        BucketName = bucketName;
        Parent = parent;
    }

    public override string ResourceTypeDisplayName => "Garage Bucket";

    public string BucketName { get; }
    public GarageResource Parent { get; }

    public ReferenceExpression ConnectionStringExpression => CreateConnectionString(
        ReferenceExpression.Create($"{Parent.S3Endpoint}"), Parent.AccessKeyId, Parent.SecretAccessKey,
        ReferenceExpression.Create($"{Parent.Region}"), BucketName);

    internal static ReferenceExpression CreateConnectionString(ReferenceExpression serviceUrl,
        ParameterResource accessKeyId, ParameterResource secretAccessKey, ReferenceExpression region, string bucketName)
        => ReferenceExpression.Create(
            $"ServiceUrl={serviceUrl};AccessKeyId={accessKeyId};SecretAccessKey={secretAccessKey};Region={region};ForcePathStyle=true;BucketName={bucketName}");

    internal static void ValidateBucketName(string bucketName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bucketName);
        if (bucketName.Length is < 3 or > 63 || !BucketNamePattern().IsMatch(bucketName)
            || IPAddress.TryParse(bucketName, out _)
            || bucketName.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "Garage bucket names must be 3-63 lowercase letters, digits, dots, or hyphens; begin and end with a letter or digit; and not be an IP address.",
                nameof(bucketName));
        }
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9.-]*[a-z0-9]$", RegexOptions.CultureInvariant)]
    private static partial Regex BucketNamePattern();
}
