using TALXIS.CLI.Core.Contracts.Dataverse;
using Xunit;

namespace TALXIS.CLI.Tests.Dataverse;

public class KeyDictionaryTests
{
    [Fact]
    public void Load_ParsesEntityKeyFields()
    {
        using var temp = new TempDir();
        File.WriteAllText(Path.Combine(temp.Path, "data_keys.xml"), """
<keys>
  <entity name="account">
    <key>
      <field name="accountnumber" />
    </key>
  </entity>
  <entity name="contact">
    <key>
      <field name="emailaddress1" />
      <field name="company_code" />
    </key>
  </entity>
</keys>
""");

        var dictionary = KeyDictionary.Load(temp.Path);

        Assert.Equal(new[] { "accountnumber" }, dictionary.GetKeyFieldsForEntity("account"));
        Assert.Equal(new[] { "emailaddress1", "company_code" }, dictionary.GetKeyFieldsForEntity("contact"));
        Assert.Contains("account", dictionary.EntityNames);
        Assert.Contains("contact", dictionary.EntityNames);
    }

    [Fact]
    public void Load_Throws_WhenDataKeysIsMissing()
    {
        using var temp = new TempDir();
        Assert.Throws<FileNotFoundException>(() => KeyDictionary.Load(temp.Path));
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
