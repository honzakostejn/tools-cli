using System.Xml.Linq;

namespace TALXIS.CLI.Core.Contracts.Dataverse;

/// <summary>
/// In-memory model of <c>data_keys.xml</c> that provides declared alternate key fields per entity.
/// </summary>
public sealed class KeyDictionary
{
    private readonly Dictionary<string, IReadOnlyList<string>> _keysByEntity;

    private KeyDictionary(Dictionary<string, IReadOnlyList<string>> keysByEntity)
    {
        _keysByEntity = keysByEntity;
    }

    /// <summary>
    /// Loads and parses <c>data_keys.xml</c> from <paramref name="packageFolder"/>.
    /// </summary>
    public static KeyDictionary Load(string packageFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageFolder);

        var keysPath = Path.Combine(packageFolder, "data_keys.xml");
        if (!File.Exists(keysPath))
            throw new FileNotFoundException("Required TXC key declaration file was not found: data_keys.xml", keysPath);

        var doc = XDocument.Load(keysPath);
        var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var entityElement in doc.Root?.Elements().Where(IsNamed("entity")) ?? Enumerable.Empty<XElement>())
        {
            var entityName = entityElement.Attribute("name")?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(entityName))
                continue;

            var keyElement = entityElement.Elements().FirstOrDefault(IsNamed("key"));
            if (keyElement is null)
                continue;

            var fields = keyElement.Elements()
                .Where(IsNamed("field"))
                .Select(f => f.Attribute("name")?.Value?.Trim())
                .Where(static n => !string.IsNullOrWhiteSpace(n))
                .Select(static n => n!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (fields.Length > 0)
                map[entityName] = fields;
        }

        return new KeyDictionary(map);
    }

    /// <summary>
    /// Returns declared key field names for <paramref name="entityLogicalName"/>, or an empty list when not declared.
    /// </summary>
    public IReadOnlyList<string> GetKeyFieldsForEntity(string entityLogicalName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityLogicalName);
        return _keysByEntity.TryGetValue(entityLogicalName, out var fields) ? fields : Array.Empty<string>();
    }

    /// <summary>
    /// Entity logical names that have at least one key declaration.
    /// </summary>
    public IReadOnlyCollection<string> EntityNames => _keysByEntity.Keys;

    private static Func<XElement, bool> IsNamed(string localName)
        => e => string.Equals(e.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase);
}
