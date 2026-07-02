using System.Globalization;
using System.Xml.Linq;
using Microsoft.Xrm.Sdk;

namespace TALXIS.CLI.Platform.Dataverse.Application.Cmt;

/// <summary>
/// Parses CMT <c>data_schema.xml</c> + <c>data.xml</c> into typed Dataverse entities.
/// </summary>
internal static class CmtDataXmlParser
{
    public static IReadOnlyList<CmtEntityRecords> Parse(string workingFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingFolder);

        var schemaPath = Path.Combine(workingFolder, "data_schema.xml");
        var dataPath = Path.Combine(workingFolder, "data.xml");
        if (!File.Exists(schemaPath))
            throw new FileNotFoundException("Required CMT schema file was not found: data_schema.xml", schemaPath);
        if (!File.Exists(dataPath))
            throw new FileNotFoundException("Required CMT data file was not found: data.xml", dataPath);

        var schemaDoc = XDocument.Load(schemaPath);
        var dataDoc = XDocument.Load(dataPath);

        var schemaTypesByEntity = BuildSchemaTypeMap(schemaDoc);
        var schemaImportOrder = BuildSchemaImportOrder(schemaDoc);
        var entitiesInDocumentOrder = ParseEntitiesInDocumentOrder(dataDoc, schemaTypesByEntity);
        return ApplyEntityImportOrder(entitiesInDocumentOrder, schemaImportOrder);
    }

    private static Dictionary<string, Dictionary<string, string>> BuildSchemaTypeMap(XDocument schemaDoc)
    {
        return (schemaDoc.Root?.Elements().Where(e => IsLocalName(e, "entity")) ?? Enumerable.Empty<XElement>())
            .Select(entityElement => new
            {
                Name = entityElement.Attribute("name")?.Value?.Trim(),
                FieldTypes = entityElement.Descendants()
                    .Where(e => IsLocalName(e, "field"))
                    .Select(field => new
                    {
                        Name = field.Attribute("name")?.Value?.Trim(),
                        Type = field.Attribute("type")?.Value?.Trim()
                    })
                    .Where(field => !string.IsNullOrWhiteSpace(field.Name) && !string.IsNullOrWhiteSpace(field.Type))
                    .GroupBy(field => field.Name!, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.Last().Type!, StringComparer.OrdinalIgnoreCase)
            })
            .Where(entity => !string.IsNullOrWhiteSpace(entity.Name))
            .GroupBy(entity => entity.Name!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Last().FieldTypes, StringComparer.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<string> BuildSchemaImportOrder(XDocument schemaDoc)
    {
        var entityImportOrder = schemaDoc.Root?
            .Elements()
            .FirstOrDefault(e => IsLocalName(e, "entityImportOrder"));

        if (entityImportOrder is null)
            return Array.Empty<string>();

        return entityImportOrder.Elements()
            .Where(e => IsLocalName(e, "entityName"))
            .Select(e => e.Value.Trim())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IReadOnlyList<CmtEntityRecords> ParseEntitiesInDocumentOrder(
        XDocument dataDoc,
        IReadOnlyDictionary<string, Dictionary<string, string>> schemaTypesByEntity)
    {
        return (dataDoc.Root?.Elements().Where(e => IsLocalName(e, "entity")) ?? Enumerable.Empty<XElement>())
            .Select(entityElement => ParseEntityRecords(entityElement, schemaTypesByEntity))
            .Where(entity => entity is not null)
            .Select(entity => entity!)
            .ToArray();
    }

    private static CmtEntityRecords? ParseEntityRecords(
        XElement entityElement,
        IReadOnlyDictionary<string, Dictionary<string, string>> schemaTypesByEntity)
    {
        var entityLogicalName = entityElement.Attribute("name")?.Value?.Trim();
        if (string.IsNullOrWhiteSpace(entityLogicalName))
            return null;

        schemaTypesByEntity.TryGetValue(entityLogicalName, out var fieldTypes);

        var records = entityElement.Elements()
            .FirstOrDefault(e => IsLocalName(e, "records"))?
            .Elements()
            .Where(e => IsLocalName(e, "record"))
            .Select(recordElement => ParseRecord(entityLogicalName, recordElement, fieldTypes))
            .ToArray()
            ?? Array.Empty<Entity>();

        return new CmtEntityRecords(entityLogicalName, records);
    }

    private static Entity ParseRecord(
        string entityLogicalName,
        XElement recordElement,
        IReadOnlyDictionary<string, string>? fieldTypes)
    {
        var entity = new Entity(entityLogicalName);
        var idText = recordElement.Attribute("id")?.Value;
        if (Guid.TryParse(idText, out var id))
            entity.Id = id;

        foreach (var attribute in ParseRecordAttributes(recordElement, fieldTypes))
            entity.Attributes[attribute.Key] = attribute.Value;

        return entity;
    }

    private static IReadOnlyDictionary<string, object> ParseRecordAttributes(
        XElement recordElement,
        IReadOnlyDictionary<string, string>? fieldTypes)
    {
        return recordElement.Elements()
            .Where(e => IsLocalName(e, "field"))
            .Select(fieldElement => ParseFieldAssignment(fieldElement, fieldTypes))
            .Where(field => field is not null)
            .Select(field => field!.Value)
            .GroupBy(field => field.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Last().Value, StringComparer.OrdinalIgnoreCase);
    }

    private static KeyValuePair<string, object>? ParseFieldAssignment(
        XElement fieldElement,
        IReadOnlyDictionary<string, string>? fieldTypes)
    {
        var fieldName = fieldElement.Attribute("name")?.Value?.Trim();
        if (string.IsNullOrWhiteSpace(fieldName))
            return null;

        var rawValue = fieldElement.Attribute("value")?.Value ?? fieldElement.Value;
        string? schemaType = null;
        fieldTypes?.TryGetValue(fieldName, out schemaType);

        var typedValue = ParseFieldValue(schemaType, rawValue, fieldElement);
        return typedValue == MissingValueSentinel.Instance
            ? null
            : new KeyValuePair<string, object>(fieldName, typedValue);
    }

    private static IReadOnlyList<CmtEntityRecords> ApplyEntityImportOrder(
        IReadOnlyList<CmtEntityRecords> entitiesInDocumentOrder,
        IReadOnlyList<string> schemaImportOrder)
    {
        if (entitiesInDocumentOrder.Count == 0)
            return entitiesInDocumentOrder;

        var duplicateEntityNames = entitiesInDocumentOrder
            .GroupBy(entity => entity.EntityLogicalName, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (duplicateEntityNames.Length > 0)
        {
            throw new InvalidOperationException(
                $"Duplicate entity blocks in data.xml are not supported: {string.Join(", ", duplicateEntityNames)}.");
        }

        var byEntityName = entitiesInDocumentOrder
            .ToDictionary(entity => entity.EntityLogicalName, entity => entity, StringComparer.OrdinalIgnoreCase);

        var documentOrder = entitiesInDocumentOrder
            .Select(entity => entity.EntityLogicalName)
            .Distinct(StringComparer.OrdinalIgnoreCase);

        var orderedNames = schemaImportOrder
            .Concat(documentOrder)
            .Distinct(StringComparer.OrdinalIgnoreCase);

        return orderedNames
            .Where(byEntityName.ContainsKey)
            .Select(name => byEntityName[name])
            .ToArray();
    }

    private static object ParseFieldValue(string? schemaType, string? rawValue, XElement fieldElement)
    {
        if (rawValue is null)
            return MissingValueSentinel.Instance;

        var normalizedType = NormalizeType(schemaType);
        var trimmed = rawValue.Trim();

        if (trimmed.Length == 0)
        {
            return normalizedType is "string" or "memo" or "nvarchar" or "virtual"
                ? string.Empty
                : MissingValueSentinel.Instance;
        }

        return normalizedType switch
        {
            "guid" => Guid.TryParse(trimmed, out var guid) ? guid : trimmed,
            "integer" or "int" => int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : trimmed,
            "decimal" => decimal.TryParse(trimmed, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : trimmed,
            "float" or "double" => double.TryParse(trimmed, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var dbl) ? dbl : trimmed,
            "boolean" or "bit" => TryParseBoolean(trimmed, out var b) ? b : trimmed,
            "datetime" => DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt) ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : trimmed,
            "money" => decimal.TryParse(trimmed, NumberStyles.Number, CultureInfo.InvariantCulture, out var money) ? new Money(money) : trimmed,
            "picklist" or "state" or "status" => int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var option) ? new OptionSetValue(option) : trimmed,
            "multiselectpicklist" => ParseMultiSelect(trimmed),
            "owner" or "lookup" or "customer" => ParseEntityReference(trimmed, fieldElement),
            _ => trimmed
        };
    }

    private static object ParseEntityReference(string rawValue, XElement fieldElement)
    {
        var lookupEntity = fieldElement.Attribute("lookupentity")?.Value?.Trim();
        if (string.IsNullOrWhiteSpace(lookupEntity))
            return rawValue;

        return Guid.TryParse(rawValue, out var id)
            ? new EntityReference(lookupEntity, id)
            : rawValue;
    }

    private static object ParseMultiSelect(string rawValue)
    {
        var values = rawValue
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(token => int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? new OptionSetValue(value) : null)
            .Where(value => value is not null)
            .Cast<OptionSetValue>()
            .ToList();

        return values.Count > 0 ? new OptionSetValueCollection(values) : rawValue;
    }

    private static bool TryParseBoolean(string value, out bool parsed)
    {
        if (bool.TryParse(value, out parsed))
            return true;
        if (value == "1")
        {
            parsed = true;
            return true;
        }
        if (value == "0")
        {
            parsed = false;
            return true;
        }

        parsed = false;
        return false;
    }

    private static string NormalizeType(string? schemaType)
        => (schemaType ?? string.Empty).Replace(" ", string.Empty, StringComparison.Ordinal).ToLowerInvariant();

    private static bool IsLocalName(XElement element, string localName)
        => string.Equals(element.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase);

    private sealed class MissingValueSentinel
    {
        public static readonly MissingValueSentinel Instance = new();
        private MissingValueSentinel() { }
    }
}
