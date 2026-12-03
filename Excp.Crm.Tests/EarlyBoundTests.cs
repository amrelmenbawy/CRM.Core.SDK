using System.Net;
using Excp.Crm.Sdk;
using Excp.Crm.Sdk.Messages;
using Excp.Crm.Sdk.Query;

namespace Excp.Crm.Tests
{
    /// <summary>
    /// CrmSvcUtil-generated classes (Mueen.API Models/CRM) after the find/replace
    /// Microsoft.Xrm.Sdk → Excp.Crm.Sdk: they compile against this layer and behave like the SDK's
    /// early-bound types (ToEntity, typed properties, primary key, related entities).
    /// </summary>
    public class EarlyBoundTests
    {
        private static readonly Guid ContractId = Guid.Parse("c0000000-0000-0000-0000-0000000000c1");
        private static readonly Guid ContactId = Guid.Parse("c0000000-0000-0000-0000-000000000001");
        private static readonly Guid VisitId = Guid.Parse("c0000000-0000-0000-0000-0000000000a1");

        [Fact]
        public void ToEntity_gives_typed_properties_over_a_retrieved_record()
        {
            var (service, crm, _) = TestCrm.Create();
            AddContract(crm).OnGet($"new_hindvcontracts({ContractId})",
                $$"""
                {"new_hindvcontractid":"{{ContractId}}","new_name":"HC-1","new_status":3,"new_status@OData.Community.Display.V1.FormattedValue":"Paid",
                 "new_totalprice":250.5,"_new_contactid_value":"{{ContactId}}","_new_contactid_value@Microsoft.Dynamics.CRM.lookuplogicalname":"contact",
                 "_new_contactid_value@OData.Community.Display.V1.FormattedValue":"Yara"}
                """);

            var contract = service.Retrieve("new_hindvcontract", ContractId, new ColumnSet(true)).ToEntity<Models.CRM.HourlyContract>();

            Assert.Equal(ContractId, contract.Id);
            Assert.Equal(ContractId, contract.HourlyContractId);
            Assert.Equal("HC-1", contract.Name);
            Assert.Equal(3, contract.Status!.Value);
            Assert.Equal(250.5m, contract.TotalPrice!.Value);
            Assert.Equal(ContactId, contract.ContactId!.Id);
            Assert.Equal("Yara", contract.ContactId.Name);
            Assert.Equal("Paid", contract.FormattedValues["new_status"]);
        }

        [Fact]
        public void ToEntity_shares_the_attribute_collection_like_the_sdk()
        {
            var source = new Entity("new_hindvcontract", ContractId) { ["new_name"] = "before" };

            var contract = source.ToEntity<Models.CRM.HourlyContract>();
            contract.Name = "after";

            Assert.Equal("after", source["new_name"]);
            Assert.Same(source.Attributes, contract.Attributes);
            Assert.Equal(ContractId, contract.Id);
            // The generated Id setter wrote the key into the target's old collection, which was
            // then replaced by the shared one: the key does not appear as an attribute.
            Assert.False(source.Contains("new_hindvcontractid"));
        }

        [Fact]
        public void ToEntity_returns_the_same_instance_when_it_already_has_the_type()
        {
            var contract = new Models.CRM.HourlyContract();

            Assert.Same(contract, contract.ToEntity<Models.CRM.HourlyContract>());
            Assert.Same(contract, ((Entity)contract).ToEntity<Entity>());
        }

        [Fact]
        public void ToEntity_refuses_a_record_of_another_entity()
        {
            var error = Assert.Throws<NotSupportedException>(() => new Entity("contact", ContactId).ToEntity<Models.CRM.HourlyContract>());

            Assert.Contains("new_hindvcontract", error.Message);
        }

        [Fact]
        public void ToEntity_converts_every_row_of_a_query_and_keeps_aliased_values()
        {
            var (service, crm, _) = TestCrm.Create();
            AddContract(crm).On("GET", "new_hindvcontracts?fetchXml=", $$"""
                {"value":[{"new_hindvcontractid":"{{ContractId}}","new_name":"HC-1","c.fullname":"Yara"}]}
                """);
            var query = new QueryExpression("new_hindvcontract") { ColumnSet = new ColumnSet("new_name") };
            var link = query.AddLink("contact", "new_contactid", "contactid");
            link.EntityAlias = "c";
            link.Columns = new ColumnSet("fullname");

            var rows = service.RetrieveMultiple(query).Entities.Select(row => row.ToEntity<Models.CRM.HourlyContract>()).ToList();

            var row = Assert.Single(rows);
            Assert.Equal("HC-1", row.Name);
            Assert.Equal("Yara", Assert.IsType<AliasedValue>(row["c.fullname"]).Value);
        }

        [Fact]
        public void Typed_property_writes_go_to_crm_like_late_bound_attributes()
        {
            var (service, crm, _) = TestCrm.Create();
            AddContract(crm).On("POST", "api/data/v9.0/new_hindvcontracts", (_, _) =>
            {
                var response = FakeCrmHandler.NoContent();
                response.Headers.Add("OData-EntityId", $"https://crm.test/x/api/data/v9.0/new_hindvcontracts({ContractId})");
                return response;
            });

            var id = service.Create(new Models.CRM.HourlyContract
            {
                Name = "HC-2",
                Status = new OptionSetValue(1),
                TotalPrice = new Money(10m),
                ContactId = new EntityReference("contact", ContactId)
            });

            Assert.Equal(ContractId, id);
            var post = Assert.Single(crm.Requests, request => request.Method == "POST");
            Assert.Contains("\"new_name\":\"HC-2\"", post.Body);
            Assert.Contains("\"new_status\":1", post.Body);
            Assert.Contains("\"new_totalprice\":10", post.Body);
            Assert.Contains($"\"new_contactid@odata.bind\":\"/contacts({ContactId})\"", post.Body);
        }

        [Fact]
        public void Primary_key_property_sets_the_id_and_is_not_sent_on_update()
        {
            var (service, crm, _) = TestCrm.Create();
            AddContract(crm).On("PATCH", $"new_hindvcontracts({ContractId})", (_, _) => FakeCrmHandler.NoContent());

            var contract = new Models.CRM.HourlyContract { HourlyContractId = ContractId, Name = "renamed" };
            service.Update(contract);

            Assert.Equal(ContractId, contract.Id);
            var patch = Assert.Single(crm.Requests, request => request.Method == "PATCH");
            Assert.Equal("{\"new_name\":\"renamed\"}", patch.Body);
        }

        [Fact]
        public void Generated_navigation_properties_read_records_from_RelatedEntitiesQuery()
        {
            var (service, crm, _) = TestCrm.Create();
            AddContract(crm)
                .WithEntity("new_hourlyappointment", "new_hourlyappointments", "new_hourlyappointmentid",
                    ("new_hourlyappointmentid", "Uniqueidentifier"), ("new_name", "String"))
                .OnGet("EntityDefinitions(LogicalName='new_hindvcontract')/ManyToManyRelationships",
                    """
                    {"value":[{"SchemaName":"new_contract_appointments",
                      "Entity1LogicalName":"new_hourlyappointment","Entity2LogicalName":"new_hindvcontract",
                      "Entity1NavigationPropertyName":"new_contract_appointments",
                      "Entity2NavigationPropertyName":"new_contract_appointments"}]}
                    """)
                .OnGet($"new_hindvcontracts({ContractId})/new_contract_appointments",
                    $$"""{"value":[{"new_hourlyappointmentid":"{{VisitId}}","new_name":"Visit 1"}]}""")
                .OnGet($"new_hindvcontracts({ContractId})", $$"""{"new_hindvcontractid":"{{ContractId}}"}""");
            var request = new RetrieveRequest
            {
                Target = new EntityReference("new_hindvcontract", ContractId),
                ColumnSet = new ColumnSet(true)
            };
            request.RelatedEntitiesQuery[new Relationship("new_contract_appointments")] =
                new QueryExpression("new_hourlyappointment") { ColumnSet = new ColumnSet("new_name") };

            var contract = ((RetrieveResponse)service.Execute(request)).Entity.ToEntity<Models.CRM.HourlyContract>();

            var visit = Assert.Single(contract.Appointments!);
            Assert.IsType<Models.CRM.HourlyAppointment>(visit);
            Assert.Equal("Visit 1", visit.Name);
        }

        [Fact]
        public void Setting_navigation_properties_stores_and_clears_related_records()
        {
            var contract = new Models.CRM.HourlyContract();
            var parent = new Models.CRM.HourlyContract { Name = "parent" };

            contract.ParentContract = parent;
            contract.Appointments = new[] { new Models.CRM.HourlyAppointment { Name = "v" } };

            Assert.Equal("parent", contract.ParentContract!.Name);
            Assert.Equal("v", Assert.Single(contract.Appointments!).Name);
            Assert.Contains(new Relationship("new_parent_contract") { PrimaryEntityRole = EntityRole.Referencing }, contract.RelatedEntities.Keys);

            contract.ParentContract = null;
            Assert.Null(contract.ParentContract);
        }

        [Fact]
        public void Relationship_equality_includes_the_entity_role_like_the_sdk()
        {
            Assert.Equal(new Relationship("x"), new Relationship("X"));
            Assert.NotEqual(new Relationship("x") { PrimaryEntityRole = EntityRole.Referenced }, new Relationship("x"));
            Assert.Equal(
                new Relationship("x") { PrimaryEntityRole = EntityRole.Referenced },
                new Relationship("x") { PrimaryEntityRole = EntityRole.Referenced });
        }

        [Fact]
        public void Sdk_members_that_automapper_profiles_ignore_exist()
        {
            var entity = new Models.CRM.HourlyContract();

            Assert.Empty(entity.KeyAttributes);
            Assert.Null(entity.EntityState);
            entity.EntityState = EntityState.Changed;
            Assert.Equal(EntityState.Changed, entity.EntityState);
        }

        [Fact]
        public void Attribute_metadata_on_generated_classes_is_readable()
        {
            Assert.Equal("new_hindvcontract", Excp.Crm.Sdk.Client.EntityLogicalNameAttribute.Of(typeof(Models.CRM.HourlyContract)));
            var nameProperty = typeof(Models.CRM.HourlyContract).GetProperty(nameof(Models.CRM.HourlyContract.Name))!;
            Assert.Equal("new_name", ((AttributeLogicalNameAttribute)Attribute.GetCustomAttribute(nameProperty, typeof(AttributeLogicalNameAttribute))!).LogicalName);
            var parent = typeof(Models.CRM.HourlyContract).GetProperty(nameof(Models.CRM.HourlyContract.ParentContract))!;
            var relationship = (RelationshipSchemaNameAttribute)Attribute.GetCustomAttribute(parent, typeof(RelationshipSchemaNameAttribute))!;
            Assert.Equal(EntityRole.Referencing, relationship.PrimaryEntityRole);
        }

        private static FakeCrmHandler AddContract(FakeCrmHandler crm)
            => crm.WithEntity("contact", "contacts", "contactid")
                .WithEntity("new_hindvcontract", "new_hindvcontracts", "new_hindvcontractid",
                    ("new_hindvcontractid", "Uniqueidentifier"), ("new_name", "String"), ("new_status", "Picklist"),
                    ("new_totalprice", "Money"), ("new_contactid", "Lookup"), ("new_parentcontractid", "Lookup"))
                .OnGet("EntityDefinitions(LogicalName='new_hindvcontract')/ManyToOneRelationships",
                    """{"value":[{"ReferencingAttribute":"new_contactid","ReferencedEntity":"contact","ReferencingEntityNavigationPropertyName":"new_contactid"}]}""");
    }
}

// Shaped exactly like CrmSvcUtil 8.1 output in Mueen.API (Models/CRM), after replacing
// "Microsoft.Xrm.Sdk" with "Excp.Crm.Sdk". Trimmed to a few properties of each kind.
namespace Models.CRM
{
    [System.Runtime.Serialization.DataContractAttribute()]
    [Excp.Crm.Sdk.Client.EntityLogicalNameAttribute("new_hindvcontract")]
    [System.CodeDom.Compiler.GeneratedCodeAttribute("CrmSvcUtil", "8.1.0.359")]
    public partial class HourlyContract : Excp.Crm.Sdk.Entity, System.ComponentModel.INotifyPropertyChanging, System.ComponentModel.INotifyPropertyChanged
    {
        public HourlyContract() :
                base(EntityLogicalName)
        {
        }

        public const string EntityLogicalName = "new_hindvcontract";

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public event System.ComponentModel.PropertyChangingEventHandler? PropertyChanging;

        private void OnPropertyChanged(string propertyName)
        {
            if ((this.PropertyChanged != null))
            {
                this.PropertyChanged(this, new System.ComponentModel.PropertyChangedEventArgs(propertyName));
            }
        }

        private void OnPropertyChanging(string propertyName)
        {
            if ((this.PropertyChanging != null))
            {
                this.PropertyChanging(this, new System.ComponentModel.PropertyChangingEventArgs(propertyName));
            }
        }

        [Excp.Crm.Sdk.AttributeLogicalNameAttribute("new_hindvcontractid")]
        public System.Nullable<System.Guid> HourlyContractId
        {
            get
            {
                return this.GetAttributeValue<System.Nullable<System.Guid>>("new_hindvcontractid");
            }
            set
            {
                this.OnPropertyChanging("HourlyContractId");
                this.SetAttributeValue("new_hindvcontractid", value);
                if (value.HasValue)
                {
                    base.Id = value.Value;
                }
                else
                {
                    base.Id = System.Guid.Empty;
                }
                this.OnPropertyChanged("HourlyContractId");
            }
        }

        [Excp.Crm.Sdk.AttributeLogicalNameAttribute("new_hindvcontractid")]
        public override System.Guid Id
        {
            get
            {
                return base.Id;
            }
            set
            {
                this.HourlyContractId = value;
            }
        }

        [Excp.Crm.Sdk.AttributeLogicalNameAttribute("new_name")]
        public string? Name
        {
            get
            {
                return this.GetAttributeValue<string>("new_name");
            }
            set
            {
                this.OnPropertyChanging("Name");
                this.SetAttributeValue("new_name", value);
                this.OnPropertyChanged("Name");
            }
        }

        [Excp.Crm.Sdk.AttributeLogicalNameAttribute("new_status")]
        public Excp.Crm.Sdk.OptionSetValue? Status
        {
            get
            {
                return this.GetAttributeValue<Excp.Crm.Sdk.OptionSetValue>("new_status");
            }
            set
            {
                this.OnPropertyChanging("Status");
                this.SetAttributeValue("new_status", value);
                this.OnPropertyChanged("Status");
            }
        }

        [Excp.Crm.Sdk.AttributeLogicalNameAttribute("new_totalprice")]
        public Excp.Crm.Sdk.Money? TotalPrice
        {
            get
            {
                return this.GetAttributeValue<Excp.Crm.Sdk.Money>("new_totalprice");
            }
            set
            {
                this.OnPropertyChanging("TotalPrice");
                this.SetAttributeValue("new_totalprice", value);
                this.OnPropertyChanged("TotalPrice");
            }
        }

        [Excp.Crm.Sdk.AttributeLogicalNameAttribute("new_contactid")]
        public Excp.Crm.Sdk.EntityReference? ContactId
        {
            get
            {
                return this.GetAttributeValue<Excp.Crm.Sdk.EntityReference>("new_contactid");
            }
            set
            {
                this.OnPropertyChanging("ContactId");
                this.SetAttributeValue("new_contactid", value);
                this.OnPropertyChanged("ContactId");
            }
        }

        [Excp.Crm.Sdk.RelationshipSchemaNameAttribute("new_contract_appointments")]
        public System.Collections.Generic.IEnumerable<HourlyAppointment>? Appointments
        {
            get
            {
                return this.GetRelatedEntities<HourlyAppointment>("new_contract_appointments", null);
            }
            set
            {
                this.OnPropertyChanging("Appointments");
                this.SetRelatedEntities<HourlyAppointment>("new_contract_appointments", null, value);
                this.OnPropertyChanged("Appointments");
            }
        }

        [Excp.Crm.Sdk.AttributeLogicalNameAttribute("new_parentcontractid")]
        [Excp.Crm.Sdk.RelationshipSchemaNameAttribute("new_parent_contract", Excp.Crm.Sdk.EntityRole.Referencing)]
        public HourlyContract? ParentContract
        {
            get
            {
                return this.GetRelatedEntity<HourlyContract>("new_parent_contract", Excp.Crm.Sdk.EntityRole.Referencing);
            }
            set
            {
                this.OnPropertyChanging("ParentContract");
                this.SetRelatedEntity<HourlyContract>("new_parent_contract", Excp.Crm.Sdk.EntityRole.Referencing, value);
                this.OnPropertyChanged("ParentContract");
            }
        }
    }

    [Excp.Crm.Sdk.Client.EntityLogicalNameAttribute("new_hourlyappointment")]
    public partial class HourlyAppointment : Excp.Crm.Sdk.Entity
    {
        public HourlyAppointment() : base(EntityLogicalName)
        {
        }

        public const string EntityLogicalName = "new_hourlyappointment";

        [Excp.Crm.Sdk.AttributeLogicalNameAttribute("new_name")]
        public string? Name
        {
            get => this.GetAttributeValue<string>("new_name");
            set => this.SetAttributeValue("new_name", value);
        }
    }
}
