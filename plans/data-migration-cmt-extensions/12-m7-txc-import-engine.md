# Milestone 7 — TXC Import Engine

> Goal: Introduce a native, in-process txc import path (`--import-engine txc`) as a clean alternative to the legacy CMT subprocess engine. Record identity is driven by `data_keys.xml` alternate-key declarations. No changes to the existing CMT path — purely additive.

## Motivation

The legacy CMT engine (`CmtImportRunner` / `ImportCrmDataHandler`) is a subprocess wrapper around Microsoft's Configuration Migration Tool. It has several hard limitations:

- Dedup relies on GUID match only (`enabledDuplicateDetection: false`).
- No control over plugin / flow execution per-request.
- No programmatic alternate-key upsert.
- Hard to extend without patching internal CMT types.

The TXC engine bypasses the CMT subprocess entirely and uses the modern `Microsoft.PowerPlatform.Dataverse.Client` SDK (`UpsertMultipleRequest`) with per-entity alternate key identity declared in `data_keys.xml`.

M5 Phase B (post-import runner) runs after either engine — it is orthogonal to this milestone.

---

## Architecture

```
txc data package import <path> --import-engine txc [--bypass-plugins] [--suppress-flows]
     ↓
DataPackageImportCliCommand.ExecuteAsync()
     ↓ GetRequiredKeyedService<IDataPackageService>("txc")
DataverseTxcImportService.ImportAsync(... bypassPlugins, suppressFlows ...)
     ├── Auth: DataverseCommandBridge.PrimeTokenAsync
     ├── Extract zip → working folder (if .zip input)
     ├── Validate: data_schema.xml + data.xml + data_keys.xml must all be present
     ├── KeyDictionary.Load(workingFolder)       → per-entity key field declarations
     ├── CmtDataXmlParser.Parse(workingFolder)
     │       ├── Parse data_schema.xml (required) → field type map per entity
     │       └── Parse data.xml → Entity objects per entity (in CMT document order)
     ├── DataverseCommandBridge.ConnectAsync
     ├── For each entity in parsed data:
     │       ├── KeyDictionary.GetKeyFields(entity) — fail if no declaration
     │       └── RetrieveEntityRequest (EntityFilters.Keys) → verify fields form a registered
     │               alternate key on that entity
     │               ├── Verified: proceed
     │               └── Not found: fail with clear error (entity + field names)
     └── For each entity (in document order):
           └── Batch by --batch-size → UpsertMultipleRequest
               (with optional request headers: bypass plugins, suppress flows)
               with retry strategy (see below)
```

---

## CLI Change

New `--import-engine` option on `DataPackageImportCliCommand`:

```csharp
[CliOption(
    Name = "--import-engine",
    Description = "Import engine to use. 'cmt' uses the legacy CMT subprocess (default). 'txc' uses the native txc in-process UpsertMultiple engine (requires data_keys.xml in the package).",
    Required = false)]
[DefaultValue("cmt")]
public string ImportEngine { get; set; } = "cmt";

[CliOption(
    Name = "--bypass-plugins",
    Description = "Set BypassCustomPluginExecution=true on requests. Only applies to --import-engine txc.",
    Required = false)]
[DefaultValue(false)]
public bool BypassPlugins { get; set; }

[CliOption(
    Name = "--suppress-flows",
    Description = "Suppress Power Automate flows (MSCRM.SuppressCallbackRegistrationExpanderJob). Recommended for migration performance. Only applies to --import-engine txc.",
    Required = false)]
[DefaultValue(false)]
public bool SuppressFlows { get; set; }
```

In `ExecuteAsync()`:
```csharp
var service = TxcServices.GetRequiredKeyedService<IDataPackageService>(
    ImportEngine.ToLowerInvariant());   // "cmt" or "txc"

var result = await service.ImportAsync(
    Profile, Data, ConnectionCount, BatchMode, BatchSize, OverrideSafetyChecks, PrefetchLimit,
    Verbose, bypassPlugins: BypassPlugins, suppressFlows: SuppressFlows, CancellationToken.None);
```

`DataverseTxcImportService` honours `BypassPlugins`, `SuppressFlows`, and `BatchSize`; it ignores
`ConnectionCount`, `BatchMode`, `OverrideSafetyChecks`, and `PrefetchLimit` (logging a debug
message when they are set alongside `--import-engine txc`).

---

## Interface Change: `IDataPackageService.ImportAsync`

Two optional parameters are added to `ImportAsync`. Both default to `false` so `DataverseDataPackageService` (CMT) requires no behaviour change — it silently ignores them.

```csharp
Task<DataPackageImportResult> ImportAsync(
    string? profileName,
    string dataPackagePath,
    int connectionCount,
    bool batchMode,
    int batchSize,
    bool overrideSafetyChecks,
    int prefetchLimit,
    bool verbose,
    bool bypassPlugins,       // NEW — TXC engine only; CMT implementation ignores
    bool suppressFlows,       // NEW — TXC engine only; CMT implementation ignores
    CancellationToken ct);
```

---

## New Implementation: `DataverseTxcImportService`

```csharp
// TALXIS.CLI.Platform.Dataverse.Application/Services/DataverseTxcImportService.cs
internal sealed class DataverseTxcImportService : IDataPackageService
{
    // ImportAsync — uses UpsertMultiple; reads bypassPlugins / suppressFlows from parameters
    public Task<DataPackageImportResult> ImportAsync(
        string? profileName, string dataPackagePath,
        int connectionCount, bool batchMode, int batchSize,
        bool overrideSafetyChecks, int prefetchLimit,
        bool verbose, bool bypassPlugins, bool suppressFlows,
        CancellationToken ct);

    // ExportAsync — not implemented by TXC engine; delegates to CmtExportRunner (same as CMT service)
    public Task<DataPackageExportResult> ExportAsync(...);
}
```

### DI Registration (keyed services)

Both implementations are registered as **keyed** `IDataPackageService` so the container enforces which concrete type is resolved for each engine key. Resolving `IDataPackageService` without a key is not registered, preventing accidental cross-engine resolution.

```csharp
// DataverseApplicationServiceCollectionExtensions
services.AddKeyedSingleton<IDataPackageService, DataverseDataPackageService>("cmt");
services.AddKeyedSingleton<IDataPackageService, DataverseTxcImportService>("txc");
```

In `DataPackageImportCliCommand.ExecuteAsync()`:

```csharp
var service = TxcServices.GetRequiredKeyedService<IDataPackageService>(
    ImportEngine.ToLowerInvariant());   // "cmt" or "txc"

var result = await service.ImportAsync(
    Profile, Data, ConnectionCount, BatchMode, BatchSize,
    OverrideSafetyChecks, PrefetchLimit, Verbose,
    bypassPlugins: BypassPlugins,
    suppressFlows: SuppressFlows,
    CancellationToken.None);
```

---

## `data_keys.xml` and `KeyDictionary`

`data_keys.xml` is the sidecar that declares natural (alternate) key fields per entity. It is
consumed here for UpsertMultiple identity, and by M5's `IRecordKeyService` (Mechanism A) for
deterministic GUID synthesis.

### Format

```xml
<keys>
  <entity name="account">
    <key>
      <field name="accountnumber" />
    </key>
  </entity>
  <entity name="contact">
    <key>
      <field name="emailaddress1" />
      <field name="company_code" />  <!-- composite key -->
    </key>
  </entity>
</keys>
```

### `KeyDictionary` class

```csharp
// TALXIS.CLI.Features.Data/Package/Keys/KeyDictionary.cs
/// <summary>
/// In-memory model of data_keys.xml. Provides per-entity alternate key field declarations.
/// Forward-compatible with M5 IRecordKeyService (Mechanism A).
/// </summary>
public sealed class KeyDictionary
{
    /// <summary>Loads and parses data_keys.xml from <paramref name="packageFolder"/>.</summary>
    public static KeyDictionary Load(string packageFolder);

    /// <summary>Key fields declared for the entity; empty list if not declared.</summary>
    public IReadOnlyList<string> GetKeyFields(string entityLogicalName);

    /// <summary>All entity names that have a key declared.</summary>
    public IReadOnlyCollection<string> EntityNames { get; }
}
```

`KeyDictionary` lives in `TALXIS.CLI.Features.Data/Package/Keys/`. The service layer
(`TALXIS.CLI.Platform.Dataverse.Application`) cannot reference it directly — the parsed key fields
are passed as `IReadOnlyDictionary<string, IReadOnlyList<string>>` into the service method (or
`KeyDictionary` is moved to `TALXIS.CLI.Core` as a shared primitive).

> Exact layering decision deferred to implementation; options: move `KeyDictionary` to Core, or
> parse in the features layer and pass keys as a dictionary parameter.

---

## `CmtDataXmlParser`

Parses `data_schema.xml` (required) and `data.xml` into typed Dataverse `Entity` objects. Lives in
the application layer (`TALXIS.CLI.Platform.Dataverse.Application`) and is reusable by M5 Phase B.

```csharp
// TALXIS.CLI.Platform.Dataverse.Application/Cmt/CmtEntityRecords.cs
internal sealed record CmtEntityRecords(string EntityLogicalName, IReadOnlyList<Entity> Records);

// TALXIS.CLI.Platform.Dataverse.Application/Cmt/CmtDataXmlParser.cs
internal static class CmtDataXmlParser
{
    /// <summary>
    /// Parses data_schema.xml (required) and data.xml from <paramref name="workingFolder"/>.
    /// Returns one CmtEntityRecords per entity, in document order.
    /// Entity field values are typed according to data_schema.xml.
    /// The caller handles alternate key identity (KeyAttributes).
    /// </summary>
    public static IReadOnlyList<CmtEntityRecords> Parse(string workingFolder);
}
```

### Field Type Mapping

| CMT schema type | Dataverse SDK type |
|----------------|-------------------|
| `guid` | `Guid` (primary key field also sets `Entity.Id`) |
| `string`, `memo`, `nvarchar` | `string` |
| `integer`, `int` | `int` |
| `decimal` | `decimal` |
| `float`, `double` | `double` |
| `boolean`, `bit` | `bool` |
| `datetime` | `DateTime` (UTC) |
| `money` | `Money` |
| `picklist`, `state`, `status` | `OptionSetValue` |
| `multiselect picklist` | `OptionSetValueCollection` |
| `owner`, `lookup`, `customer` | `EntityReference` (uses `lookupentity` attribute from data.xml) |
| `virtual` / unknown | `string` |

---

## Entity Construction for UpsertMultiple

For each record returned by `CmtDataXmlParser`, the service:
1. Fetches key fields from the entity's declaration (pre-validated via `RetrieveEntityRequest`).
2. Builds a `KeyAttributeCollection` mapping each key field name to its typed value.
3. Constructs `new Entity(entityLogicalName, keyAttributeCollection)`.
4. Copies all non-key `Attributes` from the parsed entity to the new entity.

Reference: [`Entity(String, KeyAttributeCollection)` constructor](https://learn.microsoft.com/dotnet/api/microsoft.xrm.sdk.entity.-ctor#microsoft-xrm-sdk-entity-ctor(system-string-microsoft-xrm-sdk-keyattributecollection))

---

## Request Headers

| CLI Flag | `OrganizationRequest.Parameters` key | Value |
|----------|-------------------------------------|-------|
| `--bypass-plugins` | `BypassCustomPluginExecution` | `true` |
| `--suppress-flows` | `MSCRM.SuppressCallbackRegistrationExpanderJob` | `true` |

Applied per `UpsertMultipleRequest` batch.

---

## Retry Strategy

Shared design with M5:

| Error | Wait |
|-------|------|
| HTTP 429 | `Retry-After` header, fallback 90s |
| HTTP 503 | 90s |
| Dataverse throttling codes (`-2147015903`, `-2147015902`, `-2147015898`) | 90s |
| SQL timeout (`-2147204784` + inner `-2146232060`) | 30s |

Max 3 retries per batch; exponential backoff when no `Retry-After` header.

---

## Error Semantics

| Condition | Behaviour |
|-----------|-----------|
| `data_schema.xml` / `data.xml` / `data_keys.xml` missing | Hard fail with clear error |
| Entity in `data.xml` has no `<key>` in `data_keys.xml` | Hard fail |
| Declared key fields not registered as alternate key in Dataverse | Hard fail (entity + fields in message) |
| Batch-level failure (SDK exception) | Log error, continue remaining entities/batches; final result is failed |
| `UpsertMultiple` not available (org < 9.2) | SDK throws; caught and surfaced as friendly error |

---

## Files

### New files

| File | Purpose |
|------|---------|
| `src/TALXIS.CLI.Features.Data/Package/Keys/KeyDictionary.cs` | Parses `data_keys.xml`; M5-compatible primitive |
| `src/TALXIS.CLI.Platform.Dataverse.Application/Cmt/CmtDataXmlParser.cs` | Parses `data_schema.xml` + `data.xml` → typed `Entity` objects |
| `src/TALXIS.CLI.Platform.Dataverse.Application/Cmt/CmtEntityRecords.cs` | `record(EntityLogicalName, IReadOnlyList<Entity>)` |
| `src/TALXIS.CLI.Platform.Dataverse.Application/Services/DataverseTxcImportService.cs` | New `IDataPackageService` implementation using UpsertMultiple |

### Modified files

| File | Change |
|------|--------|
| `src/TALXIS.CLI.Core/Contracts/Dataverse/IDataPackageService.cs` | Add `bypassPlugins` and `suppressFlows` optional params to `ImportAsync` (CMT implementation ignores them) |
| `src/TALXIS.CLI.Features.Data/DataPackageImportCliCommand.cs` | Add `--import-engine`, `--bypass-plugins`, `--suppress-flows`; resolve keyed service in `ExecuteAsync` |
| `src/TALXIS.CLI.Platform.Dataverse.Application/Services/DataverseDataPackageService.cs` | Update `ImportAsync` signature (new params); implement as no-ops |
| `src/TALXIS.CLI.Platform.Dataverse.Application/DependencyInjection/DataverseApplicationServiceCollectionExtensions.cs` | Replace `AddSingleton<IDataPackageService>` with `AddKeyedSingleton<IDataPackageService, DataverseDataPackageService>("cmt")` + `AddKeyedSingleton<IDataPackageService, DataverseTxcImportService>("txc")` |

---

## Tests

| Test | Description |
|------|-------------|
| Basic TXC import | Parse data_schema.xml + data.xml + data_keys.xml → correct `UpsertMultipleRequest` per entity |
| Alternate key construction | `KeyAttributeCollection` built from declared fields; `Entity.Id` NOT set |
| Missing `data_keys.xml` | Import fails with clear error |
| Entity without key declaration | Import fails with clear error |
| Unregistered alternate key | Import fails with clear error (entity + fields) |
| `--bypass-plugins` | `BypassCustomPluginExecution=true` in request parameters |
| `--suppress-flows` | `SuppressCallbackRegistrationExpanderJob=true` in request parameters |
| Retry on 429 | Request retried after `Retry-After` interval; succeeds on retry |
| Batch failure continues | One entity batch fails; remaining entities still processed |
| `--import-engine cmt` (default) | Existing CMT path unchanged |

---

## Done When

- `txc data package import <path> --import-engine txc` correctly parses a CMT package, verifies alternate keys from `data_keys.xml` against Dataverse metadata, and sends `UpsertMultipleRequest` batches
- `--import-engine cmt` (default) is unaffected
- `--bypass-plugins` and `--suppress-flows` are correctly applied to UpsertMultiple requests
- Retry logic handles 429/503/throttle codes per M5 strategy
- `KeyDictionary` and `CmtDataXmlParser` are implemented and available for M5 reuse
- All new tests pass
