using Microsoft.Xrm.Sdk;
using TALXIS.CLI.Platform.Dataverse.Application.Cmt;
using Xunit;

namespace TALXIS.CLI.Tests.Dataverse;

public class CmtDataXmlParserTests
{
    [Fact]
    public void Parse_ReadsTypedFieldValuesFromSchema()
    {
        using var temp = new TempDir();
        File.WriteAllText(Path.Combine(temp.Path, "data_schema.xml"), """
<entities>
  <entity name="account">
    <fields>
      <field name="accountid" type="guid" />
      <field name="accountnumber" type="string" />
      <field name="creditlimit" type="money" />
      <field name="statuscode" type="status" />
      <field name="createdon" type="datetime" />
      <field name="donotemail" type="boolean" />
      <field name="donotphone" type="bool" />
      <field name="customnumber" type="number" />
      <field name="primarycontactid" type="lookup" />
    </fields>
  </entity>
</entities>
""");

        var accountId = Guid.NewGuid();
        var contactId = Guid.NewGuid();
        File.WriteAllText(Path.Combine(temp.Path, "data.xml"), $"""
<entities>
  <entity name="account">
    <records>
      <record id="{Guid.NewGuid()}">
        <field name="accountid" value="{accountId}" />
        <field name="accountnumber" value="ACC-001" />
        <field name="creditlimit" value="123.45" />
        <field name="statuscode" value="1" />
        <field name="createdon" value="2026-01-02T03:04:05Z" />
        <field name="donotemail" value="true" />
        <field name="donotphone" value="1" />
        <field name="customnumber" value="123" />
        <field name="primarycontactid" value="{contactId}" lookupentity="contact" />
      </record>
    </records>
  </entity>
</entities>
""");

        var parsed = CmtDataXmlParser.Parse(temp.Path);

        var entityRecords = Assert.Single(parsed);
        Assert.Equal("account", entityRecords.EntityLogicalName);

        var record = Assert.Single(entityRecords.Records);
        Assert.Equal(accountId, Assert.IsType<Guid>(record["accountid"]));
        Assert.Equal("ACC-001", Assert.IsType<string>(record["accountnumber"]));
        Assert.Equal(123.45m, Assert.IsType<Money>(record["creditlimit"]).Value);
        Assert.Equal(1, Assert.IsType<OptionSetValue>(record["statuscode"]).Value);
        Assert.Equal(DateTimeKind.Utc, Assert.IsType<DateTime>(record["createdon"]).Kind);
        Assert.True(Assert.IsType<bool>(record["donotemail"]));
        Assert.True(Assert.IsType<bool>(record["donotphone"]));
        Assert.Equal(123, Assert.IsType<int>(record["customnumber"]));

        var reference = Assert.IsType<EntityReference>(record["primarycontactid"]);
        Assert.Equal("contact", reference.LogicalName);
        Assert.Equal(contactId, reference.Id);
    }

    [Fact]
    public void Parse_ParsesEntityReference_FromEntityReferenceSchemaTypeAndLookupType()
    {
        using var temp = new TempDir();
        File.WriteAllText(Path.Combine(temp.Path, "data_schema.xml"), """
<entities>
  <entity name="ntg_affectedlandparcelowner">
    <fields>
      <field name="ntg_affectedlandparcelownerid" type="guid" />
      <field name="ntg_landparcelownerid" type="entityreference" lookupType="talxis_landparcelowner" />
    </fields>
  </entity>
</entities>
""");

        var ownerId = Guid.NewGuid();
        File.WriteAllText(Path.Combine(temp.Path, "data.xml"), $"""
<entities>
  <entity name="ntg_affectedlandparcelowner">
    <records>
      <record id="{Guid.NewGuid()}">
        <field name="ntg_affectedlandparcelownerid" value="{Guid.NewGuid()}" />
        <field name="ntg_landparcelownerid" value="{ownerId}" />
      </record>
    </records>
  </entity>
</entities>
""");

        var parsed = CmtDataXmlParser.Parse(temp.Path);
        var entityRecords = Assert.Single(parsed);
        var record = Assert.Single(entityRecords.Records);

        var reference = Assert.IsType<EntityReference>(record["ntg_landparcelownerid"]);
        Assert.Equal("talxis_landparcelowner", reference.LogicalName);
        Assert.Equal(ownerId, reference.Id);
    }

    [Fact]
    public void Parse_RespectsEntityImportOrderFromSchema()
    {
        using var temp = new TempDir();
        File.WriteAllText(Path.Combine(temp.Path, "data_schema.xml"), """
<entities>
  <entityImportOrder>
    <entityName>contact</entityName>
    <entityName>account</entityName>
  </entityImportOrder>
  <entity name="account">
    <fields><field name="name" type="string" /></fields>
  </entity>
  <entity name="contact">
    <fields><field name="fullname" type="string" /></fields>
  </entity>
  <entity name="lead">
    <fields><field name="subject" type="string" /></fields>
  </entity>
</entities>
""");

        File.WriteAllText(Path.Combine(temp.Path, "data.xml"), """
<entities>
  <entity name="account"><records><record id="11111111-1111-1111-1111-111111111111"><field name="name" value="A"/></record></records></entity>
  <entity name="contact"><records><record id="22222222-2222-2222-2222-222222222222"><field name="fullname" value="C"/></record></records></entity>
  <entity name="lead"><records><record id="33333333-3333-3333-3333-333333333333"><field name="subject" value="L"/></record></records></entity>
</entities>
""");

        var parsed = CmtDataXmlParser.Parse(temp.Path);

        Assert.Equal(["contact", "account", "lead"], parsed.Select(x => x.EntityLogicalName).ToArray());
    }

    [Fact]
    public void Parse_Throws_WhenDataContainsDuplicateEntityBlocks()
    {
        using var temp = new TempDir();
        File.WriteAllText(Path.Combine(temp.Path, "data_schema.xml"), """
<entities>
  <entityImportOrder>
    <entityName>account</entityName>
  </entityImportOrder>
  <entity name="account">
    <fields><field name="name" type="string" /></fields>
  </entity>
</entities>
""");

        File.WriteAllText(Path.Combine(temp.Path, "data.xml"), """
<entities>
  <entity name="account"><records><record id="11111111-1111-1111-1111-111111111111"><field name="name" value="A1"/></record></records></entity>
  <entity name="account"><records><record id="22222222-2222-2222-2222-222222222222"><field name="name" value="A2"/></record></records></entity>
</entities>
""");

        var ex = Assert.Throws<InvalidOperationException>(() => CmtDataXmlParser.Parse(temp.Path));
        Assert.Contains("Duplicate entity blocks in data.xml", ex.Message);
        Assert.Contains("account", ex.Message);
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"txc-tests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}
