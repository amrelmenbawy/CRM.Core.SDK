using Excp.Crm.Sdk;
using Excp.Crm.Sdk.Messages;
using Excp.Crm.Sdk.Metadata;

namespace Excp.Crm.Tests;

/// <summary>RetrieveRelationshipRequest → RelationshipDefinitions, typed as the SDK types it.</summary>
public class RelationshipMetadataTests
{
    private static readonly Guid MetadataId = Guid.Parse("e0000000-0000-0000-0000-0000000000e1");

    [Fact]
    public void Many_to_many_relationship_by_name_like_mueen_evaluation_points()
    {
        var (service, crm, _) = TestCrm.Create();
        crm.OnGet("RelationshipDefinitions(SchemaName='new_new_evaluationtrigger_new_evaluationcrite')", $$"""
            {"@odata.type":"#Microsoft.Dynamics.CRM.ManyToManyRelationshipMetadata",
             "MetadataId":"{{MetadataId}}","SchemaName":"new_new_evaluationtrigger_new_evaluationcrite",
             "RelationshipType":"ManyToManyRelationship","IsCustomRelationship":true,"IsManaged":false,
             "IsValidForAdvancedFind":true,"IntroducedVersion":"1.0",
             "Entity1LogicalName":"new_evaluationtrigger","Entity2LogicalName":"new_evaluationcriteria",
             "IntersectEntityName":"new_new_evaluationtrigger_new_evaluationcrite",
             "Entity1IntersectAttribute":"new_evaluationtriggerid","Entity2IntersectAttribute":"new_evaluationcriteriaid",
             "Entity1NavigationPropertyName":"new_new_evaluationtrigger_new_evaluationcrite",
             "Entity2NavigationPropertyName":"new_new_evaluationtrigger_new_evaluationcrite"}
            """);

        // Same code as Mueen.API IndividualContractRepository.GetDefaultEvaluationPoints.
        var response = (RetrieveRelationshipResponse)service.Execute(new RetrieveRelationshipRequest
        {
            Name = "new_new_evaluationtrigger_new_evaluationcrite",
            RetrieveAsIfPublished = true
        });

        var m2m = Assert.IsType<ManyToManyRelationshipMetadata>(response.RelationshipMetadata);
        Assert.Equal(RelationshipType.ManyToManyRelationship, m2m.RelationshipType);
        Assert.Equal("new_evaluationcriteria", m2m.Entity2LogicalName);
        Assert.Equal("new_new_evaluationtrigger_new_evaluationcrite", m2m.IntersectEntityName);
        Assert.Equal("new_evaluationtriggerid", m2m.Entity1IntersectAttribute);
        Assert.Equal("new_evaluationcriteriaid", m2m.Entity2IntersectAttribute);
        Assert.Equal(MetadataId, m2m.MetadataId);
        Assert.True(m2m.IsCustomRelationship);
        Assert.False(m2m.IsManaged);
        Assert.Equal("api/data/v9.0/RelationshipDefinitions(SchemaName='new_new_evaluationtrigger_new_evaluationcrite')",
            Assert.Single(crm.Requests).Path);
    }

    [Fact]
    public void One_to_many_relationship_by_metadata_id()
    {
        var (service, crm, _) = TestCrm.Create();
        crm.OnGet($"RelationshipDefinitions({MetadataId})", """
            {"@odata.type":"#Microsoft.Dynamics.CRM.OneToManyRelationshipMetadata",
             "SchemaName":"contact_customer_accounts","RelationshipType":"OneToManyRelationship",
             "IsCustomRelationship":false,"IsManaged":{"Value":true,"CanBeChanged":false},
             "ReferencedEntity":"contact","ReferencedAttribute":"contactid",
             "ReferencingEntity":"account","ReferencingAttribute":"parentcustomerid",
             "ReferencedEntityNavigationPropertyName":"contact_customer_accounts",
             "ReferencingEntityNavigationPropertyName":"parentcustomerid_contact","IsHierarchical":false}
            """);

        var response = Assert.IsType<RetrieveRelationshipResponse>(service.Execute(new RetrieveRelationshipRequest { MetadataId = MetadataId }));

        var o2m = Assert.IsType<OneToManyRelationshipMetadata>(response.RelationshipMetadata);
        Assert.Equal(RelationshipType.OneToManyRelationship, o2m.RelationshipType);
        Assert.Equal("account", o2m.ReferencingEntity);
        Assert.Equal("parentcustomerid", o2m.ReferencingAttribute);
        Assert.Equal("contactid", o2m.ReferencedAttribute);
        Assert.Equal("parentcustomerid_contact", o2m.ReferencingEntityNavigationPropertyName);
        Assert.True(o2m.IsManaged);
        Assert.False(o2m.IsHierarchical);
    }

    [Fact]
    public void Bare_organization_request_is_normalized()
    {
        var (service, crm, _) = TestCrm.Create();
        crm.OnGet("RelationshipDefinitions(SchemaName='x_rel')", """
            {"@odata.type":"#Microsoft.Dynamics.CRM.OneToManyRelationshipMetadata","SchemaName":"x_rel",
             "ReferencedEntity":"a","ReferencingEntity":"b"}
            """);

        var response = Assert.IsType<RetrieveRelationshipResponse>(service.Execute(new OrganizationRequest("RetrieveRelationship") { ["Name"] = "x_rel" }));

        Assert.Equal("x_rel", response.RelationshipMetadata.SchemaName);
    }

    [Fact]
    public void Request_without_name_or_id_is_refused()
    {
        var (service, _, _) = TestCrm.Create();

        Assert.Throws<ArgumentException>(() => service.Execute(new RetrieveRelationshipRequest()));
    }
}
