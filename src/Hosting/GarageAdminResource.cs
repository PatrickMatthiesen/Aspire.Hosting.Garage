namespace Aspire.Hosting.ApplicationModel;

/// <summary>Explicit access to the local Garage administration API.</summary>
public sealed class GarageAdminResource(string name, GarageResource parent)
    : Resource(name), IResourceWithParent<GarageResource>, IResourceWithConnectionString
{
    public GarageResource Parent { get; } = parent;
    public ReferenceExpression ConnectionStringExpression =>
        ReferenceExpression.Create($"AdminUrl={Parent.AdminEndpoint};AdminToken={Parent.AdminToken}");
}
