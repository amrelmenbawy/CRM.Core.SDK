using Excp.Crm.Sdk.Query;

namespace Excp.Crm.Sdk;

/// <summary>
/// Same shape as Microsoft.Xrm.Sdk.IOrganizationService. Ported code keeps calling
/// <c>service.RetrieveMultiple(query)</c>, <c>service.Associate(...)</c> and so on; the
/// implementation sends every call to the CRM Web API.
/// The sync methods exist so ported code keeps its shape; new code should use the async ones.
/// </summary>
public interface IOrganizationService
{
    Guid Create(Entity entity);

    Task<Guid> CreateAsync(Entity entity, CancellationToken cancellationToken = default);

    Entity Retrieve(string entityName, Guid id, ColumnSet columnSet);

    Task<Entity> RetrieveAsync(string entityName, Guid id, ColumnSet columnSet, CancellationToken cancellationToken = default);

    void Update(Entity entity);

    Task UpdateAsync(Entity entity, CancellationToken cancellationToken = default);

    void Delete(string entityName, Guid id);

    Task DeleteAsync(string entityName, Guid id, CancellationToken cancellationToken = default);

    EntityCollection RetrieveMultiple(QueryBase query);

    Task<EntityCollection> RetrieveMultipleAsync(QueryBase query, CancellationToken cancellationToken = default);

    void Associate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities);

    Task AssociateAsync(
        string entityName,
        Guid entityId,
        Relationship relationship,
        EntityReferenceCollection relatedEntities,
        CancellationToken cancellationToken = default);

    void Disassociate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities);

    Task DisassociateAsync(
        string entityName,
        Guid entityId,
        Relationship relationship,
        EntityReferenceCollection relatedEntities,
        CancellationToken cancellationToken = default);

    OrganizationResponse Execute(OrganizationRequest request);

    Task<OrganizationResponse> ExecuteAsync(OrganizationRequest request, CancellationToken cancellationToken = default);
}
