namespace Aspire.Hosting.ApplicationModel;

/// <summary>A reference to an existing bucket. Aspire does not check or change its permissions.</summary>
public sealed class ExistingGarageBucketResource : Resource, IResourceWithParent<ExistingGarageResource>,
    IResourceWithConnectionString, IResourceWithoutLifetime
{
    public ExistingGarageBucketResource(string name, string bucketName, ExistingGarageResource parent) : base(name)
    {
        ArgumentNullException.ThrowIfNull(parent);
        GarageBucketResource.ValidateBucketName(bucketName);
        BucketName = bucketName;
        Parent = parent;
    }

    public override string ResourceTypeDisplayName => "Existing Garage Bucket";
    public string BucketName { get; }
    public ExistingGarageResource Parent { get; }

    public ReferenceExpression ConnectionStringExpression => GarageBucketResource.CreateConnectionString(
        ReferenceExpression.Create($"{Parent.ServiceUrl}"), Parent.AccessKeyId, Parent.SecretAccessKey,
        ReferenceExpression.Create($"{Parent.Region}"), BucketName);
}
