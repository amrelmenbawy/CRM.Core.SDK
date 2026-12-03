using Excp.Crm.Sdk.Query;

namespace Excp.Crm.Sdk;

/// <summary>
/// The async half of the organization service, named like the Dataverse client's
/// IOrganizationServiceAsync. New code (and DI consumers that only need async calls) should take
/// this interface. Every method takes a <see cref="CancellationToken"/>.
/// </summary>
public interface IOrganizationServiceAsync
{
    Task<Guid> CreateAsync(Entity entity, CancellationToken cancellationToken = default);

    Task<Entity> RetrieveAsync(string entityName, Guid id, ColumnSet columnSet, CancellationToken cancellationToken = default);

    Task UpdateAsync(Entity entity, CancellationToken cancellationToken = default);

    Task DeleteAsync(string entityName, Guid id, CancellationToken cancellationToken = default);

    Task<EntityCollection> RetrieveMultipleAsync(QueryBase query, CancellationToken cancellationToken = default);

    Task AssociateAsync(
        string entityName,
        Guid entityId,
        Relationship relationship,
        EntityReferenceCollection relatedEntities,
        CancellationToken cancellationToken = default);

    Task DisassociateAsync(
        string entityName,
        Guid entityId,
        Relationship relationship,
        EntityReferenceCollection relatedEntities,
        CancellationToken cancellationToken = default);

    Task<OrganizationResponse> ExecuteAsync(OrganizationRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// Same shape as Microsoft.Xrm.Sdk.IOrganizationService. Ported code keeps calling
/// <c>service.RetrieveMultiple(query)</c>, <c>service.Associate(...)</c> and so on; the
/// implementation sends every call to the CRM Web API.
/// The sync methods exist so ported code keeps its shape; new code should use the async ones,
/// which it inherits from <see cref="IOrganizationServiceAsync"/>.
/// </summary>
public interface IOrganizationService : IOrganizationServiceAsync
{
    Guid Create(Entity entity);

    Entity Retrieve(string entityName, Guid id, ColumnSet columnSet);

    void Update(Entity entity);

    void Delete(string entityName, Guid id);

    EntityCollection RetrieveMultiple(QueryBase query);

    void Associate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities);

    void Disassociate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities);

    OrganizationResponse Execute(OrganizationRequest request);
}
