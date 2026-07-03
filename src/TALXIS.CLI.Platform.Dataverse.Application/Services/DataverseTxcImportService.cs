using System.IO.Compression;
using System.ServiceModel;
using Microsoft.Extensions.Logging;
using Microsoft.Identity.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using TALXIS.CLI.Core.Abstractions;
using TALXIS.CLI.Core.Contracts.Dataverse;
using TALXIS.CLI.Logging;
using TALXIS.CLI.Platform.Dataverse.Application.Cmt;
using TALXIS.CLI.Platform.Dataverse.Runtime;

namespace TALXIS.CLI.Platform.Dataverse.Application.Services;

internal sealed class DataverseTxcImportService : IDataPackageService
{
    private const string BypassPluginsParameter = "BypassCustomPluginExecution";
    private const string SuppressFlowsParameter = "MSCRM.SuppressCallbackRegistrationExpanderJob";
    private static readonly int[] ThrottlingErrorCodes = [-2147015903, -2147015902, -2147015898];
    private static readonly TimeSpan ThrottlingDelay = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan SqlTimeoutDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromSeconds(3);
    private const int MaxRetries = 3;

    private readonly Microsoft.Extensions.Logging.ILogger _logger =
        TxcLoggerFactory.CreateLogger(nameof(DataverseTxcImportService));

    public async Task<DataPackageImportResult> ImportAsync(
        string? profileName,
        string dataPackagePath,
        int connectionCount,
        bool batchMode,
        int batchSize,
        bool overrideSafetyChecks,
        int prefetchLimit,
        bool verbose,
        bool bypassPlugins,
        bool suppressFlows,
        CancellationToken ct)
    {
        try
        {
            await DataverseCommandBridge.PrimeTokenAsync(profileName, ct).ConfigureAwait(false);
        }
        catch (MsalUiRequiredException)
        {
            return new DataPackageImportResult(false, null, InteractiveAuthRequired: true);
        }
        catch (Exception ex) when (ex is ConfigurationResolutionException or InvalidOperationException or NotSupportedException)
        {
            return new DataPackageImportResult(false, ex.Message, InteractiveAuthRequired: false);
        }

        if (connectionCount != 1 || batchMode || overrideSafetyChecks || prefetchLimit != 4000)
        {
            _logger.LogDebug(
                "Import options --connection-count, --batch-mode, --override-safety-checks and --prefetch-limit are ignored by --import-engine txc.");
        }

        var safeBatchSize = batchSize > 0 ? batchSize : 600;
        var failures = new List<string>();

        string? workingFolder = null;
        var ownsWorkingFolder = false;

        try
        {
            var (folder, ownsFolder) = PrepareWorkingFolder(dataPackagePath);
            workingFolder = folder;
            ownsWorkingFolder = ownsFolder;

            EnsureRequiredFile(workingFolder, "data_schema.xml");
            EnsureRequiredFile(workingFolder, "data.xml");
            EnsureRequiredFile(workingFolder, "data_keys.xml");

            var keyDictionary = KeyDictionary.Load(workingFolder);
            var parsedEntities = CmtDataXmlParser.Parse(workingFolder);

            using var conn = await DataverseCommandBridge.ConnectAsync(profileName, ct).ConfigureAwait(false);

            var keyFieldMap = await BuildKeyFieldMapAsync(parsedEntities, keyDictionary, conn, ct).ConfigureAwait(false);

            foreach (var entityRecords in parsedEntities)
            {
                var (keyFields, usePrimaryKey) = keyFieldMap[entityRecords.EntityLogicalName];
                foreach (var batch in entityRecords.Records.Chunk(safeBatchSize))
                {
                    ct.ThrowIfCancellationRequested();

                    var targets = BuildTargetCollection(entityRecords.EntityLogicalName, batch, keyFields, usePrimaryKey);

                    var request = new UpsertMultipleRequest { Targets = targets };
                    if (bypassPlugins)
                        request.Parameters[BypassPluginsParameter] = true;
                    if (suppressFlows)
                        request.Parameters[SuppressFlowsParameter] = true;

                    try
                    {
                        await ExecuteWithRetryAsync(conn, request, ct).ConfigureAwait(false);
                        _logger.LogInformation("Entity '{Entity}' batch of {Count} records processed successfully.", entityRecords.EntityLogicalName, batch.Count().ToString());
                    }
                    catch (Exception ex)
                    {
                        var message = $"Entity '{entityRecords.EntityLogicalName}' batch failed: {ex.Message}";
                        _logger.LogError(ex, "TXC import batch failed for entity {Entity}", entityRecords.EntityLogicalName);
                        _logger.LogError(message);
                        failures.Add(message);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            return new DataPackageImportResult(false, ex.Message, InteractiveAuthRequired: false);
        }
        finally
        {
            if (ownsWorkingFolder && workingFolder is not null)
            {
                try { Directory.Delete(workingFolder, recursive: true); }
                catch (Exception ex) { _logger.LogDebug(ex, "Best-effort cleanup of TXC import working folder failed."); }
            }
        }

        if (failures.Count > 0)
            return new DataPackageImportResult(false, string.Join(Environment.NewLine, failures), InteractiveAuthRequired: false);

        if (verbose)
            _logger.LogInformation("TXC data import completed successfully.");
        return new DataPackageImportResult(true, null, InteractiveAuthRequired: false);
    }

    public Task<DataPackageExportResult> ExportAsync(
        string? profileName,
        string schemaPath,
        string outputPath,
        bool exportFiles,
        bool verbose,
        CancellationToken ct)
    {
        _ = profileName;
        _ = schemaPath;
        _ = outputPath;
        _ = exportFiles;
        _ = verbose;
        _ = ct;

        throw new NotSupportedException(
            "The txc import engine does not support data package export. Use the CMT engine instead.");
    }

    private static (string WorkingFolder, bool OwnsFolder) PrepareWorkingFolder(string dataPackagePath)
    {
        var fullPath = Path.GetFullPath(dataPackagePath);
        if (Directory.Exists(fullPath))
            return (fullPath, false);

        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"Data package not found: '{fullPath}'", fullPath);

        var workingFolder = Path.Combine(
            Path.GetTempPath(),
            "txc",
            "data-pkg-import",
            $"{Path.GetFileNameWithoutExtension(fullPath)}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workingFolder);
        ZipFile.ExtractToDirectory(fullPath, workingFolder, overwriteFiles: true);
        return (workingFolder, true);
    }

    private static void EnsureRequiredFile(string workingFolder, string fileName)
    {
        var path = Path.Combine(workingFolder, fileName);
        if (!File.Exists(path))
            throw new FileNotFoundException($"Required file '{fileName}' was not found in package folder '{workingFolder}'.", path);
    }

    private static async Task<Dictionary<string, (IReadOnlyList<string> KeyFields, bool UsePrimaryKey)>> BuildKeyFieldMapAsync(
        IReadOnlyList<CmtEntityRecords> parsedEntities,
        KeyDictionary keyDictionary,
        DataverseConnection conn,
        CancellationToken ct)
    {
        var registrations = await Task.WhenAll(parsedEntities.Select(async entityRecords =>
        {
            var keyFields = keyDictionary.GetKeyFieldsForEntity(entityRecords.EntityLogicalName);
            if (keyFields.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Entity '{entityRecords.EntityLogicalName}' in data.xml has no key declaration in data_keys.xml.");
            }

            var keyRegistration = await ValidateKeyRegistrationAsync(
                conn,
                entityRecords.EntityLogicalName,
                keyFields,
                ct).ConfigureAwait(false);

            if (!keyRegistration.IsRegistered)
            {
                var keyList = string.Join(", ", keyFields);
                throw new InvalidOperationException(
                    $"Entity '{entityRecords.EntityLogicalName}' key declaration [{keyList}] is not registered as a Dataverse alternate key or primary key.");
            }

            return new
            {
                entityRecords.EntityLogicalName,
                KeyFields = keyFields,
                keyRegistration.UsesPrimaryKey
            };
        })).ConfigureAwait(false);

        return registrations.ToDictionary(
            entry => entry.EntityLogicalName,
            entry => ((IReadOnlyList<string>)entry.KeyFields, entry.UsesPrimaryKey),
            StringComparer.OrdinalIgnoreCase);
    }

    private static EntityCollection BuildTargetCollection(
        string entityLogicalName,
        IEnumerable<Entity> sourceRecords,
        IReadOnlyList<string> keyFields,
        bool usePrimaryKey)
    {
        return new EntityCollection(sourceRecords
            .Select(sourceRecord => BuildTargetEntity(entityLogicalName, sourceRecord, keyFields, usePrimaryKey))
            .ToList())
        {
            EntityName = entityLogicalName
        };
    }

    private static Entity BuildTargetEntity(
        string entityLogicalName,
        Entity sourceRecord,
        IReadOnlyList<string> keyFields,
        bool usePrimaryKey)
    {
        var target = usePrimaryKey
            ? new Entity(entityLogicalName, ParsePrimaryKeyRecordId(entityLogicalName, sourceRecord, keyFields[0]))
            : new Entity(entityLogicalName, BuildAlternateKeyAttributes(entityLogicalName, sourceRecord, keyFields));

        foreach (var attribute in CloneEntityAttributes(sourceRecord, keyFields))
            target.Attributes[attribute.Key] = attribute.Value;

        return target;
    }

    private static Guid ParsePrimaryKeyRecordId(string entityLogicalName, Entity sourceRecord, string primaryKeyField)
    {
        if (!sourceRecord.Attributes.TryGetValue(primaryKeyField, out var keyValue) || keyValue is null)
            throw new InvalidOperationException($"Entity '{entityLogicalName}' record is missing key field '{primaryKeyField}'.");

        return keyValue switch
        {
            Guid guid => guid,
            string text when Guid.TryParse(text, out var parsedGuid) => parsedGuid,
            _ => throw new InvalidOperationException(
                $"Entity '{entityLogicalName}' record key field '{primaryKeyField}' is not a valid GUID.")
        };
    }

    private static KeyAttributeCollection BuildAlternateKeyAttributes(
        string entityLogicalName,
        Entity sourceRecord,
        IReadOnlyList<string> keyFields)
    {
        var attributes = keyFields
            .Select(keyField => new
            {
                KeyField = keyField,
                Value = sourceRecord.Attributes.TryGetValue(keyField, out var keyValue) && keyValue is not null
                    ? keyValue
                    : throw new InvalidOperationException(
                        $"Entity '{entityLogicalName}' record is missing key field '{keyField}'.")
            })
            .ToDictionary(pair => pair.KeyField, pair => pair.Value, StringComparer.OrdinalIgnoreCase);

        var keyAttributes = new KeyAttributeCollection();
        foreach (var attribute in attributes)
            keyAttributes[attribute.Key] = attribute.Value;
        return keyAttributes;
    }

    private static IEnumerable<KeyValuePair<string, object>> CloneEntityAttributes(
        Entity sourceRecord,
        IReadOnlyList<string> keyFields)
    {
        return sourceRecord.Attributes
            .Where(attribute => !keyFields.Contains(attribute.Key, StringComparer.OrdinalIgnoreCase))
            .Select(attribute => new KeyValuePair<string, object>(attribute.Key, attribute.Value));
    }

    private static async Task<KeyRegistrationValidationResult> ValidateKeyRegistrationAsync(
        DataverseConnection conn,
        string entityLogicalName,
        IReadOnlyList<string> keyFields,
        CancellationToken ct)
    {
        var response = (RetrieveEntityResponse)await conn.Client.ExecuteAsync(
            new RetrieveEntityRequest
            {
                LogicalName = entityLogicalName,
                EntityFilters = EntityFilters.All,
                RetrieveAsIfPublished = true
            }, ct).ConfigureAwait(false);

        var entityMetadata = response.EntityMetadata;
        var expected = new HashSet<string>(keyFields, StringComparer.OrdinalIgnoreCase);
        if (expected.Count == 1 &&
            entityMetadata?.PrimaryIdAttribute is { Length: > 0 } primaryIdAttribute &&
            expected.Contains(primaryIdAttribute))
        {
            return new KeyRegistrationValidationResult(IsRegistered: true, UsesPrimaryKey: true);
        }

        foreach (var metadata in entityMetadata?.Keys ?? Array.Empty<EntityKeyMetadata>())
        {
            var keyAttributes = metadata.KeyAttributes ?? Array.Empty<string>();
            if (keyAttributes.Length == expected.Count &&
                keyAttributes.All(expected.Contains))
            {
                return new KeyRegistrationValidationResult(IsRegistered: true, UsesPrimaryKey: false);
            }
        }

        return new KeyRegistrationValidationResult(IsRegistered: false, UsesPrimaryKey: false);
    }

    private readonly record struct KeyRegistrationValidationResult(bool IsRegistered, bool UsesPrimaryKey);

    private static async Task ExecuteWithRetryAsync(
        DataverseConnection conn,
        OrganizationRequest request,
        CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await conn.Client.ExecuteAsync(request, ct).ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                if (attempt >= MaxRetries || !TryGetRetryDelay(ex, attempt, out var delay))
                    throw;
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
    }

    private static bool TryGetRetryDelay(Exception ex, int attempt, out TimeSpan delay)
    {
        delay = TimeSpan.FromSeconds(DefaultRetryDelay.TotalSeconds * Math.Pow(2, attempt));

        if (ex is HttpRequestException httpEx)
        {
            if (httpEx.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
            {
                delay = ThrottlingDelay;
                return true;
            }

            if (httpEx.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable)
            {
                delay = ThrottlingDelay;
                return true;
            }
        }

        var fault = FindFault(ex);
        if (fault is null)
            return false;

        var errorCode = fault.Detail.ErrorCode;
        if (ThrottlingErrorCodes.Contains(errorCode))
        {
            delay = TryGetRetryAfterDelay(fault.Detail.ErrorDetails, out var retryAfter)
                ? retryAfter
                : ThrottlingDelay;
            return true;
        }

        if (errorCode == -2147204784 && fault.Detail.InnerFault?.ErrorCode == -2146232060)
        {
            delay = SqlTimeoutDelay;
            return true;
        }

        return false;
    }

    private static bool TryGetRetryAfterDelay(
        DataCollection<string, object> errorDetails,
        out TimeSpan delay)
    {
        delay = default;
        if (!errorDetails.TryGetValue("Retry-After", out var value) || value is null)
            return false;

        if (value is int seconds)
        {
            delay = TimeSpan.FromSeconds(seconds);
            return true;
        }

        if (value is string text && int.TryParse(text, out var parsedSeconds))
        {
            delay = TimeSpan.FromSeconds(parsedSeconds);
            return true;
        }

        return false;
    }

    private static FaultException<OrganizationServiceFault>? FindFault(Exception ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is FaultException<OrganizationServiceFault> fault)
                return fault;
        }

        return null;
    }
}
